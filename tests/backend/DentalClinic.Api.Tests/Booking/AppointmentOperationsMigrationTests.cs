using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// MVP-014 migration <c>AppointmentOperations</c> (DEC-026): additive; existing appointments, history and staff booking
/// records keep their meaning (old staff records read as regular bookings without being updated); the status CHECKs
/// accept <c>no_show</c> and still reject anything else; the mode/reason CHECK and the append-only trigger hold; an
/// empty rollback works and a rollback with No-show or immediate evidence is refused.
/// </summary>
public sealed class AppointmentOperationsMigrationTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string Before = "20261126095722_BookingSettings";

    [Fact]
    public async Task Migration_keeps_existing_rows_accepts_no_show_and_immediate_evidence_and_refuses_a_data_bearing_rollback()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        var migrator = booking.GetService<IMigrator>();
        await migrator.MigrateAsync(Before, cancellationToken: Ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);

        // Pre-MVP-014 data: an online booking, and a staff booking with its record (8 columns, as written before).
        var legacyStaff = Guid.CreateVersion7();
        var legacyAppointment = Guid.CreateVersion7();
        var legacyPatient = Guid.CreateVersion7();
        await InsertAppointmentAsync(connection, "DC-AAAAA-11111", "'2030-01-07T09:00Z'", proof: Guid.CreateVersion7());
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await InsertAppointmentAsync(connection, "DC-AAAAA-22222", "'2030-01-07T11:00Z'", id: legacyAppointment, patient: legacyPatient, staff: legacyStaff);
            await ExecuteAsync(connection,
                "INSERT INTO booking.staff_bookings VALUES (gen_random_uuid(), @a, @s, 'key-0123456789abcdef', decode(repeat('00', 32), 'hex'), @p, 'created', now())",
                ("a", legacyAppointment), ("s", legacyStaff), ("p", legacyPatient));
            await transaction.CommitAsync(Ct);
        }

        const string Appointments = "SELECT reference || '|' || status || '|' || version FROM booking.appointments ORDER BY reference";
        var before = await QueryStringsAsync(connection, Appointments);

        await booking.Database.MigrateAsync(Ct);

        Assert.Empty(await booking.Database.GetPendingMigrationsAsync(Ct));
        Assert.False(booking.Database.HasPendingModelChanges(), "The EF model has changes not captured in a migration.");
        Assert.Equal(before, await QueryStringsAsync(connection, Appointments));
        Assert.Equal(["regular|-"], await QueryStringsAsync(connection, "SELECT booking_mode || '|' || coalesce(immediate_reason, '-') FROM booking.staff_bookings"));
        Assert.Equal(
            [
                "ck_appointment_history_from_status|CHECK (((from_status)::text = ANY ((ARRAY['confirmed'::character varying, 'checked_in'::character varying, 'in_progress'::character varying, 'completed'::character varying, 'cancelled'::character varying, 'no_show'::character varying])::text[])))",
                "ck_appointment_history_to_status|CHECK (((to_status)::text = ANY ((ARRAY['confirmed'::character varying, 'checked_in'::character varying, 'in_progress'::character varying, 'completed'::character varying, 'cancelled'::character varying, 'no_show'::character varying])::text[])))",
                "ck_appointments_status|CHECK (((status)::text = ANY ((ARRAY['confirmed'::character varying, 'checked_in'::character varying, 'in_progress'::character varying, 'completed'::character varying, 'cancelled'::character varying, 'no_show'::character varying])::text[])))",
            ],
            await QueryStringsAsync(connection,
                "SELECT conname || '|' || pg_get_constraintdef(oid) FROM pg_constraint WHERE conname IN ('ck_appointments_status', 'ck_appointment_history_from_status', 'ck_appointment_history_to_status') ORDER BY conname COLLATE \"C\""));

        // Status CHECKs: no_show is accepted, a misspelling is not.
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_appointments_status",
            () => ExecuteAsync(connection, "UPDATE booking.appointments SET status = 'noshow' WHERE reference = 'DC-AAAAA-11111'"));
        Assert.Equal(1, await ExecuteAsync(connection, "UPDATE booking.appointments SET status = 'no_show', version = 2 WHERE reference = 'DC-AAAAA-11111'"));

        // Mode/reason CHECK and the append-only trigger.
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_staff_bookings_immediate_reason", () => InsertStaffBookingAsync(connection, "'immediate'", "NULL"));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_staff_bookings_immediate_reason", () => InsertStaffBookingAsync(connection, "'immediate'", "'   '"));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_staff_bookings_immediate_reason", () => InsertStaffBookingAsync(connection, "'regular'", "'a reason'"));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_staff_bookings_booking_mode", () => InsertStaffBookingAsync(connection, "'urgent'", "'a reason'"));
        var immediate = await InsertStaffBookingAsync(connection, "'immediate'", "'Walk-in, doctor free now'");
        var refusedUpdate = await Assert.ThrowsAnyAsync<PostgresException>(() =>
            ExecuteAsync(connection, "UPDATE booking.staff_bookings SET immediate_reason = 'changed' WHERE appointment_id = @a", ("a", immediate)));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, refusedUpdate.SqlState);

        // Rollback is refused while No-show or immediate evidence exists, and drops nothing.
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => migrator.MigrateAsync(Before, cancellationToken: Ct));
        Assert.Contains("Cannot roll back AppointmentOperations", FindPostgresException(refused)?.MessageText ?? refused.Message, StringComparison.Ordinal);
        Assert.Equal(["20261201092926_AppointmentSubjects"], await booking.Database.GetPendingMigrationsAsync(Ct)); // only the empty later migration rolled back
        Assert.Equal(["immediate|1", "regular|1"], await QueryStringsAsync(connection,
            "SELECT booking_mode || '|' || count(*) FROM booking.staff_bookings GROUP BY booking_mode ORDER BY booking_mode COLLATE \"C\""));
    }

    [Fact]
    public async Task Without_no_show_or_immediate_evidence_the_migration_rolls_back_and_reapplies()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await booking.Database.MigrateAsync(Ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await InsertAppointmentAsync(connection, "DC-AAAAA-33333", "'2030-01-07T09:00Z'", proof: Guid.CreateVersion7());

        await booking.GetService<IMigrator>().MigrateAsync(Before, cancellationToken: Ct);

        Assert.Empty(await QueryStringsAsync(connection,
            "SELECT column_name FROM information_schema.columns WHERE table_schema = 'booking' AND table_name = 'staff_bookings' AND column_name IN ('booking_mode', 'immediate_reason')"));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_appointments_status",
            () => ExecuteAsync(connection, "UPDATE booking.appointments SET status = 'no_show'"));
        await booking.Database.MigrateAsync(Ct);
        Assert.Empty(await booking.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(["DC-AAAAA-33333|confirmed"], await QueryStringsAsync(connection, "SELECT reference || '|' || status FROM booking.appointments"));
    }

    private static async Task<Guid> InsertStaffBookingAsync(NpgsqlConnection connection, string mode, string reason)
    {
        var staff = Guid.CreateVersion7();
        var appointment = Guid.CreateVersion7();
        var patient = Guid.CreateVersion7();
        var reference = "DC-BBBBB-" + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant().Replace('I', '1').Replace('L', '1').Replace('O', '0').Replace('U', 'V');
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await InsertAppointmentAsync(connection, reference, "'2030-01-08T09:00Z'", id: appointment, patient: patient, staff: staff);
        await ExecuteAsync(connection,
            "INSERT INTO booking.staff_bookings (id, appointment_id, staff_account_id, idempotency_key, request_fingerprint, patient_id, patient_registration, created_at_utc, booking_mode, immediate_reason) " +
            $"VALUES (gen_random_uuid(), @a, @s, @k, decode(repeat('00', 32), 'hex'), @p, 'created', now(), {mode}, {reason})",
            ("a", appointment), ("s", staff), ("k", "key-" + Guid.NewGuid().ToString("N")), ("p", patient));
        await transaction.CommitAsync(Ct);
        return appointment;
    }

    private static async Task InsertAppointmentAsync(NpgsqlConnection connection, string reference, string start, Guid? id = null, Guid? proof = null, Guid? patient = null, Guid? staff = null)
    {
        var entry = Guid.CreateVersion7();
        await ExecuteAsync(connection,
            $"INSERT INTO booking.calendar_entries VALUES (@e, @d, 'appointment', {start}, {start}::timestamptz + interval '45 minutes', true, now(), now())",
            ("e", entry), ("d", Guid.CreateVersion7()));
        var columns = "id, reference, patient_id, verification_proof_id, doctor_id, service_id, calendar_entry_id, status, start_at_utc, end_at_utc, duration_minutes, buffer_minutes, time_zone_id, created_at_utc, updated_at_utc, version";
        var values = $"@id, '{reference}', @p, @v, @d, @s, @e, 'confirmed', {start}, {start}::timestamptz + interval '45 minutes', 30, 15, 'Africa/Cairo', now(), now(), 1";
        if (staff is not null)
        {
            columns += ", source, created_by_staff_id";
            values += ", 'staff', @staff";
        }

        await ExecuteAsync(connection, $"INSERT INTO booking.appointments ({columns}) VALUES ({values})",
            ("id", id ?? Guid.CreateVersion7()), ("p", patient ?? Guid.CreateVersion7()), ("v", (object?)proof ?? DBNull.Value),
            ("d", Guid.CreateVersion7()), ("s", Guid.CreateVersion7()), ("e", entry), ("staff", (object?)staff ?? DBNull.Value));
    }
}
