using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// EDHR-002B arrangement on real PostgreSQL with synthetic data only. "Now" is Saturday 2030-01-05 12:00 Cairo; phones
/// are fictional. Phone sharing is activated only by inserting the one-way marker into the throwaway test database.
/// </summary>
public abstract class IdentityTestBase(PostgresDatabaseFixture database) : StaffTestBase(database)
{
    protected const string Eight = "2030-01-06T08:00:00Z";

    protected static string Slot(int index) =>
        new DateTime(2030, 1, 6, 8, 0, 0, DateTimeKind.Utc).AddMinutes(30 * index).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    protected sealed record World(ApiFactory Factory, HttpClient Client, ManualTimeProvider Clock, Guid Doctor, Guid Service) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
        }
    }

    protected async Task<World> ArrangeAsync(Action<IServiceCollection>? configure = null)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(start: "10:00", end: "18:00");
        var clock = new ManualTimeProvider(Now);
        var factory = DevFactory(clock: clock, configure: configure, settings: DevSettings(
            ("Patients:Otp:MaxSendsPerPhonePerHour", "20"), ("Patients:Otp:ResendCooldownSeconds", "10"), ("Patients:Otp:CodeLifetimeMinutes", "30")));
        return new World(factory, factory.CreateClient(), clock, doctor, service);
    }

    protected Task ActivateSharingAsync() => ExecuteAsync(
        "INSERT INTO patients.identity_markers (marker, recorded_at_utc, recorded_by_staff_id) VALUES ('phone_sharing_activation', now(), gen_random_uuid())");

    protected async Task<(Guid Challenge, string Code)> SendCodeAsync(World world, string phone)
    {
        world.Clock.Advance(TimeSpan.FromSeconds(11)); // past the per-phone resend cooldown
        var (status, sent) = await PostAsync(world.Client, "/api/otp/send", new { phone });
        Assert.Equal(HttpStatusCode.Accepted, status);
        return (sent.RootElement.GetProperty("challengeId").GetGuid(), Inbox(world.Factory).LatestCode(phone, ClockNow(world.Factory))!.Code);
    }

    protected async Task<string> BookingTokenAsync(World world, string phone, string name)
    {
        var (challenge, code) = await SendCodeAsync(world, phone);
        var (status, body) = await PostAsync(world.Client, "/api/otp/verify", new { challengeId = challenge, code, fullName = name });
        Assert.Equal(HttpStatusCode.OK, status);
        // The public answer holds a token and its expiry only: nothing about any record.
        Assert.Equal(["expiresAtUtc", "verificationToken"], body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        return body.RootElement.GetProperty("verificationToken").GetString()!;
    }

    protected async Task<string> ManagementTokenAsync(World world, string phone, string reference)
    {
        var (challenge, code) = await SendCodeAsync(world, phone);
        var (status, body) = await PostAsync(world.Client, "/api/otp/verify-management", new { challengeId = challenge, code, bookingReference = reference });
        Assert.Equal(HttpStatusCode.OK, status);
        return body.RootElement.GetProperty("managementToken").GetString()!;
    }

    protected Task<(HttpStatusCode Status, JsonDocument Body)> BookAsync(World world, string token, string start, string? key = null) =>
        PostAsync(world.Client, "/api/appointments", Booking(world.Doctor, world.Service, start, token), key ?? NewKey());

    protected async Task<string> BookedReferenceAsync(World world, string phone, string name, string start)
    {
        var (status, body) = await BookAsync(world, await BookingTokenAsync(world, phone, name), start);
        Assert.True(status == HttpStatusCode.Created, body.RootElement.ToString());
        return body.RootElement.GetProperty("reference").GetString()!;
    }

    protected static Task<(HttpStatusCode Status, JsonDocument Body)> LookupAsync(World world, string reference, string token) =>
        PostAsync(world.Client, "/api/manage-booking/lookup", new { reference, managementToken = token });

    protected static Task<(HttpStatusCode Status, JsonDocument Body)> CancelAsync(
        World world, string reference, string token, string? key = null, int version = 1) =>
        PostAsync(world.Client, "/api/manage-booking/cancel", new { reference, managementToken = token, expectedVersion = version }, key ?? NewKey());

    protected async Task<Guid> PatientOfAsync(string reference) =>
        Guid.Parse((await RowsAsync($"SELECT patient_id::text FROM booking.appointments WHERE reference = '{reference}'")).Single());

    protected async Task<int> VersionOfAsync(Guid patient) =>
        (int)await ScalarAsync($"SELECT version FROM patients.patients WHERE id = '{patient}'");

    protected async Task<AdminResponse> RevokeAsync(AdminBrowser staff, Guid patient, string phone) =>
        await WriteAsync(staff, $"/api/admin/patients/{patient}/phone-revocation",
            new { phone, reason = "Synthetic in-person request", expectedVersion = await VersionOfAsync(patient), confirmedInPerson = true });

    protected async Task<AdminResponse> ChangePhoneAsync(AdminBrowser staff, Guid patient, string? oldPhone, string newPhone, bool keep = false) =>
        await WriteAsync(staff, $"/api/admin/patients/{patient}/phone-change",
            new
            {
                oldPhone,
                newPhone,
                keepOldGrant = keep,
                keepOldGrantReason = keep ? "Synthetic guardian still manages" : null,
                reason = "Synthetic in-person change",
                expectedVersion = await VersionOfAsync(patient),
                confirmedInPerson = true,
            });
}
