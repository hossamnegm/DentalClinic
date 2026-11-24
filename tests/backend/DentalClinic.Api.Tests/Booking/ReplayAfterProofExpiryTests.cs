using System.Net;
using DentalClinic.Api.Tests.Database;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// Architect review P2: the receipt retention (24 h) outlives the verification proof (15 min). An authentic but
/// expired proof may ONLY replay the identical, already committed request within the retention window; it never
/// authorizes anything new.
/// </summary>
public sealed class ReplayAfterProofExpiryTests(PostgresDatabaseFixture database) : BookingFlowTestBase(database)
{
    private const string Ten = "2030-01-06T08:00:00Z";
    private const string Eleven = "2030-01-06T09:00:00Z";

    [Fact]
    public async Task After_the_proof_expires_an_identical_retry_still_receives_the_committed_receipt()
    {
        var (factory, clock, client, doctor, service, token, key, first) = await BookOnceAsync(Phone(600));
        await using var _ = factory;

        clock.Advance(TimeSpan.FromMinutes(16)); // proof lifetime is 15 minutes
        var replay = await PostAsync(client, "/api/appointments", Booking(doctor, service, Ten, token), key);

        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal(first, replay.Body.RootElement.GetRawText());
        Assert.Equal(1, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task An_expired_proof_never_creates_a_new_appointment_even_with_a_new_key()
    {
        var (factory, clock, client, doctor, service, token, _, _) = await BookOnceAsync(Phone(601));
        await using var __ = factory;

        clock.Advance(TimeSpan.FromMinutes(16));

        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, Eleven, token), NewKey()),
            HttpStatusCode.Unauthorized, "booking.verification_required");
        Assert.Equal(1, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task After_the_proof_expires_a_changed_payload_under_the_same_key_is_a_conflict()
    {
        var (factory, clock, client, doctor, service, token, key, _) = await BookOnceAsync(Phone(602));
        await using var _ = factory;

        clock.Advance(TimeSpan.FromMinutes(16));

        var changed = await PostAsync(client, "/api/appointments", Booking(doctor, service, Eleven, token), key);
        AssertProblem(changed, HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        Assert.False(changed.Body.RootElement.TryGetProperty("reference", out var __));
        Assert.Equal(1, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task Another_patients_proof_cannot_replay_the_receipt()
    {
        var (factory, _, client, doctor, service, _, key, _) = await BookOnceAsync(Phone(603));
        await using var __ = factory;
        var otherToken = await VerifyPhoneAsync(factory, client, Phone(604));

        var stolen = await PostAsync(client, "/api/appointments", Booking(doctor, service, Ten, otherToken), key);

        AssertProblem(stolen, HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        Assert.False(stolen.Body.RootElement.TryGetProperty("reference", out _));
    }

    [Fact]
    public async Task Past_the_retention_window_there_is_no_replay_and_nothing_new_is_booked()
    {
        var (factory, clock, client, doctor, service, token, key, _) = await BookOnceAsync(Phone(605));
        await using var _ = factory;

        clock.Advance(TimeSpan.FromHours(25)); // retention is 24 h (default)

        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, Ten, token), key),
            HttpStatusCode.Unauthorized, "booking.verification_required");
        Assert.Equal(1, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task A_forged_or_unknown_token_cannot_replay()
    {
        var (factory, clock, client, doctor, service, token, key, _) = await BookOnceAsync(Phone(606));
        await using var _ = factory;
        clock.Advance(TimeSpan.FromMinutes(16));

        var forged = token[..^1] + (token[^1] == 'A' ? 'B' : 'A');

        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, Ten, forged), key),
            HttpStatusCode.Unauthorized, "booking.verification_required");
    }

    private async Task<(ApiFactory Factory, ManualTimeProvider Clock, HttpClient Client, Guid Doctor, Guid Service, string Token, string Key, string Receipt)>
        BookOnceAsync(string phone)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        var clock = new ManualTimeProvider(Now);
        var factory = DevFactory(clock);
        var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, phone);
        var key = NewKey();
        var first = await PostAsync(client, "/api/appointments", Booking(doctor, service, Ten, token), key);
        Assert.Equal(HttpStatusCode.Created, first.Status);
        return (factory, clock, client, doctor, service, token, key, first.Body.RootElement.GetRawText());
    }
}
