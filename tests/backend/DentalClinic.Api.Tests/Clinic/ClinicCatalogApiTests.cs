using DentalClinic.Api.Tests.Database;
using System.Net;
using System.Text.Json;

namespace DentalClinic.Api.Tests.Clinic;

/// <summary>Public read-only catalog: GET /api/doctors and GET /api/services against real PostgreSQL.</summary>
public sealed class ClinicCatalogApiTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    [Fact]
    public async Task Doctors_lists_only_active_doctors_ordered_by_name_then_id_with_safe_fields()
    {
        await ArrangeEmptyDatabaseAsync();
        var zed = await InsertDoctorAsync("Zed");
        var sameNameFirst = await InsertDoctorAsync("Amal");
        var sameNameSecond = await InsertDoctorAsync("Amal");
        await InsertDoctorAsync("Inactive", isActive: false);

        using var body = await GetJsonAsync("/api/doctors");

        var items = body.RootElement.GetProperty("items").EnumerateArray().ToList();
        var expectedAmal = new[] { sameNameFirst, sameNameSecond }.OrderBy(id => id.ToString(), StringComparer.Ordinal);
        Assert.Equal([.. expectedAmal, zed], items.Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(["Amal", "Amal", "Zed"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.All(items, i => Assert.Equal(["id", "name"], PropertyNames(i)));
        Assert.Equal(["items"], PropertyNames(body.RootElement));
    }

    [Fact]
    public async Task Services_lists_only_active_services_offered_by_an_active_doctor()
    {
        await ArrangeEmptyDatabaseAsync();
        var activeDoctor = await InsertDoctorAsync("Active");
        var secondActiveDoctor = await InsertDoctorAsync("Second");
        var inactiveDoctor = await InsertDoctorAsync("Inactive", isActive: false);

        var bookable = await InsertServiceAsync("Checkup", duration: 30, buffer: 10, price: 250m);
        var inactiveService = await InsertServiceAsync("Retired", isActive: false);
        var onlyInactiveDoctor = await InsertServiceAsync("Orphaned by deactivation");
        await InsertServiceAsync("Nobody offers this");

        await LinkAsync(activeDoctor, bookable);
        await LinkAsync(secondActiveDoctor, bookable);
        await LinkAsync(inactiveDoctor, bookable);
        await LinkAsync(activeDoctor, inactiveService);
        await LinkAsync(inactiveDoctor, onlyInactiveDoctor);

        using var body = await GetJsonAsync("/api/services");

        var service = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(bookable, service.GetProperty("id").GetGuid());
        Assert.Equal("Checkup", service.GetProperty("name").GetString());
        Assert.Equal(30, service.GetProperty("durationMinutes").GetInt32());
        Assert.Equal(
            new[] { activeDoctor, secondActiveDoctor }.OrderBy(id => id.ToString(), StringComparer.Ordinal),
            service.GetProperty("doctorIds").EnumerateArray().Select(d => d.GetGuid()));

        // Buffer, price and activation flags are internal configuration, never public.
        Assert.Equal(["doctorIds", "durationMinutes", "id", "name"], PropertyNames(service));
    }

    [Fact]
    public async Task Services_are_ordered_by_name_then_id_and_output_is_deterministic()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();
        var whitening = await InsertServiceAsync("Whitening");
        var cleaningA = await InsertServiceAsync("Cleaning");
        var cleaningB = await InsertServiceAsync("Cleaning");
        foreach (var service in new[] { whitening, cleaningA, cleaningB })
        {
            await LinkAsync(doctor, service);
        }

        using var first = await GetJsonAsync("/api/services");
        using var second = await GetJsonAsync("/api/services");

        var expected = new[] { cleaningA, cleaningB }.OrderBy(id => id.ToString(), StringComparer.Ordinal).Append(whitening);
        Assert.Equal(expected, first.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(first.RootElement.GetRawText(), second.RootElement.GetRawText());
    }

    [Fact]
    public async Task Empty_catalog_returns_empty_lists()
    {
        await ArrangeEmptyDatabaseAsync();

        using var doctors = await GetJsonAsync("/api/doctors");
        using var services = await GetJsonAsync("/api/services");

        Assert.Equal("""{"items":[]}""", doctors.RootElement.GetRawText());
        Assert.Equal("""{"items":[]}""", services.RootElement.GetRawText());
    }

    private async Task<JsonDocument> GetJsonAsync(string path)
    {
        await using var factory = new ApiFactory("Production", Database.ConnectionString);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
    }

    private static List<string> PropertyNames(JsonElement element) =>
        element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
}
