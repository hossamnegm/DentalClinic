using System.Net;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Api.Tests.Identity;

namespace DentalClinic.Api.Tests.PatientDirectory;

/// <summary>
/// EDHR-002C review evidence (Issue #47, PR #48) on real PostgreSQL with synthetic data: concurrent duplicate registration
/// without a phone, a merge racing an edit or a relationship (deadlock-prone lock orders), and the DEC-033 path by which
/// staff let a merged record's patient book online again without widening any grant.
/// </summary>
public sealed class DirectoryConcurrencyTests(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    private const string Patients = "/api/admin/patients";

    private static Task<AdminResponse> MergeAsync(AdminBrowser doctor, Guid source, Guid target, int sourceVersion, int targetVersion) =>
        WriteAsync(doctor, $"{Patients}/merges", new
        {
            sourceId = source,
            targetId = target,
            expectedSourceVersion = sourceVersion,
            expectedTargetVersion = targetVersion,
            reason = "Synthetic: same person registered twice",
            comparisonConfirmed = true,
        });

    private static bool Succeeded(AdminResponse response) => (int)response.Status is >= 200 and < 300;

    [Fact]
    public async Task Concurrent_registrations_of_one_name_and_birth_date_without_a_phone_see_each_other()
    {
        await using var world = await ArrangeAsync();
        using var one = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var two = await StaffAsync(world.Factory, "reception.two", ["receptionist"]);

        // No phone lock applies: only the name lock makes the second registration see the first one's commit.
        var results = await Task.WhenAll(
            DirectoryApiTests.RegisterAsync(one, "Twin Race Synthetic", email: "one@example.invalid", dob: "1991-02-03"),
            DirectoryApiTests.RegisterAsync(two, "Twin Race Synthetic", email: "two@example.invalid", dob: "1991-02-03"));

        Assert.Single(results, r => r.Status == HttpStatusCode.Created);
        var loser = Assert.Single(results, r => r.Code == "patients.duplicate_candidates");
        Assert.Equal(["similar_name_dob"], Strings(loser.Body.RootElement.GetProperty("candidates")[0], "rules"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients"));
    }

    [Fact]
    public async Task A_merge_racing_an_edit_of_its_source_lets_exactly_one_commit()
    {
        await using var world = await ArrangeAsync();
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);

        for (var round = 0; round < 3; round++)
        {
            var source = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, $"Edit Race Source {round} Synthetic", Phone((2 * round) + 1)));
            var target = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, $"Edit Race Target {round} Synthetic", Phone((2 * round) + 2)));

            var results = await Task.WhenAll(
                MergeAsync(doctor, source, target, 1, 1),
                reception.SendAsync(HttpMethod.Put, $"{Patients}/{source}/demographics", new { email = $"race{round}@example.invalid", expectedVersion = 1 }));

            Assert.Single(results, Succeeded);
            Assert.Single(results, r => r.Code is "patients.record_merged" or "patients.version_mismatch");
        }

        // A merged record never carries an edit: either the edit came first (and the stale merge was refused) or never.
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE record_status = 'merged' AND email IS NOT NULL"));
    }

    [Fact]
    public async Task A_merge_racing_relationships_between_its_two_records_never_fails_with_a_server_error()
    {
        await using var world = await ArrangeAsync();
        using var one = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var two = await StaffAsync(world.Factory, "reception.two", ["receptionist"]);
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);

        for (var round = 0; round < 3; round++)
        {
            var a = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(one, $"Link Race A {round} Synthetic", Phone((2 * round) + 1)));
            var b = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(one, $"Link Race B {round} Synthetic", Phone((2 * round) + 2)));

            // Opposite lock orders (a then b, b then a, and the merge's ascending order): deadlocks are retried, never surfaced.
            var results = await Task.WhenAll(
                MergeAsync(doctor, a, b, 1, 1),
                WriteAsync(one, $"{Patients}/{a}/relationships", new { kind = "sibling", relatedPatientId = b, expectedVersion = 1 }),
                WriteAsync(two, $"{Patients}/{b}/relationships", new { kind = "sibling", relatedPatientId = a, expectedVersion = 1 }));

            Assert.All(results, r => Assert.True(
                Succeeded(r) || r.Code is "patients.record_merged" or "patients.version_mismatch", $"{(int)r.Status} {r.Code}"));
        }

        // A cluster never points at a merged record.
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM patients.patients p JOIN patients.patients c ON c.id = p.canonical_patient_id WHERE c.record_status = 'merged'"));
    }

    [Fact]
    public async Task After_a_merge_the_patient_books_online_again_only_once_staff_move_the_phone_to_the_current_record()
    {
        await using var world = await ArrangeAsync();
        var sourceReference = await BookedReferenceAsync(world, Phone(1), "Recover Source Synthetic", Slot(0));
        var source = await PatientOfAsync(sourceReference);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);
        var target = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Recover Target Synthetic", Phone(2)));
        AssertCode(await MergeAsync(doctor, source, target, 1, 1), HttpStatusCode.Created);

        // No booking is filed under the merged record, and its grant is not widened to the current record.
        var (refused, _) = await BookAsync(world, await BookingTokenAsync(world, Phone(1), "Recover Source Synthetic"), Slot(1));
        Assert.NotEqual(HttpStatusCode.Created, refused);
        AssertCode(await ChangePhoneAsync(reception, target, null, Phone(1)), HttpStatusCode.Conflict, "patients.phone_sharing_not_enabled");

        // DEC-033: staff revoke the number on the merged record, then grant it on the current record (explicit 002B steps).
        Assert.True(Succeeded(await RevokeAsync(reception, source, Phone(1))));
        Assert.True(Succeeded(await ChangePhoneAsync(reception, target, null, Phone(1))));

        var (booked, body) = await BookAsync(world, await BookingTokenAsync(world, Phone(1), "Recover Target Synthetic"), Slot(2));
        Assert.Equal(HttpStatusCode.Created, booked);
        Assert.Equal(target, await PatientOfAsync(body.RootElement.GetProperty("reference").GetString()!));
        Assert.Equal(source, await PatientOfAsync(sourceReference)); // the earlier booking still belongs to the merged record
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{source}' AND record_status = 'merged'"));
    }
}
