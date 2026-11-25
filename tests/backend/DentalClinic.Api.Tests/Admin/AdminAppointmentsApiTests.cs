using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// GET /api/admin/appointments[/{reference}] on real PostgreSQL with appointments created through the real public
/// booking flow. "Now" is Saturday 2030-01-05 12:00 Cairo (UTC+2); the default range is Sat 5 … Fri 11 January.
/// </summary>
public sealed class AdminAppointmentsApiTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private readonly CallCounter counter = new();

    private ApiFactory CountingFactory() => DevFactory(configure: services =>
    {
        services.AddSingleton(counter);
        services.Decorate<IClinicDirectory>((inner, sp) => new CountingClinicDirectory(inner, sp.GetRequiredService<CallCounter>()));
        services.Decorate<IPatientContactReader>((inner, sp) => new CountingContactReader(inner, sp.GetRequiredService<CallCounter>()));
    });

    private async Task<string> BookAsync(ApiFactory factory, HttpClient client, Guid doctor, Guid service, string startUtc, int phone, string name)
    {
        var token = await VerifyPhoneAsync(factory, client, Phone(phone), name);
        var response = await PostAsync(client, "/api/appointments", Booking(doctor, service, startUtc, token), NewKey());
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response.Body.RootElement.GetProperty("reference").GetString()!;
    }

    /// <summary>Two doctors on Sunday 6 Jan, one Monday 13 Jan appointment (outside the default 7-day range).</summary>
    private async Task<Seeded> SeedAsync(ApiFactory factory)
    {
        var (doctorA, serviceA) = await SeedBookableAsync(duration: 30, buffer: 15, weekday: 0, start: "10:00", end: "13:00");
        await ExecuteAsync("UPDATE clinic.doctors SET name = 'Dr. Alpha' WHERE id = @id", ("id", doctorA));
        await ExecuteAsync("UPDATE clinic.services SET name = 'Checkup' WHERE id = @id", ("id", serviceA));
        var doctorB = await InsertDoctorAsync("Dr. Beta");
        await LinkAsync(doctorB, serviceA);
        await InsertWorkingHoursAsync(doctorB, 0, "10:00", "13:00");
        await InsertWorkingHoursAsync(doctorA, 1, "10:00", "13:00");
        using var client = factory.CreateClient();

        return new Seeded(doctorA, doctorB, serviceA,
            A10: await BookAsync(factory, client, doctorA, serviceA, "2030-01-06T08:00:00Z", 600, "Patient One"),
            B10: await BookAsync(factory, client, doctorB, serviceA, "2030-01-06T08:00:00Z", 601, "Patient Two"),
            A11: await BookAsync(factory, client, doctorA, serviceA, "2030-01-06T09:00:00Z", 602, "Patient Three"),
            B12: await BookAsync(factory, client, doctorB, serviceA, "2030-01-06T10:00:00Z", 603, "Patient Four"),
            NextMonday: await BookAsync(factory, client, doctorA, serviceA, "2030-01-07T08:00:00Z", 604, "Patient Five"));
    }

    [Fact]
    public async Task Default_listing_is_today_plus_six_days_in_clinic_time_ordered_with_labels_and_contacts()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = CountingFactory();
        var seeded = await SeedAsync(factory);
        await ProvisionAsync(factory);
        using var admin = await SignedInAsync(factory);
        counter.Reset();

        var page = await admin.GetAsync("/api/admin/appointments");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        AssertNoStore(page.Raw);
        var root = page.Body.RootElement;
        Assert.Equal("2030-01-05", root.GetProperty("from").GetString());
        Assert.Equal("2030-01-11", root.GetProperty("to").GetString());
        Assert.Equal("Africa/Cairo", root.GetProperty("timeZone").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("nextCursor").ValueKind);
        var items = root.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(5, items.Count);

        // Ordered by start, then id (equal 10:00 starts on two doctors keep a stable order).
        var starts = items.Select(i => i.GetProperty("startAtUtc").GetString()).ToList();
        Assert.Equal(["2030-01-06T08:00:00Z", "2030-01-06T08:00:00Z", "2030-01-06T09:00:00Z", "2030-01-06T10:00:00Z", "2030-01-07T08:00:00Z"], starts);
        var ids = items.Take(2).Select(i => i.GetProperty("id").GetString()!).ToList();
        Assert.Equal([.. ids.Order(StringComparer.Ordinal)], ids); // PostgreSQL uuid order = canonical text order

        var first = items.Single(i => i.GetProperty("reference").GetString() == seeded.A11);
        Assert.Equal(
            ["appointmentEndLocal", "bufferMinutes", "calendarDate", "calendarEndLocal", "calendarStartLocal", "createdAtUtc", "createdByStaffId", "doctor", "durationMinutes", "id", "occupiedUntilUtc", "patient", "reference", "service", "source", "startAtUtc", "startLocal", "status", "timeZone", "version"],
            first.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("confirmed", first.GetProperty("status").GetString());
        Assert.Equal("2030-01-06T11:00:00+02:00", first.GetProperty("startLocal").GetString());
        Assert.Equal("2030-01-06T11:30:00+02:00", first.GetProperty("appointmentEndLocal").GetString()); // treatment end
        Assert.Equal("2030-01-06T09:45:00Z", first.GetProperty("occupiedUntilUtc").GetString()); // + 15 min buffer
        Assert.Equal(30, first.GetProperty("durationMinutes").GetInt32());
        Assert.Equal(15, first.GetProperty("bufferMinutes").GetInt32());
        Assert.Equal("Dr. Alpha", first.GetProperty("doctor").GetProperty("name").GetString());
        Assert.Equal("Checkup", first.GetProperty("service").GetProperty("name").GetString());
        Assert.Equal("Patient Three", first.GetProperty("patient").GetProperty("fullName").GetString());
        Assert.Equal(Phone(602), first.GetProperty("patient").GetProperty("phoneE164").GetString());

        // One batched Clinic call and one batched Patients call for the whole page (no N+1).
        Assert.Equal(1, counter.ClinicCalls);
        Assert.Equal(1, counter.PatientCalls);
        Assert.Equal(2, counter.LastDoctorIds);
        Assert.Equal(5, counter.LastPatientIds);
    }

    [Fact]
    public async Task Date_range_doctor_status_and_reference_filters_narrow_the_listing()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        var seeded = await SeedAsync(factory);
        await ProvisionAsync(factory);
        using var admin = await SignedInAsync(factory);

        var sunday = await References(admin, "/api/admin/appointments?from=2030-01-06&to=2030-01-06");
        var monday = await References(admin, "/api/admin/appointments?from=2030-01-07&to=2030-01-07");
        var doctorB = await References(admin, $"/api/admin/appointments?doctorId={seeded.DoctorB}");
        var confirmed = await References(admin, "/api/admin/appointments?status=confirmed");
        var one = await References(admin, $"/api/admin/appointments?reference={seeded.B12}");
        var past = await References(admin, "/api/admin/appointments?from=2029-12-01&to=2029-12-31");

        Assert.Equal(4, sunday.Count);
        Assert.DoesNotContain(seeded.NextMonday, sunday);
        Assert.Equal([seeded.NextMonday], monday);
        Assert.Equal([seeded.B10, seeded.B12], doctorB);
        Assert.Equal(5, confirmed.Count);
        Assert.Equal([seeded.B12], one);
        Assert.Empty(past);
    }

    [Fact]
    public async Task Keyset_pagination_returns_every_appointment_exactly_once_in_a_stable_order()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = CountingFactory();
        await SeedAsync(factory);
        await ProvisionAsync(factory);
        using var admin = await SignedInAsync(factory);
        var all = await References(admin, "/api/admin/appointments");
        counter.Reset();

        var collected = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var response = await admin.GetAsync("/api/admin/appointments?limit=2" + (cursor is null ? string.Empty : "&cursor=" + cursor));
            Assert.Equal(HttpStatusCode.OK, response.Status);
            var items = response.Body.RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.InRange(items.Count, 1, 2);
            collected.AddRange(items.Select(i => i.GetProperty("reference").GetString()!));
            cursor = response.Body.RootElement.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null);

        Assert.Equal(3, pages);
        Assert.Equal(all, collected);
        Assert.Equal(3, counter.ClinicCalls); // one per page, never per row
        Assert.Equal(3, counter.PatientCalls);
    }

    [Theory]
    [InlineData("from=2030-01-10&to=2030-01-09", "to")]
    [InlineData("from=2030-01-01&to=2030-02-01", "to")] // 32 days
    [InlineData("from=05-01-2030", "from")]
    [InlineData("to=tomorrow", "to")]
    [InlineData("doctorId=not-a-guid", "doctorId")]
    [InlineData("doctorId=00000000-0000-0000-0000-000000000000", "doctorId")]
    [InlineData("status=no_show", "status")] // NoShow is reserved (DEC-019)
    [InlineData("reference=DROP", "reference")]
    [InlineData("limit=0", "limit")]
    [InlineData("limit=101", "limit")]
    [InlineData("cursor=bm90LWEtY3Vyc29y", "cursor")]
    [InlineData("cursor=%25%25%25", "cursor")]
    [InlineData("from=9999-12-31&to=9999-12-31", "from")] // upper boundary: no DateOnly/DateTime overflow (was 500)
    [InlineData("from=9999-12-31", "from")]               // implicit to = from + 6 must not be computed
    [InlineData("to=9999-12-31", "to")]
    [InlineData("from=0001-01-01&to=0001-01-01", "from")] // lower boundary: no underflow with a positive UTC offset
    [InlineData("from=0001-01-01", "from")]
    [InlineData("from=9999-12-30&to=9999-12-31", "to")]
    [InlineData("from=10000-01-01", "from")]
    [InlineData("from=2030-02-30", "from")]
    public async Task Invalid_or_unbounded_queries_are_400_with_a_stable_code(string query, string field)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var admin = await SignedInAsync(factory);

        var response = await admin.GetAsync("/api/admin/appointments?" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        Assert.Equal("admin.invalid_appointment_query", response.Code);
        Assert.True(response.Body.RootElement.GetProperty("errors").TryGetProperty(field, out _), $"expected an error for '{field}'");
    }

    [Theory]
    [InlineData("from=2030-01-01&to=2030-01-31", "2030-01-01", "2030-01-31")] // the maximum 31-day range
    [InlineData("from=2030-03-15&to=2030-04-14", "2030-03-15", "2030-04-14")] // 31 days across a month end
    [InlineData("from=2030-12-20&to=2031-01-19", "2030-12-20", "2031-01-19")] // 31 days across a year end
    [InlineData("from=2030-01-06", "2030-01-06", "2030-01-12")]               // implicit to = from + 6
    [InlineData("from=9999-12-30&to=9999-12-30", "9999-12-30", "9999-12-30")] // last supported day
    [InlineData("from=9999-12-28", "9999-12-28", "9999-12-30")]               // default range clipped, no overflow
    [InlineData("from=0001-01-02&to=0001-01-02", "0001-01-02", "0001-01-02")] // first supported day
    public async Task Valid_ranges_including_the_supported_boundaries_are_200(string query, string from, string to)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var admin = await SignedInAsync(factory);

        var response = await admin.GetAsync("/api/admin/appointments?limit=100&" + query);

        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal(from, response.Body.RootElement.GetProperty("from").GetString());
        Assert.Equal(to, response.Body.RootElement.GetProperty("to").GetString());
    }

    [Theory]
    [InlineData("Pacific/Kiritimati")] // UTC+14
    [InlineData("Etc/GMT+12")]         // UTC-12
    public async Task Boundary_dates_never_fail_in_extreme_time_zones(string zone)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory(settings: DevSettings(("Booking:Availability:TimeZoneId", zone)));
        await ProvisionAsync(factory);
        using var admin = await SignedInAsync(factory);

        foreach (var query in new[] { "from=0001-01-02&to=0001-01-02", "from=9999-12-30&to=9999-12-30", "from=9999-12-31", "from=0001-01-01" })
        {
            var response = await admin.GetAsync("/api/admin/appointments?" + query);
            Assert.True(response.Status is HttpStatusCode.OK or HttpStatusCode.BadRequest, $"{query} in {zone}: {(int)response.Status}");
            if (response.Status == HttpStatusCode.BadRequest)
            {
                Assert.Equal("admin.invalid_appointment_query", response.Code);
            }
        }
    }

    [Fact]
    public async Task Detail_returns_one_appointment_and_unknown_references_are_404()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        var seeded = await SeedAsync(factory);
        await ProvisionAsync(factory);
        using var admin = await SignedInAsync(factory);

        var detail = await admin.GetAsync($"/api/admin/appointments/{seeded.B10}");
        var unknown = await admin.GetAsync("/api/admin/appointments/DC-00000-00000");
        var malformed = await admin.GetAsync("/api/admin/appointments/whatever");

        Assert.Equal(HttpStatusCode.OK, detail.Status);
        Assert.Equal("Dr. Beta", detail.Body.RootElement.GetProperty("doctor").GetProperty("name").GetString());
        Assert.Equal("Patient Two", detail.Body.RootElement.GetProperty("patient").GetProperty("fullName").GetString());
        Assert.All([unknown, malformed], r =>
        {
            Assert.Equal(HttpStatusCode.NotFound, r.Status);
            Assert.Equal("admin.appointment_not_found", r.Code);
        });
    }

    [Fact]
    public async Task Without_a_configured_clinic_time_zone_the_listing_fails_closed_with_503()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory(settings: DevSettings(("Booking:Availability:TimeZoneId", "")));
        await ProvisionAsync(factory);
        using var admin = await SignedInAsync(factory);

        var response = await admin.GetAsync("/api/admin/appointments");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.Status);
        Assert.Equal("admin.clinic_timezone_not_configured", response.Code);
    }

    [Theory]
    [InlineData("Africa/Cairo")] // DST starts at local midnight (00:00 does not exist on that day)
    [InlineData("America/Santiago")] // midnight transitions too, southern hemisphere
    [InlineData("America/New_York")]
    [InlineData("Asia/Riyadh")] // no DST
    public void Local_day_boundaries_are_exact_for_every_day_including_dst_transitions(string zone)
    {
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(zone);
        for (var date = new DateOnly(2030, 1, 1); date.Year == 2030; date = date.AddDays(1))
        {
            var start = AdminAppointmentsEndpoint.StartOfLocalDayUtc(date, timeZone);
            Assert.Equal(DateTimeKind.Utc, start.Kind);
            Assert.Equal(date, DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(start, timeZone)));
            // One second earlier is the previous day. (Second precision: Windows time-zone data encodes "24:00"
            // transitions as 23:59:59.999; appointments start on whole minutes, so sub-second drift is irrelevant.)
            Assert.Equal(date.AddDays(-1), DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(start.AddSeconds(-1), timeZone)));
        }
    }

    [Fact]
    public void Cursors_round_trip_and_reject_tampering()
    {
        var start = new DateTime(2030, 1, 6, 8, 0, 0, DateTimeKind.Utc);
        var id = Guid.CreateVersion7();

        var cursor = AdminAppointmentsEndpoint.EncodeCursor(start, id);

        Assert.Equal((start, id), AdminAppointmentsEndpoint.DecodeCursor(cursor));
        Assert.Matches("^[A-Za-z0-9_-]+$", cursor);
        Assert.Null(AdminAppointmentsEndpoint.DecodeCursor(cursor[..^3]));
        Assert.Null(AdminAppointmentsEndpoint.DecodeCursor("!!!"));
    }

    private static async Task<List<string>> References(AdminBrowser admin, string path)
    {
        var response = await admin.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.Status);
        return [.. response.Body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("reference").GetString()!)];
    }

    private sealed record Seeded(Guid DoctorA, Guid DoctorB, Guid Service, string A10, string B10, string A11, string B12, string NextMonday);

    public sealed class CallCounter
    {
        public int ClinicCalls;
        public int PatientCalls;
        public int LastDoctorIds;
        public int LastPatientIds;

        public void Reset() => ClinicCalls = PatientCalls = LastDoctorIds = LastPatientIds = 0;
    }

    private sealed class CountingClinicDirectory(IClinicDirectory inner, CallCounter counter) : IClinicDirectory
    {
        public Task<ClinicLabels> GetLabelsAsync(IReadOnlyCollection<Guid> doctorIds, IReadOnlyCollection<Guid> serviceIds, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref counter.ClinicCalls);
            counter.LastDoctorIds = doctorIds.Count;
            return inner.GetLabelsAsync(doctorIds, serviceIds, cancellationToken);
        }
    }

    private sealed class CountingContactReader(IPatientContactReader inner, CallCounter counter) : IPatientContactReader
    {
        public Task<PatientContact?> GetContactAsync(Guid patientId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref counter.PatientCalls);
            return inner.GetContactAsync(patientId, cancellationToken);
        }

        public Task<IReadOnlyDictionary<Guid, PatientContact>> GetContactsAsync(IReadOnlyCollection<Guid> patientIds, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref counter.PatientCalls);
            counter.LastPatientIds = patientIds.Count;
            return inner.GetContactsAsync(patientIds, cancellationToken);
        }
    }
}

internal static class DecorateExtensions
{
    /// <summary>Replaces the registration of <typeparamref name="T"/> with a decorator around the original.</summary>
    public static IServiceCollection Decorate<T>(this IServiceCollection services, Func<T, IServiceProvider, T> decorate)
        where T : class
    {
        var original = services.Last(d => d.ServiceType == typeof(T));
        services.Remove(original);
        services.Add(ServiceDescriptor.Describe(typeof(T), sp =>
        {
            var inner = original.ImplementationFactory is not null
                ? (T)original.ImplementationFactory(sp)
                : (T)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!);
            return decorate(inner, sp);
        }, original.Lifetime));
        return services;
    }
}
