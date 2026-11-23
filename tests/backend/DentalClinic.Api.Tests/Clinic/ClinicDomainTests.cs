using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Clinic.Domain;

namespace DentalClinic.Api.Tests.Clinic;

/// <summary>Application-side validation mirrors the database constraints (no database needed).</summary>
public sealed class ClinicDomainTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(30, -1)]
    public void Service_rejects_invalid_duration_or_buffer(int duration, int buffer) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Service("Checkup", duration, buffer));

    [Fact]
    public void Service_rejects_negative_price() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Service("Checkup", 30, 0, -1m));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Names_are_required(string name)
    {
        Assert.Throws<ArgumentException>(() => new Doctor(name));
        Assert.Throws<ArgumentException>(() => new Service(name, 30, 0));
    }

    [Fact]
    public void Names_are_trimmed_and_length_limited()
    {
        Assert.Equal("Dr. A", new Doctor("  Dr. A ").Name);
        Assert.Throws<ArgumentException>(() => new Doctor(new string('x', Doctor.NameMaxLength + 1)));
    }

    [Theory]
    [InlineData(12, 0, 12, 0)]
    [InlineData(13, 0, 12, 0)]
    public void Working_hours_require_start_before_end(int startHour, int startMinute, int endHour, int endMinute) =>
        Assert.Throws<ArgumentException>(() =>
            new DoctorWorkingHours(Guid.NewGuid(), DayOfWeek.Monday, new(startHour, startMinute), new(endHour, endMinute)));

    [Fact]
    public void Working_hours_reject_unknown_weekday() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DoctorWorkingHours(Guid.NewGuid(), (DayOfWeek)7, new(9, 0), new(12, 0)));

    [Fact]
    public void Partial_closure_requires_start_before_end() =>
        Assert.Throws<ArgumentException>(() =>
            DoctorScheduleException.PartialClosure(Guid.NewGuid(), new DateOnly(2027, 1, 1), new(12, 0), new(12, 0)));

    [Fact]
    public void Full_day_closure_has_no_times()
    {
        var closure = DoctorScheduleException.FullDayClosure(Guid.NewGuid(), new DateOnly(2027, 1, 1), "  ");

        Assert.Null(closure.StartLocalTime);
        Assert.Null(closure.EndLocalTime);
        Assert.Null(closure.Reason);
        Assert.Equal(ScheduleExceptionKind.Closed, closure.Kind);
    }

    [Theory]
    [InlineData("Doctors", "doctors")]
    [InlineData("DoctorWorkingHours", "doctor_working_hours")]
    [InlineData("DurationMinutes", "duration_minutes")]
    [InlineData("IsActive", "is_active")]
    [InlineData("PK_doctors", "pk_doctors")]
    [InlineData("FK_doctor_services_doctors_doctor_id", "fk_doctor_services_doctors_doctor_id")]
    [InlineData("IX_doctor_working_hours_doctor_id_weekday", "ix_doctor_working_hours_doctor_id_weekday")]
    [InlineData("HTTPStatusCode", "http_status_code")]
    [InlineData("Line2Address", "line2_address")]
    [InlineData("already_snake", "already_snake")]
    public void Snake_case_conversion(string input, string expected) =>
        Assert.Equal(expected, SnakeCaseNaming.ToSnakeCase(input));
}
