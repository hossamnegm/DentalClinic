using System.Net;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.IdentityAccess.Cli;
using DentalClinic.Modules.Patients.Operations;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// Issue #41: review queue endpoints, a kept old grant, the owner's <c>patients</c> commands, proofs and receipts carried
/// across the real identity migration, and the visit-subject / status-change serialization.
/// </summary>
public sealed class IdentityCompletionTests(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    private const string BeforeIdentity = "20261125142135_StaffPatientRegistration";
    private const string Cases = "/api/admin/patients/review-cases";
    private const string NotFound = "booking.manage_booking_not_found";

    [Fact]
    public async Task Review_cases_are_listed_and_resolved_once_without_changing_any_record()
    {
        await using var world = await ArrangeAsync();
        await BookingTokenAsync(world, Phone(1), "Listed Synthetic");
        await BookingTokenAsync(world, Phone(1), "Typed Synthetic");
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var owner = await StaffAsync(world.Factory, "owner.only", ["owner"]);

        var listed = await staff.GetAsync(Cases);
        AssertCode(listed, HttpStatusCode.OK);
        var item = listed.Body.RootElement.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("name_mismatch", item.GetProperty("kind").GetString());
        Assert.Equal("Typed Synthetic", item.GetProperty("declaredName").GetString());
        Assert.Equal("Listed Synthetic", item.GetProperty("patient").GetProperty("fullName").GetString());
        var id = item.GetProperty("id").GetGuid();
        var url = $"{Cases}/{id}/resolution";

        AssertCode(await owner.GetAsync(Cases), HttpStatusCode.Forbidden, "auth.forbidden");
        AssertCode(await WriteAsync(owner, url, new { resolution = "reviewed", reason = "x", expectedVersion = 1 }),
            HttpStatusCode.Forbidden, "auth.forbidden");
        AssertCode(await staff.GetAsync($"{Cases}?status=closed"), HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await staff.GetAsync($"{Cases}?cursor=not-a-cursor"), HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await WriteAsync(staff, url, new { resolution = "verified", reason = "x", expectedVersion = 1 }),
            HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await WriteAsync(staff, url, new { resolution = "reviewed", expectedVersion = 1 }),
            HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await WriteAsync(staff, url, new { resolution = "reviewed", reason = "x", expectedVersion = 7 }),
            HttpStatusCode.Conflict, "patients.version_mismatch");
        AssertCode(await WriteAsync(staff, $"{Cases}/{Guid.NewGuid()}/resolution", new { resolution = "reviewed", reason = "x", expectedVersion = 1 }),
            HttpStatusCode.NotFound, "patients.review_case_not_found");

        AssertCode(await WriteAsync(staff, url, new { resolution = "reviewed", reason = "Synthetic: seen at the desk", expectedVersion = 1 }),
            HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(staff, url, new { resolution = "reviewed", reason = "x", expectedVersion = 2 }),
            HttpStatusCode.Conflict, "patients.review_case_resolved");

        Assert.Empty((await staff.GetAsync(Cases)).Body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Single((await staff.GetAsync($"{Cases}?status=resolved")).Body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(1, await ScalarAsync(
            "SELECT count(*) FROM patients.patients WHERE full_name = 'Listed Synthetic' AND identity_status = 'unverified' AND version = 1"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.channel_grants WHERE revoked_at_utc IS NULL"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM identity_access.access_audit WHERE detail = 'review_resolve' AND resource_id = '{id}'"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit a WHERE row_to_json(a)::text LIKE '%Synthetic%'"));

        // The same mismatch after the decision opens a new case instead of reopening the closed one.
        await BookingTokenAsync(world, Phone(1), "Typed Synthetic");
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases WHERE status = 'open' AND occurrences = 1"));
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM patients.review_cases"));
    }

    [Fact]
    public async Task Review_case_pages_cover_every_case_once_even_when_open_times_are_equal()
    {
        await using var world = await ArrangeAsync();
        await BookingTokenAsync(world, Phone(1), "Paged Synthetic");
        // 120 cases opened at the same instant: the second key of the cursor (the id) must order the pages.
        await ExecuteAsync(
            "INSERT INTO patients.review_cases (id, patient_id, kind, signal, dedupe_key, status, occurrences, opened_at_utc, last_seen_at_utc, version) " +
            "SELECT gen_random_uuid(), p.id, 'legacy_ambiguous', 'booking_signals', 'paged:' || n, 'open', 1, " +
            "timestamptz '2030-01-01 00:00:00+00', timestamptz '2030-01-01 00:00:00+00', 1 " +
            "FROM patients.patients p CROSS JOIN generate_series(1, 120) AS n");
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        var seen = new List<Guid>();
        var sizes = new List<int>();
        string? cursor = null;
        do
        {
            var page = await staff.GetAsync(cursor is null ? Cases : $"{Cases}?cursor={Uri.EscapeDataString(cursor)}");
            AssertCode(page, HttpStatusCode.OK);
            var ids = page.Body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
            sizes.Add(ids.Count);
            seen.AddRange(ids);
            cursor = page.Body.RootElement.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null && sizes.Count < 10);

        Assert.Equal([50, 50, 20], sizes);
        Assert.Equal(120, seen.Distinct().Count());
    }

    [Fact]
    public async Task A_kept_old_grant_is_explicit_evidenced_and_closes_the_rollback_window()
    {
        await using var world = await ArrangeAsync();
        var reference = await BookedReferenceAsync(world, Phone(1), "Keeping Synthetic", Slot(0));
        var patient = await PatientOfAsync(reference);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var url = $"/api/admin/patients/{patient}/phone-change";

        AssertCode(await WriteAsync(staff, url,
            new { newPhone = Phone(2), keepOldGrant = true, keepOldGrantReason = "x", reason = "x", expectedVersion = 1, confirmedInPerson = true }),
            HttpStatusCode.BadRequest, "patients.invalid_request"); // nothing to keep
        AssertCode(await WriteAsync(staff, url,
            new { oldPhone = Phone(1), newPhone = Phone(2), keepOldGrant = true, reason = "x", expectedVersion = 1, confirmedInPerson = true }),
            HttpStatusCode.BadRequest, "patients.invalid_request"); // keeping needs its own reason
        AssertCode(await WriteAsync(staff, url,
            new { oldPhone = Phone(1), newPhone = Phone(2), keepOldGrantReason = "x", reason = "x", expectedVersion = 1, confirmedInPerson = true }),
            HttpStatusCode.BadRequest, "patients.invalid_request"); // a reason without the explicit option
        AssertCode(await WriteAsync(staff, url,
            new { oldPhone = Phone(1), newPhone = Phone(1), reason = "x", expectedVersion = 1, confirmedInPerson = true }),
            HttpStatusCode.BadRequest, "patients.invalid_request");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.channel_changes"));

        AssertCode(await ChangePhoneAsync(staff, patient, Phone(1), Phone(2), keep: true), HttpStatusCode.NoContent);

        Assert.Equal(HttpStatusCode.OK, (await LookupAsync(world, reference, await ManagementTokenAsync(world, Phone(1), reference))).Status);
        Assert.Equal(HttpStatusCode.OK, (await LookupAsync(world, reference, await ManagementTokenAsync(world, Phone(2), reference))).Status);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND phone_e164 = '{Phone(2)}'"));
        Assert.Equal(2, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE patient_id = '{patient}' AND revoked_at_utc IS NULL"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.contact_points WHERE patient_id = '{patient}' AND ended_at_utc IS NULL"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.channel_changes WHERE kept_old_grant_reason IS NOT NULL"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'phone_change_keep_old'"));

        world.Clock.Advance(TimeSpan.FromDays(1));
        await using var scope = world.Factory.Services.CreateAsyncScope();
        var conditions = await scope.ServiceProvider.GetRequiredService<ApplicationRollbackCheck>().CheckAsync(Ct);
        Assert.Equal(["one_grant_matching_anchor"], conditions.Where(c => c.Violations > 0).Select(c => c.Code));
    }

    [Fact]
    public async Task Concurrent_mismatches_from_two_phones_of_one_record_open_one_case_and_both_succeed()
    {
        await using var world = await ArrangeAsync();
        var reference = await BookedReferenceAsync(world, Phone(1), "Two Phones Synthetic", Slot(0));
        var patient = await PatientOfAsync(reference);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        AssertCode(await ChangePhoneAsync(staff, patient, Phone(1), Phone(2), keep: true), HttpStatusCode.NoContent);
        var codes = new[] { await SendCodeAsync(world, Phone(1)), await SendCodeAsync(world, Phone(2)) };

        // Hold back case inserts (reads stay possible) until both verifications are inside the review step.
        Task<(HttpStatusCode Status, System.Text.Json.JsonDocument Body)>[] verifications;
        await using (var blocker = await OpenConnectionAsync())
        {
            await using var transaction = await blocker.BeginTransactionAsync(Ct);
            await ExecuteAsync(blocker, "LOCK TABLE patients.review_cases IN SHARE MODE");
            verifications =
            [
                .. codes.Select(c => PostAsync(world.Client, "/api/otp/verify",
                    new { challengeId = c.Challenge, code = c.Code, fullName = "Relative Synthetic" })),
            ];
            await WaitForLockWaitAsync(waiters: 2);
            await transaction.CommitAsync(Ct);
        }

        var results = await Task.WhenAll(verifications);

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases WHERE kind = 'name_mismatch' AND occurrences = 2"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases"));
    }

    [Fact]
    public async Task Proofs_and_receipts_issued_before_the_migration_keep_exactly_their_old_authority()
    {
        await using var world = await ArrangeAsync();
        var bookingKey = NewKey();
        var bookingToken = await BookingTokenAsync(world, Phone(1), "Carried Synthetic");
        var (created, booked) = await BookAsync(world, bookingToken, Slot(0), bookingKey);
        Assert.Equal(HttpStatusCode.Created, created);
        var reference = booked.RootElement.GetProperty("reference").GetString()!;
        var second = await BookedReferenceAsync(world, Phone(1), "Carried Synthetic", Slot(1));
        var unusedBookingToken = await BookingTokenAsync(world, Phone(1), "Carried Synthetic");
        var committing = await ManagementTokenAsync(world, Phone(1), reference);
        var cancelKey = NewKey();
        var cancelled = await CancelAsync(world, reference, committing, cancelKey);
        Assert.Equal(HttpStatusCode.OK, cancelled.Status);
        var open = await ManagementTokenAsync(world, Phone(1), second);
        var stranger = await ManagementTokenAsync(world, Phone(2), second); // no record on that phone

        await RerunIdentityMigrationOverLegacyDataAsync(world);

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.channel_grants WHERE source = 'legacy_backfill'"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.management_proofs WHERE authority <> 'legacy'"));

        // Committed receipts replay byte for byte.
        var (replayed, replayBody) = await BookAsync(world, bookingToken, Slot(0), bookingKey);
        Assert.True(replayed is HttpStatusCode.Created or HttpStatusCode.OK, replayBody.RootElement.ToString());
        Assert.Equal(reference, replayBody.RootElement.GetProperty("reference").GetString());
        var cancelReplay = await CancelAsync(world, reference, committing, cancelKey);
        Assert.Equal(HttpStatusCode.OK, cancelReplay.Status);
        Assert.Equal(cancelled.Body.RootElement.GetRawText(), cancelReplay.Body.RootElement.GetRawText());

        // Unexpired proofs keep working through the backdated grant; the proof of an unknown phone gains nothing.
        AssertProblem(await LookupAsync(world, second, stranger), HttpStatusCode.NotFound, NotFound);
        AssertProblem(await CancelAsync(world, second, stranger), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(HttpStatusCode.OK, (await LookupAsync(world, second, open)).Status);
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(world, second, open)).Status);
        var (late, lateBody) = await BookAsync(world, unusedBookingToken, Slot(2));
        Assert.True(late == HttpStatusCode.Created, lateBody.RootElement.ToString());
    }

    [Fact]
    public async Task Owner_commands_print_counts_only_and_open_legacy_review_cases_once()
    {
        await using var world = await ArrangeAsync();
        await BookedReferenceAsync(world, Phone(1), "Command Synthetic", Slot(0));
        await BookedReferenceAsync(world, Phone(1), "Command Synthetic", Slot(1)); // two open bookings: a signal
        await RerunIdentityMigrationOverLegacyDataAsync(world);
        await AccountAsync(world.Factory, "reception.one", ["receptionist"]);
        await AccountAsync(world.Factory, "owner.only", ["owner"]);
        var outputs = new List<string>();

        async Task<(int Exit, string Output)> RunAsync(params string[] args)
        {
            using var writer = new StringWriter();
            var exit = await PatientsCli.RunAsync(["patients", .. args], world.Factory.Services,
                (user, permission, ct) => AdminCli.FindActiveStaffWithPermissionAsync(world.Factory.Services, user, permission, ct), writer, Ct);
            outputs.Add(writer.ToString());
            return (exit, writer.ToString());
        }

        var report = await RunAsync("identity-report");
        Assert.Equal(0, report.Exit);
        Assert.Contains("patients=1 ", report.Output, StringComparison.Ordinal);
        Assert.Contains("records_needing_review=1", report.Output, StringComparison.Ordinal);

        var preview = await RunAsync("open-review-cases");
        Assert.Equal(0, preview.Exit);
        Assert.Contains("1 review case(s) would be opened", preview.Output, StringComparison.Ordinal);
        Assert.Equal(1, (await RunAsync("open-review-cases", "--apply")).Exit);
        Assert.Equal(2, (await RunAsync("open-review-cases", "--apply", "--actor", "owner.only")).Exit);
        Assert.Equal(2, (await RunAsync("open-review-cases", "--apply", "--actor", "nobody.here")).Exit);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.review_cases"));

        var applied = await RunAsync("open-review-cases", "--apply", "--actor", "reception.one");
        Assert.Equal(0, applied.Exit);
        Assert.Contains("Opened 1 review case(s).", applied.Output, StringComparison.Ordinal);
        Assert.Contains("Opened 0 review case(s).", (await RunAsync("open-review-cases", "--apply", "--actor", "reception.one")).Output, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases WHERE kind = 'legacy_ambiguous' AND signal = 'booking_signals'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'legacy_signal'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE identity_status = 'unverified'"));

        Assert.Equal(0, (await RunAsync("phone-sharing")).Exit);
        Assert.Equal(2, (await RunAsync("phone-sharing", "--apply", "--plan", "0000000000000000", "--actor", "owner.only")).Exit);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.identity_markers"));

        var blocked = await RunAsync("rollback-check"); // proofs are still unexpired
        Assert.Equal(2, blocked.Exit);
        Assert.Contains("FAIL every_proof_expired", blocked.Output, StringComparison.Ordinal);
        world.Clock.Advance(TimeSpan.FromDays(1));
        var allowed = await RunAsync("rollback-check");
        Assert.True(allowed.Exit == 0, allowed.Output);

        Assert.Equal(1, (await RunAsync("rollback-check", "--apply")).Exit);
        Assert.Equal(1, (await RunAsync("unknown")).Exit);
        Assert.All(outputs, o =>
        {
            Assert.DoesNotContain("Synthetic", o, StringComparison.Ordinal);
            Assert.DoesNotContain("+1555", o, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task A_status_change_waits_for_a_subject_assignment_that_holds_the_appointment()
    {
        AdminBrowser? other = null;
        Task<AdminResponse>? status = null;
        var reference = string.Empty;
        await using var world = await ArrangeAsync(services => services.Replace(ServiceDescriptor.Singleton<ISubjectAssignmentObserver>(
            new SubjectHook(async () =>
            {
                status = StatusAsync(other!, reference, "in_progress", 2);
                await WaitForLockWaitAsync();
            }))));
        reference = await BookedReferenceAsync(world, Phone(1), "Serial Synthetic", Slot(0));
        var patient = await PatientOfAsync(reference);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var second = other = await StaffAsync(world.Factory, "reception.two", ["receptionist"]);
        AssertCode(await StatusAsync(staff, reference, "checked_in", 1), HttpStatusCode.OK);

        var assigned = await WriteAsync(staff, $"/api/admin/appointments/{reference}/subject", new { subjectPatientId = patient, expectedSequence = 0 });

        AssertCode(assigned, HttpStatusCode.NoContent);
        AssertCode(await status!, HttpStatusCode.OK);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointment_subjects"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointments WHERE status = 'in_progress' AND version = 3"));
    }

    [Fact]
    public async Task A_subject_assignment_waiting_for_a_status_change_sees_the_new_status_and_writes_nothing()
    {
        AdminBrowser? other = null;
        Task<AdminResponse>? assignment = null;
        var reference = string.Empty;
        Guid patient = default;
        var race = false;
        await using var world = await ArrangeAsync(services => services.Replace(ServiceDescriptor.Singleton<ILifecycleAttemptObserver>(
            new LifecycleHook(async () =>
            {
                if (race)
                {
                    assignment = WriteAsync(other!, $"/api/admin/appointments/{reference}/subject",
                        new { subjectPatientId = patient, expectedSequence = 0 });
                    await WaitForLockWaitAsync();
                }
            }))));
        reference = await BookedReferenceAsync(world, Phone(1), "Serial Synthetic", Slot(0));
        patient = await PatientOfAsync(reference);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var second = other = await StaffAsync(world.Factory, "reception.two", ["receptionist"]);
        AssertCode(await StatusAsync(staff, reference, "checked_in", 1), HttpStatusCode.OK);
        race = true;

        AssertCode(await StatusAsync(staff, reference, "in_progress", 2), HttpStatusCode.OK);

        AssertCode(await assignment!, HttpStatusCode.Conflict, "booking.subject_not_assignable");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.appointment_subjects"));
    }

    /// <summary>
    /// Reshapes rows written through the API into what the earlier build stored (one grant per record becomes the only
    /// trace the guarded <c>Down</c> accepts; management proofs name the patient that owned the phone, or none), then
    /// runs the REAL <c>Down</c> and <c>Up</c> of the identity migration over them.
    /// </summary>
    private async Task RerunIdentityMigrationOverLegacyDataAsync(World world)
    {
        await ExecuteAsync(
            "ALTER TABLE patients.channel_grants DISABLE TRIGGER USER; " +
            "UPDATE patients.channel_grants SET source = 'legacy_backfill'; " +
            "ALTER TABLE patients.channel_grants ENABLE TRIGGER USER; " +
            "UPDATE patients.management_proofs m SET authority = 'legacy', patient_id = " +
            "(SELECT p.id FROM patients.patients p JOIN patients.otp_challenges c ON c.phone_e164 = p.phone_e164 WHERE c.id = m.challenge_id)");

        await using var scope = world.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PatientsDbContext>();
        await db.GetService<IMigrator>().MigrateAsync(BeforeIdentity, cancellationToken: Ct);
        await db.Database.MigrateAsync(Ct);
    }

    private sealed class SubjectHook(Func<Task> action) : ISubjectAssignmentObserver
    {
        public Task AfterLockAsync(CancellationToken cancellationToken) => action();
    }

    private sealed class LifecycleHook(Func<Task> action) : ILifecycleAttemptObserver
    {
        public Task BeforeWriteAsync(LifecycleCommand command, int attempt, CancellationToken cancellationToken) => action();
    }
}
