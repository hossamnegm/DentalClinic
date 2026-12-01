using System.Net;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Features.PatientSelfService;
using DentalClinic.Modules.Booking.Outbox;
using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Notifications.Transports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>AC-IDN-07/08, R6–R9, R18, R19 (Issue #41): grants, revocation, replays, races and notification contacts.</summary>
public sealed class IdentityOwnershipTests(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    private const string NotFound = "booking.manage_booking_not_found";

    [Fact]
    public async Task A_revoked_and_recycled_phone_loses_old_bookings_and_its_new_holder_gets_a_clean_record()
    {
        await using var world = await ArrangeAsync();
        var oldToken = await BookingTokenAsync(world, Phone(1), "Old Holder");
        var (created, first) = await BookAsync(world, await BookingTokenAsync(world, Phone(1), "Old Holder"), Slot(0));
        Assert.Equal(HttpStatusCode.Created, created);
        var reference = first.RootElement.GetProperty("reference").GetString()!;
        var patient = await PatientOfAsync(reference);
        var oldManagement = await ManagementTokenAsync(world, Phone(1), reference);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        AssertCode(await WriteAsync(staff, "/api/admin/patients/phone-reassignment",
            new { phone = Phone(1), reason = "Synthetic recycled number", confirmedInPerson = true }), HttpStatusCode.NoContent);

        // Outstanding proofs lose all authority: no lookup, no cancellation, no new booking.
        AssertProblem(await LookupAsync(world, reference, oldManagement), HttpStatusCode.NotFound, NotFound);
        AssertProblem(await CancelAsync(world, reference, oldManagement), HttpStatusCode.NotFound, NotFound);
        AssertProblem(await BookAsync(world, oldToken, Slot(1)), HttpStatusCode.Unauthorized, "booking.verification_required");

        var recycled = await BookedReferenceAsync(world, Phone(1), "Old Holder", Slot(2)); // same typed name, still a new record
        Assert.NotEqual(patient, await PatientOfAsync(recycled));
        AssertProblem(await LookupAsync(world, reference, await ManagementTokenAsync(world, Phone(1), reference)), HttpStatusCode.NotFound, NotFound);
    }

    [Fact]
    public async Task A_grant_added_after_a_proof_gives_that_proof_nothing_and_a_new_phone_manages_old_bookings()
    {
        await using var world = await ArrangeAsync();
        var reference = await BookedReferenceAsync(world, Phone(1), "Moving Synthetic", Slot(0));
        var patient = await PatientOfAsync(reference);
        var early = await ManagementTokenAsync(world, Phone(2), reference); // the phone has no grant yet
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        world.Clock.Advance(TimeSpan.FromSeconds(1));

        AssertCode(await ChangePhoneAsync(staff, patient, Phone(1), Phone(2)), HttpStatusCode.NoContent);

        AssertProblem(await LookupAsync(world, reference, early), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(HttpStatusCode.OK, (await LookupAsync(world, reference, await ManagementTokenAsync(world, Phone(2), reference))).Status);
        AssertProblem(await LookupAsync(world, reference, await ManagementTokenAsync(world, Phone(1), reference)), HttpStatusCode.NotFound, NotFound);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND phone_e164 = '{Phone(2)}' AND version = 2"));
    }

    [Fact]
    public async Task A_legacy_management_proof_issued_without_a_patient_never_gains_access()
    {
        await using var world = await ArrangeAsync();
        var reference = await BookedReferenceAsync(world, Phone(1), "Legacy Synthetic", Slot(0));
        var token = await ManagementTokenAsync(world, Phone(1), reference);

        // As an earlier build stored it when no patient owned the phone.
        await ExecuteAsync("UPDATE patients.management_proofs SET authority = 'legacy', patient_id = NULL");
        AssertProblem(await LookupAsync(world, reference, token), HttpStatusCode.NotFound, NotFound);

        // A legacy proof that recorded the booking's patient keeps working.
        await ExecuteAsync($"UPDATE patients.management_proofs SET patient_id = '{await PatientOfAsync(reference)}'");
        Assert.Equal(HttpStatusCode.OK, (await LookupAsync(world, reference, token)).Status);
    }

    [Fact]
    public async Task Cancellation_replay_follows_the_receipt_rules_without_revealing_keys()
    {
        await using var world = await ArrangeAsync();
        var reference = await BookedReferenceAsync(world, Phone(1), "Replay Synthetic", Slot(0));
        var patient = await PatientOfAsync(reference);
        var committing = await ManagementTokenAsync(world, Phone(1), reference);
        var other = await ManagementTokenAsync(world, Phone(1), reference);
        var key = NewKey();
        var committed = await CancelAsync(world, reference, committing, key);
        Assert.Equal(HttpStatusCode.OK, committed.Status);

        // Another proof with a live grant: same fingerprint replays, a changed one conflicts.
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(world, reference, other, key)).Status);
        AssertProblem(await CancelAsync(world, reference, other, key, version: 2), HttpStatusCode.Conflict, "booking.idempotency_key_conflict");

        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        AssertCode(await RevokeAsync(staff, patient, Phone(1)), HttpStatusCode.NoContent);
        world.Clock.Advance(TimeSpan.FromMinutes(20)); // every proof has expired

        // The committing proof still replays its exact receipt, even expired and revoked.
        var replay = await CancelAsync(world, reference, committing, key);
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal(committed.Body.RootElement.GetRawText(), replay.Body.RootElement.GetRawText());
        AssertProblem(await CancelAsync(world, reference, committing, key, version: 2), HttpStatusCode.Conflict, "booking.idempotency_key_conflict");

        // Another proof without authority learns nothing: same answer for a real key, a changed fingerprint and a new key.
        foreach (var (usedKey, version) in new[] { (key, 1), (key, 2), (NewKey(), 1) })
        {
            AssertProblem(await CancelAsync(world, reference, other, usedKey, version), HttpStatusCode.Unauthorized, "booking.manage_verification_required");
        }

        var fresh = await ManagementTokenAsync(world, Phone(1), reference);
        foreach (var (usedKey, version) in new[] { (key, 1), (key, 2), (NewKey(), 1) })
        {
            AssertProblem(await CancelAsync(world, reference, fresh, usedKey, version), HttpStatusCode.NotFound, NotFound);
        }
    }

    [Fact]
    public async Task A_revocation_committed_during_a_booking_attempt_wins()
    {
        World? world = null;
        Guid patient = default;
        Admin.AdminBrowser? staff = null;
        var revoke = false;
        await using var arranged = world = await ArrangeAsync(services => services.Replace(ServiceDescriptor.Singleton<IBookingAttemptObserver>(
            new BookingHook(async () =>
            {
                if (revoke)
                {
                    // The grant is not yet locked: the revocation commits, and the attempt must see it.
                    AssertCode(await RevokeAsync(staff!, patient, Phone(1)), HttpStatusCode.NoContent);
                }
            }))));
        var first = await BookedReferenceAsync(world, Phone(1), "Race Synthetic", Slot(0));
        patient = await PatientOfAsync(first);
        using var signedIn = staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var token = await BookingTokenAsync(world, Phone(1), "Race Synthetic");
        revoke = true;

        AssertProblem(await BookAsync(world, token, Slot(1)), HttpStatusCode.Unauthorized, "booking.verification_required");
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointments"));
    }

    [Fact]
    public async Task A_revocation_waits_for_a_cancellation_that_holds_the_grant()
    {
        World? world = null;
        Guid patient = default;
        Admin.AdminBrowser? staff = null;
        Task<Admin.AdminResponse>? revocation = null;
        await using var arranged = world = await ArrangeAsync(services => services.Replace(ServiceDescriptor.Singleton<IPatientCancellationObserver>(
            new CancellationHook(async () =>
            {
                revocation = RevokeAsync(staff!, patient, Phone(1));
                await WaitForLockWaitAsync();
            }))));
        var reference = await BookedReferenceAsync(world, Phone(1), "Holding Synthetic", Slot(0));
        patient = await PatientOfAsync(reference);
        using var signedIn = staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        var cancelled = await CancelAsync(world, reference, await ManagementTokenAsync(world, Phone(1), reference));

        Assert.Equal(HttpStatusCode.OK, cancelled.Status);
        AssertCode(await revocation!, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Notifications_use_the_current_contact_and_defer_without_consuming_attempts_when_there_is_none()
    {
        await using var world = await ArrangeAsync();
        var reference = await BookedReferenceAsync(world, Phone(1), "Notify Synthetic", Slot(0));
        var patient = await PatientOfAsync(reference);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        AssertCode(await RevokeAsync(staff, patient, Phone(1)), HttpStatusCode.NoContent);

        async Task<int> DispatchAsync()
        {
            await using var scope = world.Factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchBatchAsync("test-worker", Ct);
        }

        world.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await DispatchAsync());
        Assert.Equal(0, await DispatchAsync()); // deferred: no spinning
        Assert.Equal(1, await ScalarAsync(
            "SELECT count(*) FROM booking.outbox_messages WHERE status = 'pending' AND attempts = 0 AND last_error = 'no_recipient'"));

        AssertCode(await ChangePhoneAsync(staff, patient, null, Phone(2)), HttpStatusCode.NoContent);
        world.Clock.Advance(TimeSpan.FromSeconds(901));
        Assert.Equal(1, await DispatchAsync());
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE status = 'sent'"));
        var delivered = Assert.Single(Inbox(world.Factory).Confirmations);
        Assert.EndsWith(Phone(2)[^4..], delivered.MaskedPhone, StringComparison.Ordinal);
    }

    private sealed class BookingHook(Func<Task> action) : IBookingAttemptObserver
    {
        public Task OnLocksAcquiredAsync(int attempt, CancellationToken cancellationToken) => action();
    }

    private sealed class CancellationHook(Func<Task> action) : IPatientCancellationObserver
    {
        public Task BeforeCommitAsync(int attempt, CancellationToken cancellationToken) => action();
    }
}
