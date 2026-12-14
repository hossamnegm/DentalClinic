using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>MVP-009 migrations (DEC-022): additive, existing staff history preserved, data-bearing rollback refused.</summary>
public sealed class PatientSelfServiceMigrationTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string BookingBefore = "20261125093951_ManualCalendarBlocks";
    private const string PatientsBefore = "20261124104023_KeyedOtpVerifier";

    [Fact]
    public async Task Booking_migration_keeps_existing_staff_history_enforces_one_actor_and_refuses_rollback_once_a_patient_cancelled()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await booking.GetService<IMigrator>().MigrateAsync(BookingBefore, cancellationToken: Ct);

        var appointment = Guid.CreateVersion7();
        var staff = Guid.CreateVersion7();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        var entry = Guid.CreateVersion7();
        await ExecuteAsync(connection,
            "INSERT INTO booking.calendar_entries VALUES (@e, @d, 'appointment', '2030-01-07T09:00Z', '2030-01-07T09:45Z', false, now(), now())",
            ("e", entry), ("d", Guid.CreateVersion7()));
        await ExecuteAsync(connection,
            "INSERT INTO booking.appointments (id, reference, patient_id, verification_proof_id, doctor_id, service_id, calendar_entry_id, status, start_at_utc, end_at_utc, duration_minutes, buffer_minutes, time_zone_id, created_at_utc, updated_at_utc, version) " +
            "VALUES (@id, 'DC-AAAAA-CCCCC', @p, @v, @d, @s, @e, 'cancelled', '2030-01-07T09:00Z', '2030-01-07T09:45Z', 30, 15, 'Africa/Cairo', now(), now(), 2)",
            ("id", appointment), ("p", Guid.CreateVersion7()), ("v", Guid.CreateVersion7()), ("d", Guid.CreateVersion7()), ("s", Guid.CreateVersion7()), ("e", entry));
        const string history = "INSERT INTO booking.appointment_history (id, appointment_id, operation_id, action, staff_account_id, from_status, to_status, " +
            "from_start_at_utc, from_end_at_utc, to_start_at_utc, to_end_at_utc, reason, version_after, occurred_at_utc, from_time_zone_id, to_time_zone_id) " +
            "VALUES (gen_random_uuid(), @a, gen_random_uuid(), 'cancelled', @s, 'confirmed', 'cancelled', '2030-01-07T09:00Z', '2030-01-07T09:45Z', '2030-01-07T09:00Z', '2030-01-07T09:45Z', 'Staff', 2, now(), 'Africa/Cairo', 'Africa/Cairo')";
        await ExecuteAsync(connection, history, ("a", appointment), ("s", staff));

        await booking.Database.MigrateAsync(Ct);

        Assert.False(booking.Database.HasPendingModelChanges());
        Assert.Equal([$"staff|{staff}|"], await QueryStringsAsync(connection, "SELECT actor || '|' || staff_account_id || '|' || coalesce(patient_actor_id::text, '') FROM booking.appointment_history"));
        Assert.Empty(await QueryStringsAsync(connection,
            "SELECT column_default FROM information_schema.columns WHERE table_schema = 'booking' AND table_name = 'appointment_history' AND column_name = 'actor' AND column_default IS NOT NULL"));

        // Exactly one actor id; patients only cancel; history stays append-only.
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_appointment_history_actor", () => ExecuteAsync(connection,
            "INSERT INTO booking.appointment_history (id, appointment_id, operation_id, action, actor, staff_account_id, patient_actor_id, from_status, to_status, from_start_at_utc, from_end_at_utc, to_start_at_utc, to_end_at_utc, version_after, occurred_at_utc, from_time_zone_id, to_time_zone_id) " +
            "VALUES (gen_random_uuid(), @a, gen_random_uuid(), 'cancelled', 'patient', @s, gen_random_uuid(), 'confirmed', 'cancelled', now(), now() + interval '1 hour', now(), now() + interval '1 hour', 3, now(), 'Africa/Cairo', 'Africa/Cairo')",
            ("a", appointment), ("s", staff)));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_appointment_history_actor", () => ExecuteAsync(connection,
            "INSERT INTO booking.appointment_history (id, appointment_id, operation_id, action, actor, patient_actor_id, from_status, to_status, from_start_at_utc, from_end_at_utc, to_start_at_utc, to_end_at_utc, version_after, occurred_at_utc, from_time_zone_id, to_time_zone_id) " +
            "VALUES (gen_random_uuid(), @a, gen_random_uuid(), 'rescheduled', 'patient', gen_random_uuid(), 'confirmed', 'confirmed', now(), now() + interval '1 hour', now(), now() + interval '1 hour', 3, now(), 'Africa/Cairo', 'Africa/Cairo')",
            ("a", appointment)));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_appointment_history_actor", () => ExecuteAsync(connection,
            "INSERT INTO booking.appointment_history (id, appointment_id, operation_id, action, actor, from_status, to_status, from_start_at_utc, from_end_at_utc, to_start_at_utc, to_end_at_utc, version_after, occurred_at_utc, from_time_zone_id, to_time_zone_id) " +
            "VALUES (gen_random_uuid(), @a, gen_random_uuid(), 'cancelled', 'staff', 'confirmed', 'cancelled', now(), now() + interval '1 hour', now(), now() + interval '1 hour', 3, now(), 'Africa/Cairo', 'Africa/Cairo')",
            ("a", appointment)));

        // Staff-only data rolls back to the previous schema (staff id NOT NULL again) and reapplies.
        await booking.GetService<IMigrator>().MigrateAsync(BookingBefore, cancellationToken: Ct);
        Assert.Equal(["NO"], await QueryStringsAsync(connection,
            "SELECT is_nullable FROM information_schema.columns WHERE table_schema = 'booking' AND table_name = 'appointment_history' AND column_name = 'staff_account_id'"));
        Assert.Empty(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking' AND tablename = 'patient_operations'"));
        await booking.Database.MigrateAsync(Ct);

        // Once a patient cancellation exists, rollback is refused and nothing is dropped.
        await ExecuteAsync(connection,
            "INSERT INTO booking.appointment_history (id, appointment_id, operation_id, action, actor, patient_actor_id, from_status, to_status, from_start_at_utc, from_end_at_utc, to_start_at_utc, to_end_at_utc, version_after, occurred_at_utc, from_time_zone_id, to_time_zone_id) " +
            "VALUES (gen_random_uuid(), @a, gen_random_uuid(), 'cancelled', 'patient', gen_random_uuid(), 'confirmed', 'cancelled', now(), now() + interval '1 hour', now(), now() + interval '1 hour', 3, now(), 'Africa/Cairo', 'Africa/Cairo')",
            ("a", appointment));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => booking.GetService<IMigrator>().MigrateAsync(BookingBefore, cancellationToken: Ct));
        Assert.Contains("Cannot roll back PatientSelfService", FindPostgresException(refused)?.MessageText ?? refused.Message, StringComparison.Ordinal);
        Assert.Equal(["20261125142452_StaffBooking", "20261126095722_BookingSettings", "20261126154444_AppointmentOperations", "20261201092926_AppointmentSubjects"], await booking.Database.GetPendingMigrationsAsync(Ct)); // only the empty later migrations rolled back
        Assert.Equal(["2"], await QueryStringsAsync(connection, "SELECT count(*)::text FROM booking.appointment_history"));
    }

    [Fact]
    public async Task Patients_migration_adds_management_proofs_rolls_back_on_an_empty_database_and_reapplies()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var patients = scope.ServiceProvider.GetRequiredService<PatientsDbContext>();
        await patients.Database.MigrateAsync(Ct);
        Assert.False(patients.Database.HasPendingModelChanges());
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        Assert.Equal(
            [
                "channel_changes", "channel_grants", "contact_points", "identity_markers", "management_proofs", "otp_challenges",
                "patient_identity_verifications", "patient_merge_members", "patient_merges", "patient_name_revisions", "patient_registration_keys", "patient_relationships",
                "patient_revisions", "patients", "review_cases", "verification_proofs",
            ],
            await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'patients' AND tablename <> '__ef_migrations_history' ORDER BY tablename"));
        Assert.Equal(["YES"], await QueryStringsAsync(connection,
            "SELECT is_nullable FROM information_schema.columns WHERE table_schema = 'patients' AND table_name = 'management_proofs' AND column_name = 'patient_id'"));

        await patients.GetService<IMigrator>().MigrateAsync(PatientsBefore, cancellationToken: Ct);
        Assert.Empty(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'patients' AND tablename = 'management_proofs'"));
        await patients.Database.MigrateAsync(Ct);
        Assert.Empty(await patients.Database.GetPendingMigrationsAsync(Ct));
    }
}
