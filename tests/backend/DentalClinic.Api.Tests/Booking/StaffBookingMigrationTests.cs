using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>MVP-010 migrations (DEC-023): additive, existing rows keep their meaning, data-bearing rollback refused.</summary>
public sealed class StaffBookingMigrationTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string BookingBefore = "20261125122733_PatientSelfService";
    private const string PatientsBefore = "20261125122351_PatientManagementProofs";

    [Fact]
    public async Task Booking_migration_keeps_online_bookings_as_patient_origin_rolls_back_empty_and_refuses_once_staff_bookings_exist()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await booking.GetService<IMigrator>().MigrateAsync(BookingBefore, cancellationToken: Ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        var proof = Guid.CreateVersion7();
        await InsertAppointmentAsync(connection, "DC-AAAAA-11111", "'2030-01-07T09:00Z'", proof: proof);

        await booking.Database.MigrateAsync(Ct);

        Assert.False(booking.Database.HasPendingModelChanges());
        Assert.Equal([$"patient|{proof}|"], await QueryStringsAsync(connection,
            "SELECT source || '|' || verification_proof_id || '|' || coalesce(created_by_staff_id::text, '') FROM booking.appointments"));
        Assert.Equal(["YES"], await QueryStringsAsync(connection,
            "SELECT is_nullable FROM information_schema.columns WHERE table_schema = 'booking' AND table_name = 'appointments' AND column_name = 'verification_proof_id'"));
        Assert.Equal(["ix_appointments_verification_proof_id"], await QueryStringsAsync(connection,
            "SELECT indexname FROM pg_indexes WHERE schemaname = 'booking' AND indexname = 'ix_appointments_verification_proof_id' AND indexdef LIKE 'CREATE UNIQUE%'"));
        Assert.Equal(["tr_appointments_provenance_immutable", "tr_appointments_staff_record_required", "tr_staff_bookings_append_only", "tr_staff_bookings_match_appointment"],
            await QueryStringsAsync(connection, "SELECT tgname FROM pg_trigger WHERE tgname IN ('tr_appointments_provenance_immutable', 'tr_appointments_staff_record_required', 'tr_staff_bookings_append_only', 'tr_staff_bookings_match_appointment') ORDER BY tgname"));

        // Patient-origin data only: rollback restores the previous schema exactly (proof NOT NULL again) and reapplies.
        await booking.GetService<IMigrator>().MigrateAsync(BookingBefore, cancellationToken: Ct);
        Assert.Equal(["NO"], await QueryStringsAsync(connection,
            "SELECT is_nullable FROM information_schema.columns WHERE table_schema = 'booking' AND table_name = 'appointments' AND column_name = 'verification_proof_id'"));
        Assert.Empty(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking' AND tablename = 'staff_bookings'"));
        Assert.Empty(await QueryStringsAsync(connection, "SELECT proname FROM pg_proc WHERE proname IN ('appointment_provenance_immutable', 'staff_bookings_append_only', 'staff_bookings_match_appointment', 'staff_appointment_requires_record')"));
        await booking.Database.MigrateAsync(Ct);

        // A staff booking (appointment + its record, one transaction) makes rollback refuse and drop nothing.
        var staff = Guid.CreateVersion7();
        var appointment = Guid.CreateVersion7();
        var patient = Guid.CreateVersion7();
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await InsertAppointmentAsync(connection, "DC-AAAAA-22222", "'2030-01-07T11:00Z'", id: appointment, patient: patient, staff: staff);
            await ExecuteAsync(connection,
                "INSERT INTO booking.staff_bookings VALUES (gen_random_uuid(), @a, @s, 'key-0123456789abcdef', decode(repeat('00', 32), 'hex'), @p, 'created', now())",
                ("a", appointment), ("s", staff), ("p", patient));
            await transaction.CommitAsync(Ct);
        }

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => booking.GetService<IMigrator>().MigrateAsync(BookingBefore, cancellationToken: Ct));
        Assert.Contains("Cannot roll back StaffBooking", FindPostgresException(refused)?.MessageText ?? refused.Message, StringComparison.Ordinal);
        Assert.Equal(["20261126095722_BookingSettings", "20261126154444_AppointmentOperations", "20261201092926_AppointmentSubjects"], await booking.Database.GetPendingMigrationsAsync(Ct)); // only the empty later migration rolled back
        Assert.Equal(["patient", "staff"], await QueryStringsAsync(connection, "SELECT source FROM booking.appointments ORDER BY source"));
        Assert.Equal(["1"], await QueryStringsAsync(connection, "SELECT count(*)::text FROM booking.staff_bookings"));
    }

    [Fact]
    public async Task Patients_migration_marks_existing_patients_as_otp_registered_and_refuses_rollback_once_staff_entered_patients_exist()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var patients = scope.ServiceProvider.GetRequiredService<PatientsDbContext>();
        await patients.GetService<IMigrator>().MigrateAsync(PatientsBefore, cancellationToken: Ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await ExecuteAsync(connection, "INSERT INTO patients.patients VALUES (gen_random_uuid(), 'Online Patient', '+15550100801', now(), now())");

        await patients.Database.MigrateAsync(Ct);

        Assert.False(patients.Database.HasPendingModelChanges());
        Assert.Equal(["otp|"], await QueryStringsAsync(connection, "SELECT registered_via || '|' || coalesce(registered_by_staff_id::text, '') FROM patients.patients"));
        Assert.Empty(await QueryStringsAsync(connection,
            "SELECT column_default FROM information_schema.columns WHERE table_schema = 'patients' AND table_name = 'patients' AND column_name = 'registered_via' AND column_default IS NOT NULL"));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_patients_registration", () => ExecuteAsync(connection,
            "INSERT INTO patients.patients VALUES (gen_random_uuid(), 'No Staff Id', '+15550100802', now(), now(), NULL, 'staff')"));

        await patients.GetService<IMigrator>().MigrateAsync(PatientsBefore, cancellationToken: Ct); // OTP-only data: allowed
        Assert.Empty(await QueryStringsAsync(connection, "SELECT column_name FROM information_schema.columns WHERE table_schema = 'patients' AND table_name = 'patients' AND column_name LIKE 'registered_%'"));
        // Only up to this migration, so that its own rollback guard is the one exercised.
        await patients.GetService<IMigrator>().MigrateAsync("20261125142135_StaffPatientRegistration", cancellationToken: Ct);

        await ExecuteAsync(connection, "INSERT INTO patients.patients VALUES (gen_random_uuid(), 'Staff Patient', '+15550100803', now(), now(), gen_random_uuid(), 'staff')");
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => patients.GetService<IMigrator>().MigrateAsync(PatientsBefore, cancellationToken: Ct));
        Assert.Contains("Cannot roll back StaffPatientRegistration", FindPostgresException(refused)?.MessageText ?? refused.Message, StringComparison.Ordinal);
        Assert.Equal(["otp", "staff"], await QueryStringsAsync(connection, "SELECT registered_via FROM patients.patients ORDER BY registered_via"));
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
