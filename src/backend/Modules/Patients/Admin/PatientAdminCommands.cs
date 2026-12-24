using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Identity;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DentalClinic.Modules.Patients.Admin;

internal enum PatientCommandFailure
{
    Forbidden,
    PatientNotFound,
    VersionMismatch,
    NameUnchanged,
    AlreadyQuarantined,
    RecordQuarantined,
    PhoneSharingNotEnabled,
    GrantDecisionRequired,
    ChannelNotFound,
    CaseNotFound,
    CaseAlreadyResolved,
    TemporarilyUnavailable,

    // EDHR-002C
    RecordMerged,
    DuplicateCandidates,
    IdempotencyKeyReused,
    Unchanged,
    ContactExists,
    ContactNotFound,
    LastContact,
    RelatedPatientNotFound,
    RelationshipConflict,
    RelationshipNotFound,
    AlreadyArchived,
    NotArchived,
    MergeNotAllowed,
    MergeNotFound,
    MergeNotReversible,

    // EDHR-002C-V (in-person patient confirmation)
    VerificationDisabled,
    IdentityValuesChanged,
    IdentityFieldsIncomplete,
    IdentityAlreadyVerified,
    IdentityNotVerified,
    IdentityFieldLocked,
    IdentityAttestRequired,
    IdentityMismatchOpen,
    IdempotencyConflict,
    RecordArchived,
    MergeIdentityConflict,
}

/// <summary>The signed-in staff member and the route template, for revalidation and the access audit.</summary>
internal sealed record StaffActor(Guid StaffAccountId, Guid SessionId, string? Route);

internal sealed record PhoneChangeCommand(Guid PatientId, int ExpectedVersion, string? OldPhone, string NewPhone, string Reason, string? KeepOldGrantReason)
{
    public override string ToString() => $"PhoneChangeCommand {{ PatientId = {PatientId} }}";
}

/// <summary>Test seam: runs after a command's writes and audit rows, before COMMIT.</summary>
internal interface IPatientCommandObserver
{
    Task BeforeCommitAsync(CancellationToken cancellationToken);
}

internal sealed class NoOpPatientCommandObserver : IPatientCommandObserver
{
    public Task BeforeCommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The administrative patient commands of EDHR-002B. Each attempt is ONE transaction:
/// staff account/session revalidated (share-locked) → phone lock(s) in ordinal order → record row <c>FOR UPDATE</c> →
/// expected version → writes → access audit → commit. Nothing here verifies an identity, merges, deletes or touches a
/// booking. Reasons and names stay in Patients' protected tables, never in logs or the audit.
/// </summary>
internal sealed partial class PatientAdminCommands(
    IServiceScopeFactory scopes, IPatientCommandObserver observer, TimeProvider clock, ILogger<PatientAdminCommands> logger)
{
    private const int MaxAttempts = 3;

    /// <param name="Has">The permissions revalidated in THIS transaction (for object-level checks such as a confirmed record).</param>
    private sealed record Context(
        IServiceProvider Services, PatientsDbContext Db, IDbContextTransaction Transaction, StaffActor Actor, string Permission, Func<string, bool> Has)
    {
        /// <summary>EDHR-002C-V: the request's idempotency key and fingerprint, stored with the evidence (null for 002B routes).</summary>
        public string? IdempotencyKey { get; init; }

        public byte[]? Fingerprint { get; init; }

        public Task AuditAsync(string action, string resourceType, Guid resourceId, string detail, CancellationToken cancellationToken) =>
            Services.GetRequiredService<IAccessAudit>().RecordAsync(
                new AccessAuditEntry(Actor.StaffAccountId, Actor.SessionId, Permission, action, resourceType, resourceId,
                    AccessAuditOutcomes.Allowed, Actor.Route, detail),
                Transaction.GetDbTransaction(), cancellationToken);
    }

    public Task<PatientCommandFailure?> CorrectNameAsync(
        StaffActor actor, Guid patientId, int expectedVersion, string newName, string reason, CancellationToken cancellationToken) =>
        RunAsync(actor, StaffPermissions.PatientsIdentityVerify, async context =>
        {
            var db = context.Db;
            var (patient, failure) = await LockPatientAsync(db, patientId, expectedVersion, cancellationToken);
            if (patient is null)
            {
                return failure;
            }

            if (patient.IsMerged)
            {
                return PatientCommandFailure.RecordMerged;
            }

            if (string.Equals(patient.FullName, newName, StringComparison.Ordinal))
            {
                return PatientCommandFailure.NameUnchanged;
            }

            if (patient.IsVerified)
            {
                // A confirmed name changes only as a confirmed correction by a holder of patients.identity.attest (OD-VER-01).
                return await CorrectConfirmedNameAsync(context, patient, newName, reason, cancellationToken);
            }

            var now = clock.GetUtcNow().UtcDateTime;
            // Irreversible: from the first correction on, application rollback is closed (see the runbook).
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO patients.identity_markers (marker, recorded_at_utc, recorded_by_staff_id) VALUES ({IdentityMarkerNames.FirstNameCorrection}, {now}, {actor.StaffAccountId}) ON CONFLICT (marker) DO NOTHING",
                cancellationToken);
            // The evidence is written first: the database accepts the new name only together with it.
            db.NameRevisions.Add(new NameRevision(patient.Id, patient.Version + 1, patient.FullName, newName, reason, actor.StaffAccountId, now));
            await db.SaveChangesAsync(cancellationToken);
            patient.CorrectName(newName);
            patient.Touch(now);
            await db.SaveChangesAsync(cancellationToken);
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id, "name_correction", cancellationToken);
            return null;
        }, cancellationToken);

    public Task<PatientCommandFailure?> QuarantineAsync(
        StaffActor actor, Guid patientId, int expectedVersion, string reason, CancellationToken cancellationToken) =>
        RunAsync(actor, StaffPermissions.PatientsIdentityVerify, async context =>
        {
            var db = context.Db;
            var (patient, failure) = await LockPatientAsync(db, patientId, expectedVersion, cancellationToken);
            if (patient is null)
            {
                return failure;
            }

            if (patient.IdentityStatus == IdentityStatuses.Quarantined)
            {
                return PatientCommandFailure.AlreadyQuarantined;
            }

            if (patient.IsVerified)
            {
                // Quarantine removes confirmation trust: a revocation by a holder of patients.identity.attest (OD-VER-01).
                return await QuarantineConfirmedAsync(context, patient, reason, cancellationToken);
            }

            var now = clock.GetUtcNow().UtcDateTime;
            patient.Quarantine();
            patient.Touch(now);
            await ReviewQueue.OpenAsync(db,
                new ReviewCase(patient.Id, ReviewKinds.Quarantine, ReviewSignals.StaffQuarantine,
                    ReviewQueue.RecordKey(ReviewKinds.Quarantine, patient.Id), now, note: reason),
                cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id, "quarantine", cancellationToken);
            return null;
        }, cancellationToken);

    public Task<PatientCommandFailure?> ChangePhoneAsync(StaffActor actor, PhoneChangeCommand command, CancellationToken cancellationToken) =>
        RunAsync(actor, StaffPermissions.PatientsChannelManage, async context =>
        {
            var db = context.Db;
            foreach (var phone in new[] { command.OldPhone, command.NewPhone }.OfType<string>().Distinct().Order(StringComparer.Ordinal))
            {
                await PatientChannelLock.AcquireAsync(db, phone, cancellationToken);
            }

            var (patient, failure) = await LockPatientAsync(db, command.PatientId, command.ExpectedVersion, cancellationToken);
            if (patient is null)
            {
                return failure;
            }

            if (patient.IsMerged)
            {
                return PatientCommandFailure.RecordMerged; // no new contact or grant under a merged record
            }

            if (patient.IdentityStatus == IdentityStatuses.Quarantined)
            {
                return PatientCommandFailure.RecordQuarantined;
            }

            var now = clock.GetUtcNow().UtcDateTime;
            var contacts = await db.ContactPoints.Where(c => c.PatientId == patient.Id && c.EndedAtUtc == null).ToListAsync(cancellationToken);
            var grants = await db.ChannelGrants.Where(g => g.PatientId == patient.Id && g.RevokedAtUtc == null).ToListAsync(cancellationToken);
            var old = command.OldPhone;
            if (old is not null && !contacts.Any(c => c.Value == old) && !grants.Any(g => g.PhoneE164 == old))
            {
                return PatientCommandFailure.ChannelNotFound;
            }

            // No silent authority retention: a change that names no granted old number would leave every other grant in
            // place, so staff must say so explicitly (with a reason), or name the number to revoke.
            if (command.KeepOldGrantReason is null
                && grants.Any(g => g.PhoneE164 != command.NewPhone)
                && !grants.Any(g => g.PhoneE164 == old))
            {
                return PatientCommandFailure.GrantDecisionRequired;
            }

            // Before activation a phone belongs to one record: a new grant is refused while another record holds the
            // number by grant or contact. A record that already has the grant gains nothing here.
            if (!grants.Any(g => g.PhoneE164 == command.NewPhone)
                && !await IsActivatedAsync(db, cancellationToken)
                && (await db.ChannelGrants.AnyAsync(
                        g => g.PhoneE164 == command.NewPhone && g.RevokedAtUtc == null && g.PatientId != patient.Id, cancellationToken)
                    || await db.ContactPoints.AnyAsync(
                        c => c.Value == command.NewPhone && c.EndedAtUtc == null && c.PatientId != patient.Id, cancellationToken)))
            {
                return PatientCommandFailure.PhoneSharingNotEnabled;
            }

            // 1. End the old contact (always) and revoke its grant (unless explicitly kept, with a reason).
            foreach (var contact in contacts.Where(c => c.Value == old))
            {
                contact.End(actor.StaffAccountId, now);
            }

            if (command.KeepOldGrantReason is null)
            {
                foreach (var grant in grants.Where(g => g.PhoneE164 == old))
                {
                    grant.Revoke(actor.StaffAccountId, command.Reason, now);
                }
            }

            foreach (var contact in contacts.Where(c => c.IsPrimary && c.Value != command.NewPhone))
            {
                contact.SetPrimary(false);
            }

            await db.SaveChangesAsync(cancellationToken); // before another contact becomes primary

            // 2. New primary contact and grant.
            var current = contacts.FirstOrDefault(c => c.Value == command.NewPhone && c.EndedAtUtc == null);
            if (current is null)
            {
                db.ContactPoints.Add(new ContactPoint(patient.Id, command.NewPhone, isPrimary: true, now, actor.StaffAccountId));
            }
            else
            {
                current.SetPrimary(true);
            }

            if (!grants.Any(g => g.PhoneE164 == command.NewPhone))
            {
                db.ChannelGrants.Add(new ChannelGrant(patient.Id, command.NewPhone, GrantSources.Staff, now, actor.StaffAccountId, command.Reason));
            }

            // 3. The legacy anchor follows the number (only when the new one is free).
            if (patient.PhoneE164 is null || patient.PhoneE164 == old)
            {
                var taken = await db.Patients.AnyAsync(p => p.PhoneE164 == command.NewPhone && p.Id != patient.Id, cancellationToken);
                patient.MoveAnchor(taken ? null : command.NewPhone);
            }

            patient.Touch(now);
            // Evidence and audit say "kept" only when a grant for another number really survives this change.
            var keptReason = grants.Any(g => g.PhoneE164 != command.NewPhone) ? command.KeepOldGrantReason : null;
            db.ChannelChanges.Add(new ChannelChange(patient.Id, ChannelChangeActions.PhoneChange, old, command.NewPhone, command.Reason,
                keptReason, actor.StaffAccountId, now));
            await db.SaveChangesAsync(cancellationToken);
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.PatientChannel, patient.Id,
                keptReason is null ? "phone_change" : "phone_change_keep_old", cancellationToken);
            return null;
        }, cancellationToken);

    public Task<PatientCommandFailure?> RevokePhoneAsync(
        StaffActor actor, Guid patientId, int expectedVersion, string phone, string reason, CancellationToken cancellationToken) =>
        RunAsync(actor, StaffPermissions.PatientsChannelManage, async context =>
        {
            var db = context.Db;
            await PatientChannelLock.AcquireAsync(db, phone, cancellationToken);
            var (patient, failure) = await LockPatientAsync(db, patientId, expectedVersion, cancellationToken);
            if (patient is null)
            {
                return failure;
            }

            if (!await DetachAsync(context, patient, phone, reason, ChannelChangeActions.Revoke, cancellationToken))
            {
                return PatientCommandFailure.ChannelNotFound;
            }

            await context.AuditAsync(AccessAuditActions.Release, AccessAuditResources.PatientChannel, patient.Id, "channel_revoke", cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>A recycled number: every record lets go of it, so its new holder starts with a clean record.</summary>
    public Task<PatientCommandFailure?> ReassignPhoneAsync(StaffActor actor, string phone, string reason, CancellationToken cancellationToken) =>
        RunAsync(actor, StaffPermissions.PatientsChannelManage, async context =>
        {
            var db = context.Db;
            await PatientChannelLock.AcquireAsync(db, phone, cancellationToken);
            var ids = await db.ChannelGrants.Where(g => g.PhoneE164 == phone && g.RevokedAtUtc == null).Select(g => g.PatientId)
                .Union(db.ContactPoints.Where(c => c.Value == phone && c.EndedAtUtc == null).Select(c => c.PatientId))
                .Union(db.Patients.Where(p => p.PhoneE164 == phone).Select(p => p.Id))
                .ToListAsync(cancellationToken);
            if (ids.Count == 0)
            {
                return PatientCommandFailure.ChannelNotFound;
            }

            foreach (var id in ids.Order())
            {
                var patient = await db.Patients.FromSql($"SELECT * FROM patients.patients WHERE id = {id} FOR UPDATE").SingleAsync(cancellationToken);
                await DetachAsync(context, patient, phone, reason, ChannelChangeActions.PhoneReassigned, cancellationToken);
                await context.AuditAsync(AccessAuditActions.Release, AccessAuditResources.PatientChannel, patient.Id, "phone_reassigned", cancellationToken);
            }

            return null;
        }, cancellationToken);

    public Task<PatientCommandFailure?> ResolveCaseAsync(
        StaffActor actor, Guid caseId, int expectedVersion, string resolution, string reason, CancellationToken cancellationToken) =>
        RunAsync(actor, StaffPermissions.PatientsIdentityVerify, async context =>
        {
            var db = context.Db;
            var review = await db.ReviewCases.FromSql($"SELECT * FROM patients.review_cases WHERE id = {caseId} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken);
            if (review is null)
            {
                return PatientCommandFailure.CaseNotFound;
            }

            if (review.Status != ReviewStatuses.Open)
            {
                return PatientCommandFailure.CaseAlreadyResolved;
            }

            if (review.Version != expectedVersion)
            {
                return PatientCommandFailure.VersionMismatch;
            }

            review.Resolve(resolution, reason, actor.StaffAccountId, clock.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync(cancellationToken);
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.PatientReview, review.Id, "review_resolve", cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>Revokes the grant, ends the contact, clears the anchor and promotes another active contact.</summary>
    private async Task<bool> DetachAsync(
        Context context, Patient patient, string phone, string reason, string action, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var now = clock.GetUtcNow().UtcDateTime;
        var contacts = await db.ContactPoints.Where(c => c.PatientId == patient.Id && c.EndedAtUtc == null).ToListAsync(cancellationToken);
        var grants = await db.ChannelGrants.Where(g => g.PatientId == patient.Id && g.PhoneE164 == phone && g.RevokedAtUtc == null)
            .ToListAsync(cancellationToken);
        var ended = contacts.Where(c => c.Value == phone).ToList();
        if (grants.Count == 0 && ended.Count == 0 && patient.PhoneE164 != phone)
        {
            return false;
        }

        foreach (var grant in grants)
        {
            grant.Revoke(context.Actor.StaffAccountId, reason, now);
        }

        foreach (var contact in ended)
        {
            contact.End(context.Actor.StaffAccountId, now);
        }

        if (patient.PhoneE164 == phone)
        {
            patient.MoveAnchor(null);
        }

        patient.Touch(now);
        db.ChannelChanges.Add(new ChannelChange(patient.Id, action, phone, null, reason, null, context.Actor.StaffAccountId, now));
        await db.SaveChangesAsync(cancellationToken);

        var remaining = contacts.Where(c => c.EndedAtUtc == null).OrderByDescending(c => c.CreatedAtUtc).ThenByDescending(c => c.Id).ToList();
        if (remaining.Count > 0 && !remaining.Any(c => c.IsPrimary))
        {
            remaining[0].SetPrimary(true);
            await db.SaveChangesAsync(cancellationToken);
        }

        return true;
    }

    private static async Task<(Patient? Patient, PatientCommandFailure? Failure)> LockPatientAsync(
        PatientsDbContext db, Guid patientId, int expectedVersion, CancellationToken cancellationToken)
    {
        var patient = await db.Patients.FromSql($"SELECT * FROM patients.patients WHERE id = {patientId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (patient is null)
        {
            return (null, PatientCommandFailure.PatientNotFound);
        }

        return patient.Version == expectedVersion ? (patient, null) : (null, PatientCommandFailure.VersionMismatch);
    }

    private static Task<bool> IsActivatedAsync(PatientsDbContext db, CancellationToken cancellationToken) =>
        db.IdentityMarkers.AnyAsync(m => m.Marker == IdentityMarkerNames.PhoneSharingActivation, cancellationToken);

    private async Task<PatientCommandFailure?> RunAsync(
        StaffActor actor, string permission, Func<Context, Task<PatientCommandFailure?>> body, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var db = services.GetRequiredService<PatientsDbContext>();
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

                // Current access, revalidated in THIS transaction (account share-locked until commit).
                var access = await services.GetRequiredService<IStaffAccessGuard>()
                    .RevalidateAsync(actor.StaffAccountId, actor.SessionId, transaction.GetDbTransaction(), cancellationToken);
                if (access?.Has(permission) != true)
                {
                    return PatientCommandFailure.Forbidden;
                }

                var failure = await body(new Context(services, db, transaction, actor, permission, access.Has));
                if (failure is not null)
                {
                    return failure; // disposing the transaction rolls back
                }

                await observer.BeforeCommitAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
            catch (Exception ex) when (IsDeadlock(ex))
            {
                LogDeadlock(logger, attempt);
                if (attempt >= MaxAttempts)
                {
                    return PatientCommandFailure.TemporarilyUnavailable;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25 << attempt), cancellationToken);
            }
        }
    }

    private static bool IsDeadlock(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Patient command transaction deadlocked (attempt {Attempt}); retrying the whole transaction.")]
    private static partial void LogDeadlock(ILogger logger, int attempt);
}
