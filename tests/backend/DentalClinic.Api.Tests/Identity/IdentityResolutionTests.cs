using System.Net;
using DentalClinic.Api.Tests.Database;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>AC-IDN-01…04/06 (Issue #41): public record resolution, concurrency, grants and database invariants.</summary>
public sealed class IdentityResolutionTests(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    [Fact]
    public async Task Fifty_concurrent_registrations_get_fifty_distinct_valid_immutable_record_numbers()
    {
        await using var world = await ArrangeAsync();
        var challenges = new List<(Guid Challenge, string Code)>();
        for (var i = 0; i < 50; i++)
        {
            challenges.Add(await SendCodeAsync(world, Phone(1000 + i)));
        }

        var results = await Task.WhenAll(challenges.Select((c, i) =>
            PostAsync(world.Client, "/api/otp/verify", new { challengeId = c.Challenge, code = c.Code, fullName = $"Synthetic {i}" })));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(50, await ScalarAsync("SELECT count(DISTINCT record_number) FROM patients.patients"));
        Assert.Equal(50, await ScalarAsync(
            "SELECT count(*) FROM patients.patients WHERE record_number = 'P-' || left(substr(record_number, 3), length(record_number) - 3) " +
            "|| patients.damm_check_digit(left(substr(record_number, 3), length(record_number) - 3))::text"));
        Assert.Equal(50, await ScalarAsync("SELECT count(*) FROM patients.channel_grants WHERE source = 'otp' AND revoked_at_utc IS NULL"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("UPDATE patients.patients SET record_number = 'P-0000013'"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("UPDATE patients.patients SET id = gen_random_uuid()"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("DELETE FROM patients.patients"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Twenty_concurrent_verifications_of_one_phone_and_name_create_at_most_one_record(bool activated)
    {
        await using var world = await ArrangeAsync();
        if (activated)
        {
            await BookingTokenAsync(world, Phone(1), "Parent Synthetic");
            await ActivateSharingAsync();
        }

        var challenges = new List<(Guid Challenge, string Code)>();
        for (var i = 0; i < (activated ? 19 : 20); i++)
        {
            challenges.Add(await SendCodeAsync(world, Phone(1)));
        }

        var results = await Task.WhenAll(challenges.Select(c =>
            PostAsync(world.Client, "/api/otp/verify", new { challengeId = c.Challenge, code = c.Code, fullName = "Child Synthetic" })));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(activated ? 2 : 1, await ScalarAsync("SELECT count(*) FROM patients.patients"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE full_name = 'Child Synthetic'"));
    }

    [Fact]
    public async Task Before_activation_the_sole_record_is_reused_without_rename_and_mismatches_are_flagged_once()
    {
        await using var world = await ArrangeAsync();
        await BookingTokenAsync(world, Phone(1), "أحمد علي");
        await BookingTokenAsync(world, Phone(1), "احمد  على"); // same after normalization: no case
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.review_cases"));

        await BookingTokenAsync(world, Phone(1), "Another Family Member");
        await BookingTokenAsync(world, Phone(1), "Another Family Member");

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE full_name = 'أحمد علي'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases WHERE kind = 'name_mismatch' AND occurrences = 2"));
        await AssertRejectedAsync("23505", "ux_channel_grants_single_before_activation", () => ExecuteAsync(
            "WITH p AS (INSERT INTO patients.patients (id, full_name, created_at_utc, updated_at_utc, registered_via) " +
            "VALUES (gen_random_uuid(), 'Second Synthetic', now(), now(), 'otp') RETURNING id) " +
            $"INSERT INTO patients.channel_grants (id, patient_id, phone_e164, source, granted_at_utc) SELECT gen_random_uuid(), id, '{Phone(1)}', 'otp', now() FROM p"));
    }

    [Fact]
    public async Task After_activation_family_members_get_separate_records_and_the_soft_threshold_never_refuses_or_leaks()
    {
        await using var world = await ArrangeAsync();
        await BookingTokenAsync(world, Phone(1), "Holder Synthetic");
        await ActivateSharingAsync();

        for (var i = 1; i <= 7; i++)
        {
            await BookingTokenAsync(world, Phone(1), $"Member {i}"); // identical response shape asserted by the helper
        }

        await BookingTokenAsync(world, Phone(1), "Member 3");
        await BookingTokenAsync(world, Phone(1), "Holder Synthetic");

        Assert.Equal(8, await ScalarAsync("SELECT count(*) FROM patients.patients"));
        Assert.Equal(7, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE identity_status = 'provisional' AND phone_e164 IS NULL"));
        // Above five open provisional records: ONE deduplicated alert, escalated.
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases WHERE kind = 'phone_threshold' AND status = 'open'"));
        Assert.True(await ScalarAsync("SELECT occurrences FROM patients.review_cases WHERE kind = 'phone_threshold'") >= 3);
    }

    [Fact]
    public async Task A_quarantined_record_is_reused_before_activation_and_bypassed_after_it()
    {
        await using var world = await ArrangeAsync();
        await BookingTokenAsync(world, Phone(1), "Mixed Synthetic");
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var patient = Guid.Parse((await RowsAsync("SELECT id::text FROM patients.patients")).Single());
        AssertCode(await WriteAsync(staff, $"/api/admin/patients/{patient}/quarantine", new { reason = "Synthetic mix", expectedVersion = 1 }),
            HttpStatusCode.NoContent);

        await BookingTokenAsync(world, Phone(1), "Mixed Synthetic");
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases WHERE kind = 'legacy_ambiguous'"));
        await AssertRejectedAsync("23514", "ck_channel_grants_not_quarantined", () => ExecuteAsync(
            $"INSERT INTO patients.channel_grants (id, patient_id, phone_e164, source, granted_at_utc) VALUES (gen_random_uuid(), '{patient}', '{Phone(2)}', 'otp', now())"));

        await ActivateSharingAsync();
        await BookingTokenAsync(world, Phone(1), "Mixed Synthetic");
        await BookingTokenAsync(world, Phone(1), "Mixed Synthetic");
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM patients.patients"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE identity_status = 'provisional'"));
    }

    [Fact]
    public async Task Grants_markers_and_verification_status_are_protected_by_the_database()
    {
        await using var world = await ArrangeAsync();
        await BookingTokenAsync(world, Phone(1), "Immutable Synthetic");

        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("UPDATE patients.channel_grants SET granted_at_utc = granted_at_utc - interval '1 day'"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("DELETE FROM patients.channel_grants"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("TRUNCATE patients.channel_grants"));
        await AssertRejectedAsync("23514", "ck_patients_identity_status", () => ExecuteAsync("UPDATE patients.patients SET identity_status = 'verified'"));
        await ActivateSharingAsync();
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("DELETE FROM patients.identity_markers"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("UPDATE patients.identity_markers SET recorded_at_utc = now()"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("TRUNCATE patients.identity_markers"));
    }
}
