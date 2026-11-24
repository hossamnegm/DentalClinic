using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Clinic.Domain;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Clinic;

/// <summary>
/// Database-level invariants, proven with raw SQL so they hold even if application validation is bypassed.
/// </summary>
public sealed class ClinicConstraintTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    // ---- services ----

    [Theory]
    [InlineData(0, 0, "ck_services_duration_minutes_positive")]
    [InlineData(-15, 0, "ck_services_duration_minutes_positive")]
    [InlineData(30, -1, "ck_services_buffer_minutes_non_negative")]
    public async Task Service_duration_and_buffer_are_enforced(int duration, int buffer, string constraint)
    {
        await ArrangeEmptyDatabaseAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, constraint, () => InsertServiceAsync(duration: duration, buffer: buffer));
        Assert.Equal(0, await CountAsync("services"));
    }

    [Fact]
    public async Task Service_with_zero_buffer_and_no_price_is_valid()
    {
        await ArrangeEmptyDatabaseAsync();

        await InsertServiceAsync(duration: 1, buffer: 0, price: null);

        Assert.Equal(1, await CountAsync("services"));
    }

    [Fact]
    public async Task Service_price_cannot_be_negative()
    {
        await ArrangeEmptyDatabaseAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_services_price_non_negative", () => InsertServiceAsync(price: -0.01m));
    }

    [Fact]
    public async Task Blank_names_are_rejected()
    {
        await ArrangeEmptyDatabaseAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_doctors_name_not_blank", () => InsertDoctorAsync(name: "   "));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_services_name_not_blank", () => InsertServiceAsync(name: ""));
    }

    // ---- doctor_services ----

    [Fact]
    public async Task Doctor_service_pair_is_unique()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();
        var service = await InsertServiceAsync();
        await LinkAsync(doctor, service);

        await AssertRejectedAsync(PostgresErrorCodes.UniqueViolation, "pk_doctor_services", () => LinkAsync(doctor, service));
    }

    [Fact]
    public async Task Doctor_service_requires_existing_doctor_and_service()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();
        var service = await InsertServiceAsync();

        await AssertRejectedAsync(PostgresErrorCodes.ForeignKeyViolation, "fk_doctor_services_doctors_doctor_id", () => LinkAsync(Guid.CreateVersion7(), service));
        await AssertRejectedAsync(PostgresErrorCodes.ForeignKeyViolation, "fk_doctor_services_services_service_id", () => LinkAsync(doctor, Guid.CreateVersion7()));
    }

    [Fact]
    public async Task One_service_can_be_offered_by_several_doctors()
    {
        await ArrangeEmptyDatabaseAsync();
        var service = await InsertServiceAsync();
        await LinkAsync(await InsertDoctorAsync("A"), service);
        await LinkAsync(await InsertDoctorAsync("B"), service);

        Assert.Equal(2, await CountAsync("doctor_services"));
    }

    // ---- deactivation and referential integrity ----
    // ON DELETE RESTRICT: PostgreSQL reports SQLSTATE 23001 (restrict_violation) when a referenced row is deleted.

    [Fact]
    public async Task Referenced_doctor_and_service_cannot_be_deleted()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();
        var service = await InsertServiceAsync();
        await LinkAsync(doctor, service);

        await AssertRejectedAsync(PostgresErrorCodes.RestrictViolation, "fk_doctor_services_doctors_doctor_id",
            () => ExecuteAsync("DELETE FROM clinic.doctors WHERE id = @id", ("id", doctor)));
        await AssertRejectedAsync(PostgresErrorCodes.RestrictViolation, "fk_doctor_services_services_service_id",
            () => ExecuteAsync("DELETE FROM clinic.services WHERE id = @id", ("id", service)));
    }

    [Fact]
    public async Task Doctor_with_schedule_cannot_be_deleted()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();
        await InsertWorkingHoursAsync(doctor, 1, "09:00", "12:00");

        await AssertRejectedAsync(PostgresErrorCodes.RestrictViolation, "fk_doctor_working_hours_doctors_doctor_id",
            () => ExecuteAsync("DELETE FROM clinic.doctors WHERE id = @id", ("id", doctor)));
    }

    [Fact]
    public async Task Deactivation_keeps_doctor_service_and_their_relationships()
    {
        await ArrangeEmptyDatabaseAsync();
        Guid doctorId;
        Guid serviceId;
        await using (var scope = Database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var doctor = new Doctor("Doctor");
            var service = new Service("Checkup", 30, 10);
            db.AddRange(doctor, service, new DoctorService(doctor.Id, service.Id), new DoctorWorkingHours(doctor.Id, DayOfWeek.Monday, new(9, 0), new(12, 0)));
            await db.SaveChangesAsync(Ct);
            (doctorId, serviceId) = (doctor.Id, service.Id);

            doctor.Deactivate();
            service.Deactivate();
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = Database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            Assert.False((await db.Doctors.SingleAsync(d => d.Id == doctorId, Ct)).IsActive);
            Assert.False((await db.Services.SingleAsync(s => s.Id == serviceId, Ct)).IsActive);
            Assert.Equal(1, await db.DoctorServices.CountAsync(Ct));
            Assert.Equal(1, await db.DoctorWorkingHours.CountAsync(Ct));
        }
    }

    // ---- schedule exceptions ----

    [Fact]
    public async Task Full_day_and_partial_closures_are_valid()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();

        await using (var scope = Database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            db.AddRange(
                DoctorScheduleException.FullDayClosure(doctor, new DateOnly(2027, 1, 7), "Holiday"),
                DoctorScheduleException.PartialClosure(doctor, new DateOnly(2027, 1, 8), new(13, 0), new(15, 0)));
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = Database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var stored = await db.DoctorScheduleExceptions.OrderBy(e => e.LocalDate).ToListAsync(Ct);
            Assert.Equal(2, stored.Count);
            Assert.All(stored, e => Assert.Equal(ScheduleExceptionKind.Closed, e.Kind));
            Assert.Null(stored[0].StartLocalTime);
            Assert.Equal(new TimeOnly(13, 0), stored[1].StartLocalTime);
        }
    }

    [Theory]
    [InlineData("closed", "10:00", null, "ck_doctor_schedule_exceptions_period")]
    [InlineData("closed", null, "10:00", "ck_doctor_schedule_exceptions_period")]
    [InlineData("closed", "12:00", "12:00", "ck_doctor_schedule_exceptions_period")]
    [InlineData("closed", "15:00", "12:00", "ck_doctor_schedule_exceptions_period")]
    [InlineData("open", null, null, "ck_doctor_schedule_exceptions_kind")]
    public async Task Invalid_schedule_exceptions_are_rejected(string kind, string? start, string? end, string constraint)
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, constraint, () => ExecuteAsync(
            "INSERT INTO clinic.doctor_schedule_exceptions (id, doctor_id, local_date, kind, start_local_time, end_local_time) VALUES (@id, @d, @date, @kind, @s, @e)",
            ("id", Guid.CreateVersion7()), ("d", doctor), ("date", new DateOnly(2027, 1, 7)), ("kind", kind),
            ("s", start is null ? null : TimeOnly.Parse(start)), ("e", end is null ? null : TimeOnly.Parse(end))));
    }

    [Fact]
    public async Task Schedule_exception_requires_existing_doctor()
    {
        await ArrangeEmptyDatabaseAsync();

        await AssertRejectedAsync(PostgresErrorCodes.ForeignKeyViolation, "fk_doctor_schedule_exceptions_doctors_doctor_id", () => ExecuteAsync(
            "INSERT INTO clinic.doctor_schedule_exceptions (id, doctor_id, local_date, kind) VALUES (@id, @d, @date, 'closed')",
            ("id", Guid.CreateVersion7()), ("d", Guid.CreateVersion7()), ("date", new DateOnly(2027, 1, 7))));
    }
}
