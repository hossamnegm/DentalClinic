using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// MVP-012 migration <c>BookingSettings</c> (DEC-024): additive, initializes the approved baseline exactly once, leaves
/// existing bookings and outbox messages untouched, enforces the policy/audit invariants in the database and refuses a
/// rollback that would destroy audited edits.
/// </summary>
public sealed class BookingSettingsMigrationTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string Before = "20261125142452_StaffBooking";
    private const string Fingerprint =
        "SELECT md5(coalesce((SELECT string_agg(t::text, '' ORDER BY id) FROM booking.appointments t), '') || " +
        "coalesce((SELECT string_agg(t::text, '' ORDER BY id) FROM booking.calendar_entries t), '') || " +
        "coalesce((SELECT string_agg(t::text, '' ORDER BY id) FROM booking.outbox_messages t), ''))";

    private const string Row =
        "SELECT id || '|' || time_zone_id || '|' || slot_increment_minutes || '|' || minimum_lead_time_minutes || '|' || maximum_days_ahead || '|' || version || '|' || coalesce(updated_by_staff_id::text, '-') FROM booking.booking_policy";

    [Fact]
    public async Task Migration_initializes_the_baseline_once_keeps_existing_bookings_and_outbox_and_reapplies_cleanly_after_an_empty_rollback()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await booking.GetService<IMigrator>().MigrateAsync(Before, cancellationToken: Ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await SeedBookingWithOutboxAsync(connection);
        var before = await QueryStringsAsync(connection, Fingerprint);

        await booking.Database.MigrateAsync(Ct);

        Assert.False(booking.Database.HasPendingModelChanges(), "The EF model has changes not captured in a migration.");
        Assert.Equal(["1|Africa/Cairo|15|60|30|1|-"], await QueryStringsAsync(connection, Row));
        Assert.Equal(["0"], await QueryStringsAsync(connection, "SELECT count(*)::text FROM booking.booking_policy_history"));
        Assert.Equal(before, await QueryStringsAsync(connection, Fingerprint)); // appointments, calendar, outbox byte-identical
        Assert.Equal(["tr_booking_policy_guard", "tr_booking_policy_history_append_only", "tr_booking_policy_history_matches_policy", "tr_booking_policy_requires_audit"],
            await QueryStringsAsync(connection, "SELECT tgname FROM pg_trigger WHERE tgname LIKE 'tr_booking_policy%' ORDER BY tgname"));

        // Re-running is safe: no pending migration, and the baseline insert itself is idempotent (ON CONFLICT DO NOTHING).
        await booking.Database.MigrateAsync(Ct);
        await ExecuteAsync(connection,
            "INSERT INTO booking.booking_policy VALUES (1, 'Africa/Cairo', 15, 60, 30, 1, now(), NULL) ON CONFLICT (id) DO NOTHING");
        Assert.Equal(["1|Africa/Cairo|15|60|30|1|-"], await QueryStringsAsync(connection, Row));

        // Without audited edits, rollback removes exactly the new objects and re-applying restores the baseline once.
        await booking.GetService<IMigrator>().MigrateAsync(Before, cancellationToken: Ct);
        Assert.Empty(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking' AND tablename LIKE 'booking_policy%'"));
        Assert.Empty(await QueryStringsAsync(connection, "SELECT proname FROM pg_proc WHERE proname LIKE 'booking_policy%'"));
        Assert.Equal(before, await QueryStringsAsync(connection, Fingerprint));
        await booking.Database.MigrateAsync(Ct);
        Assert.Equal(["1|Africa/Cairo|15|60|30|1|-"], await QueryStringsAsync(connection, Row));
    }

    [Fact]
    public async Task The_database_refuses_unaudited_unversioned_zone_changing_or_out_of_bounds_policy_writes_and_a_rollback_once_an_edit_is_audited()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await booking.Database.MigrateAsync(Ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        var staff = Guid.CreateVersion7();

        async Task<string> RefusedAsync(string sql)
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, sql, ("s", staff)));
            return refused.SqlState;
        }

        Assert.Equal(PostgresErrorCodes.RestrictViolation, await RefusedAsync("DELETE FROM booking.booking_policy"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RefusedAsync("UPDATE booking.booking_policy SET slot_increment_minutes = 20, updated_by_staff_id = @s"));          // no version bump
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RefusedAsync("UPDATE booking.booking_policy SET slot_increment_minutes = 20, version = 3, updated_by_staff_id = @s")); // +2
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RefusedAsync("UPDATE booking.booking_policy SET slot_increment_minutes = 20, version = 2"));                         // no actor
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RefusedAsync("UPDATE booking.booking_policy SET time_zone_id = 'Asia/Riyadh', version = 2, updated_by_staff_id = @s")); // zone is read-only
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RefusedAsync("UPDATE booking.booking_policy SET slot_increment_minutes = 4, version = 2, updated_by_staff_id = @s"));  // bounds
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RefusedAsync("UPDATE booking.booking_policy SET maximum_days_ahead = 91, version = 2, updated_by_staff_id = @s"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, await RefusedAsync("INSERT INTO booking.booking_policy VALUES (1, 'Africa/Cairo', 20, 60, 30, 1, now(), NULL)"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RefusedAsync("INSERT INTO booking.booking_policy VALUES (2, 'Africa/Cairo', 20, 60, 30, 1, now(), NULL)"));          // singleton
        // A correctly versioned edit WITHOUT its audit entry is refused at commit (deferred trigger).
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RefusedAsync(
            "BEGIN; UPDATE booking.booking_policy SET slot_increment_minutes = 20, version = 2, updated_at_utc = now(), updated_by_staff_id = @s; COMMIT;"));
        await ExecuteAsync(connection, "ROLLBACK");
        // An audit entry that runs ahead of the policy is refused too.
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RefusedAsync(
            "INSERT INTO booking.booking_policy_history VALUES (gen_random_uuid(), 1, 2, @s, now(), 'Africa/Cairo', 15, 20, 60, 60, 30, 30)"));
        Assert.Equal(["1|Africa/Cairo|15|60|30|1|-"], await QueryStringsAsync(connection, Row));

        // A proper edit (row + matching audit, one transaction) commits; afterwards rollback is refused and nothing is dropped.
        await ExecuteAsync(connection,
            "BEGIN; UPDATE booking.booking_policy SET slot_increment_minutes = 20, version = 2, updated_at_utc = now(), updated_by_staff_id = @s; " +
            "INSERT INTO booking.booking_policy_history VALUES (gen_random_uuid(), 1, 2, @s, now(), 'Africa/Cairo', 15, 20, 60, 60, 30, 30); COMMIT;", ("s", staff));
        Assert.Equal([$"1|Africa/Cairo|20|60|30|2|{staff}"], await QueryStringsAsync(connection, Row));

        var refusedRollback = await Assert.ThrowsAnyAsync<Exception>(() => booking.GetService<IMigrator>().MigrateAsync(Before, cancellationToken: Ct));
        Assert.Contains("Cannot roll back BookingSettings", FindPostgresException(refusedRollback)?.MessageText ?? refusedRollback.Message, StringComparison.Ordinal);
        // Only the later, empty MVP-014 migration rolled back before the refusal; BookingSettings and its audit stay.
        Assert.Equal(["20261126154444_AppointmentOperations", "20261201092926_AppointmentSubjects"], await booking.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(["1"], await QueryStringsAsync(connection, "SELECT count(*)::text FROM booking.booking_policy_history"));
    }

    private static async Task SeedBookingWithOutboxAsync(NpgsqlConnection connection)
    {
        var entry = Guid.CreateVersion7();
        var appointment = Guid.CreateVersion7();
        await ExecuteAsync(connection,
            "INSERT INTO booking.calendar_entries (id, doctor_id, kind, start_at_utc, end_at_utc, is_active, created_at_utc, updated_at_utc) " +
            "VALUES (@e, @d, 'appointment', '2030-01-07T08:00Z', '2030-01-07T08:45Z', true, now(), now())",
            ("e", entry), ("d", Guid.CreateVersion7()));
        await ExecuteAsync(connection,
            "INSERT INTO booking.appointments (id, reference, patient_id, verification_proof_id, doctor_id, service_id, calendar_entry_id, status, start_at_utc, end_at_utc, duration_minutes, buffer_minutes, time_zone_id, created_at_utc, updated_at_utc, version) " +
            "VALUES (@id, 'DC-AAAAA-CCCCC', @p, @v, @d, @s, @e, 'confirmed', '2030-01-07T08:00Z', '2030-01-07T08:45Z', 30, 15, 'Africa/Cairo', now(), now(), 1)",
            ("id", appointment), ("p", Guid.CreateVersion7()), ("v", Guid.CreateVersion7()), ("d", Guid.CreateVersion7()), ("s", Guid.CreateVersion7()), ("e", entry));
        await ExecuteAsync(connection,
            "INSERT INTO booking.outbox_messages (id, type, deduplication_key, payload, status, attempts, occurred_at_utc, next_attempt_at_utc) " +
            "VALUES (gen_random_uuid(), 'booking.appointment_confirmed.v1', @k, '{\"appointmentId\":\"x\"}', 'pending', 0, now(), now())",
            ("k", "appointment_confirmed:" + appointment));
    }
}
