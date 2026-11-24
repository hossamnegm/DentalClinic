using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Clinic.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests.Clinic;

/// <summary>The Clinic-owned read contract used by Booking, against real PostgreSQL.</summary>
public sealed class ClinicScheduleReaderTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private static readonly DateOnly Sunday = new(2030, 1, 6);

    [Fact]
    public async Task Returns_duration_buffer_weekday_windows_and_closures_for_the_date_only()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();
        var service = await InsertServiceAsync(duration: 30, buffer: 10);
        await LinkAsync(doctor, service);
        await InsertWorkingHoursAsync(doctor, 0, "17:00", "21:00");
        await InsertWorkingHoursAsync(doctor, 0, "10:00", "14:00");
        await InsertWorkingHoursAsync(doctor, 1, "08:00", "09:00"); // Monday: not this date
        await InsertClosureAsync(doctor, Sunday, "18:00", "19:00");
        await InsertClosureAsync(doctor, Sunday, "11:00", "11:30");
        await InsertClosureAsync(doctor, Sunday.AddDays(7)); // another date

        var result = await ReadAsync(doctor, service, Sunday);

        Assert.Equal(ScheduleLookupStatus.Found, result.Status);
        var schedule = result.Schedule!;
        Assert.Equal((30, 10), (schedule.DurationMinutes, schedule.BufferMinutes));
        Assert.Equal([W("10:00", "14:00"), W("17:00", "21:00")], schedule.WorkingWindows);
        Assert.False(schedule.ClosedAllDay);
        Assert.Equal([W("11:00", "11:30"), W("18:00", "19:00")], schedule.Closures);
        Assert.Equal(Sunday, schedule.LocalDate);
    }

    [Fact]
    public async Task A_closure_without_times_closes_the_whole_day()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await BookablePairAsync();
        await InsertClosureAsync(doctor, Sunday);

        var result = await ReadAsync(doctor, service, Sunday);

        Assert.True(result.Schedule!.ClosedAllDay);
    }

    [Fact]
    public async Task Inactive_or_missing_doctors_and_services_and_unoffered_pairs_are_reported()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await BookablePairAsync();
        var inactiveDoctor = await InsertDoctorAsync(isActive: false);
        var inactiveService = await InsertServiceAsync(isActive: false);
        var otherService = await InsertServiceAsync();
        await LinkAsync(inactiveDoctor, service);
        await LinkAsync(doctor, inactiveService);

        Assert.Equal(ScheduleLookupStatus.DoctorNotFound, (await ReadAsync(Guid.CreateVersion7(), service, Sunday)).Status);
        Assert.Equal(ScheduleLookupStatus.DoctorNotFound, (await ReadAsync(inactiveDoctor, service, Sunday)).Status);
        Assert.Equal(ScheduleLookupStatus.ServiceNotFound, (await ReadAsync(doctor, Guid.CreateVersion7(), Sunday)).Status);
        Assert.Equal(ScheduleLookupStatus.ServiceNotFound, (await ReadAsync(doctor, inactiveService, Sunday)).Status);
        Assert.Equal(ScheduleLookupStatus.ServiceNotOfferedByDoctor, (await ReadAsync(doctor, otherService, Sunday)).Status);
        Assert.Null((await ReadAsync(doctor, otherService, Sunday)).Schedule);
    }

    private async Task<(Guid Doctor, Guid Service)> BookablePairAsync()
    {
        var doctor = await InsertDoctorAsync();
        var service = await InsertServiceAsync();
        await LinkAsync(doctor, service);
        await InsertWorkingHoursAsync(doctor, 0, "10:00", "14:00");
        return (doctor, service);
    }

    private async Task<ScheduleLookupResult> ReadAsync(Guid doctor, Guid service, DateOnly date)
    {
        await using var scope = Database.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IClinicScheduleReader>().GetDayScheduleAsync(doctor, service, date, Ct);
    }

    private static LocalTimeWindow W(string start, string end) => new(TimeOnly.Parse(start), TimeOnly.Parse(end));
}
