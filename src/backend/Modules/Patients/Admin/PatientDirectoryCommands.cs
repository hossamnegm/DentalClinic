using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Identity;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Patients.Admin;

/// <summary>A possible duplicate (FR-PAT-08): minimal fields and the rules that matched. Never linked automatically.</summary>
internal sealed record DuplicateCandidate(
    Guid Id, string RecordNumber, string FullName, string RecordStatus, string IdentityStatus, DateOnly? DateOfBirth, string Rules);

internal sealed record RegistrationCommand(
    string IdempotencyKey, string FullName, string? Phone, string? Email, DateOnly? DateOfBirth, string? DobPrecision, string? Address,
    IReadOnlyCollection<Guid> AcknowledgedCandidateIds, string? Sex = null)
{
    public override string ToString() => "RegistrationCommand { }";
}

/// <param name="Sex">EDHR-002C-V: null keeps the recorded value; <paramref name="ClearSex"/> removes it (unconfirmed records only).</param>
internal sealed record DemographicsCommand(
    Guid PatientId, int ExpectedVersion, DateOnly? DateOfBirth, string? DobPrecision, string? Email, string? Address, string? Reason,
    string? Sex = null, bool ClearSex = false)
{
    public override string ToString() => $"DemographicsCommand {{ PatientId = {PatientId} }}";
}

internal sealed record RelationshipCommand(
    Guid PatientId, int ExpectedVersion, string Kind, Guid? RelatedPatientId, string? RelatedName, string? RelatedPhone, bool IsPrimary,
    Guid? ReplacesRelationshipId, string? Reason)
{
    public override string ToString() => $"RelationshipCommand {{ PatientId = {PatientId} }}";
}

internal sealed record MergeCommand(Guid SourceId, Guid TargetId, int ExpectedSourceVersion, int ExpectedTargetVersion, string Reason)
{
    public override string ToString() => $"MergeCommand {{ SourceId = {SourceId}, TargetId = {TargetId} }}";
}

/// <summary>What a directory command produced, besides success or a failure code.</summary>
internal sealed class DirectoryOutcome
{
    public Guid? PatientId { get; set; }

    public Guid? CanonicalPatientId { get; set; }

    public bool Replayed { get; set; }

    public IReadOnlyList<DuplicateCandidate> Candidates { get; set; } = [];

    public Guid? MergeId { get; set; }

    /// <summary>Reversal: Patients rows added to the target cluster after the merge, listed for staff review.</summary>
    public IReadOnlyList<string> LaterTargetChanges { get; set; } = [];

    public DateTime? MergedAtUtc { get; set; }
}

/// <summary>
/// EDHR-002C directory commands (nonclinical). Same transaction shape as the 002B commands: staff access revalidated
/// in the transaction → advisory locks (registration key, phone, name; or the global merge lock) → record rows
/// <c>FOR UPDATE</c> in ascending id order → expected versions → revision first, then the change → access audit → commit.
/// Nothing here verifies an identity, grants a phone, links records automatically, deletes, or touches a booking.
/// </summary>
internal sealed partial class PatientAdminCommands
{
    public const int MaxCandidates = 20;
    public const int PhoneSuffixDigits = 6;
    private const string MergeLock = "patients.merge";

    private static readonly JsonSerializerOptions SnapshotJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // ---------------- registration (FR-PAT-02, FR-PAT-08) ----------------

    public async Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)> RegisterAsync(
        StaffActor actor, RegistrationCommand command, CancellationToken cancellationToken)
    {
        var outcome = new DirectoryOutcome();
        var fingerprint = Fingerprint(command);
        var failure = await RunAsync(actor, StaffPermissions.PatientsWrite, async context =>
        {
            var db = context.Db;
            outcome = new DirectoryOutcome(); // a retried attempt starts clean
            await AdvisoryLockAsync(db, $"patients.registration:{actor.StaffAccountId:N}:{command.IdempotencyKey}", cancellationToken);
            var existing = await db.PatientRegistrationKeys.AsNoTracking()
                .SingleOrDefaultAsync(k => k.StaffAccountId == actor.StaffAccountId && k.Key == command.IdempotencyKey, cancellationToken);
            if (existing is not null)
            {
                if (!existing.Fingerprint.AsSpan().SequenceEqual(fingerprint))
                {
                    return PatientCommandFailure.IdempotencyKeyReused;
                }

                outcome.PatientId = existing.PatientId;
                outcome.Replayed = true;
                return null;
            }

            if (command.Phone is { } phone)
            {
                await PatientChannelLock.AcquireAsync(db, phone, cancellationToken);
            }

            // Every candidate rule needs a shared key besides a SIMILAR name: the phone (locked above), its last digits, or
            // the date of birth. Locking those keys (always in this order) makes concurrent registrations that could match
            // each other, even under different spellings, run one after the other and see each other's commit.
            if (command.Phone is { } suffixed)
            {
                await AdvisoryLockAsync(db, "patients.registration-suffix:" + suffixed[^PhoneSuffixDigits..], cancellationToken);
            }

            if (command.DateOfBirth is { } born)
            {
                await AdvisoryLockAsync(db, "patients.registration-dob:" + born.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), cancellationToken);
            }

            if (command.Phone is { } held && !await IsActivatedAsync(db, cancellationToken) && await PhoneHeldAsync(db, held, null, cancellationToken))
            {
                return PatientCommandFailure.PhoneSharingNotEnabled;
            }

            // Evaluated inside the transaction, after the locks: a candidate that appeared since is returned again.
            // The acknowledgement must name exactly the current candidates: none missing, none extra or stale. With no
            // candidate left there is nothing to acknowledge.
            var candidates = await CandidatesAsync(db, command.FullName, command.Phone, command.DateOfBirth, cancellationToken);
            if (candidates.Count > 0 && !candidates.Select(c => c.Id).ToHashSet().SetEquals(command.AcknowledgedCandidateIds))
            {
                outcome.Candidates = candidates;
                return PatientCommandFailure.DuplicateCandidates;
            }

            var now = clock.GetUtcNow().UtcDateTime;
            var patient = new Patient(command.FullName, null, PatientRegistrationSource.Staff, actor.StaffAccountId, IdentityStatuses.Unverified, now);
            patient.SetDemographics(command.DateOfBirth, command.DobPrecision, command.Email, command.Address);
            patient.SetSex(command.Sex); // optional; never defaulted or inferred (OD-PAT-02a)
            db.Patients.Add(patient);
            if (command.Phone is { } contactPhone)
            {
                // A contact only: registration grants no online self-service (that stays the explicit 002B grant action).
                db.ContactPoints.Add(new ContactPoint(patient.Id, contactPhone, isPrimary: true, now, actor.StaffAccountId));
            }

            await db.SaveChangesAsync(cancellationToken);
            db.PatientRevisions.Add(new PatientRevision(patient.Id, patient.Version, RevisionActions.Registered,
                Snapshot(patient, new { phone = command.Phone }), null, actor.StaffAccountId, now));
            db.PatientRegistrationKeys.Add(new PatientRegistrationKey(actor.StaffAccountId, command.IdempotencyKey, fingerprint, patient.Id, now));
            await db.SaveChangesAsync(cancellationToken);
            await context.AuditAsync(AccessAuditActions.Create, AccessAuditResources.Patient, patient.Id, "patient_register", cancellationToken);
            outcome.PatientId = patient.Id;
            return null;
        }, cancellationToken);
        return (failure, outcome);
    }

    // ---------------- demographics (FR-PAT-03, FR-PAT-10) ----------------

    public async Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)> UpdateDemographicsAsync(
        StaffActor actor, DemographicsCommand command, CancellationToken cancellationToken)
    {
        var outcome = new DirectoryOutcome();
        var failure = await RunAsync(actor, StaffPermissions.PatientsWrite, async context =>
        {
            var db = context.Db;
            var (patient, failed) = await LockEditableAsync(db, command.PatientId, command.ExpectedVersion, outcome, cancellationToken);
            if (patient is null)
            {
                return failed;
            }

            var precision = command.DateOfBirth is null ? null : command.DobPrecision;
            var sex = command.ClearSex ? null : command.Sex ?? patient.Sex;
            if (patient.DateOfBirth == command.DateOfBirth && patient.DobPrecision == precision
                && patient.Email == command.Email && patient.Address == command.Address && patient.Sex == sex)
            {
                return PatientCommandFailure.Unchanged;
            }

            // A confirmed record's identity details change only through a confirmed correction (DEC-034); its address
            // and email stay ordinary edits.
            if (patient.IsVerified && (patient.DateOfBirth != command.DateOfBirth || patient.DobPrecision != precision || patient.Sex != sex))
            {
                return PatientCommandFailure.IdentityFieldLocked;
            }

            // FR-PAT-02: removing the email must not leave the record with no way to reach the patient.
            if (patient.Email is not null && command.Email is null
                && !await db.ContactPoints.AnyAsync(c => c.PatientId == patient.Id && c.EndedAtUtc == null, cancellationToken))
            {
                return PatientCommandFailure.LastContact;
            }

            var now = clock.GetUtcNow().UtcDateTime;
            patient.SetDemographics(command.DateOfBirth, command.DobPrecision, command.Email, command.Address);
            patient.SetSex(sex);
            await ReviseAsync(db, patient, RevisionActions.Demographics, null, command.Reason, actor, now, cancellationToken);
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id, "demographics_update", cancellationToken);
            return null;
        }, cancellationToken);
        return (failure, outcome);
    }

    // ---------------- contacts (FR-PAT-04) ----------------

    public async Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)> AddContactAsync(
        StaffActor actor, Guid patientId, int expectedVersion, string phone, bool makePrimary, string? reason, CancellationToken cancellationToken)
    {
        var outcome = new DirectoryOutcome();
        var failure = await RunAsync(actor, StaffPermissions.PatientsWrite, async context =>
        {
            var db = context.Db;
            await PatientChannelLock.AcquireAsync(db, phone, cancellationToken);
            var (patient, failed) = await LockEditableAsync(db, patientId, expectedVersion, outcome, cancellationToken);
            if (patient is null)
            {
                return failed;
            }

            var contacts = await db.ContactPoints.Where(c => c.PatientId == patient.Id && c.EndedAtUtc == null).ToListAsync(cancellationToken);
            if (contacts.Any(c => c.Value == phone))
            {
                return PatientCommandFailure.ContactExists;
            }

            // Same no-sharing rule as every 002B path: before activation a number held by another record (grant or
            // contact) is not attached here. A contact itself never confers access.
            if (!await IsActivatedAsync(db, cancellationToken) && await PhoneHeldAsync(db, phone, patient.Id, cancellationToken))
            {
                return PatientCommandFailure.PhoneSharingNotEnabled;
            }

            var now = clock.GetUtcNow().UtcDateTime;
            var primary = makePrimary || !contacts.Any(c => c.IsPrimary);
            if (primary)
            {
                foreach (var contact in contacts.Where(c => c.IsPrimary))
                {
                    contact.SetPrimary(false);
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            var added = new ContactPoint(patient.Id, phone, primary, now, actor.StaffAccountId);
            db.ContactPoints.Add(added);
            await ReviseAsync(db, patient, RevisionActions.ContactAdded, new { contactId = added.Id, phone, primary }, reason, actor, now, cancellationToken);
            await context.AuditAsync(AccessAuditActions.Create, AccessAuditResources.Patient, patient.Id, "contact_add", cancellationToken);
            return null;
        }, cancellationToken);
        return (failure, outcome);
    }

    public async Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)> EndContactAsync(
        StaffActor actor, Guid patientId, Guid contactId, int expectedVersion, string reason, CancellationToken cancellationToken)
    {
        var outcome = new DirectoryOutcome();
        var failure = await RunAsync(actor, StaffPermissions.PatientsWrite, async context =>
        {
            var db = context.Db;
            var phone = await db.ContactPoints.Where(c => c.Id == contactId && c.PatientId == patientId).Select(c => c.Value)
                .SingleOrDefaultAsync(cancellationToken);
            if (phone is null)
            {
                return PatientCommandFailure.ContactNotFound;
            }

            await PatientChannelLock.AcquireAsync(db, phone, cancellationToken);
            var (patient, failed) = await LockEditableAsync(db, patientId, expectedVersion, outcome, cancellationToken);
            if (patient is null)
            {
                return failed;
            }

            var contacts = await db.ContactPoints.Where(c => c.PatientId == patient.Id && c.EndedAtUtc == null).ToListAsync(cancellationToken);
            var ended = contacts.SingleOrDefault(c => c.Id == contactId);
            if (ended is null)
            {
                return PatientCommandFailure.ContactNotFound;
            }

            // FR-PAT-02: a record keeps at least one way to reach the patient.
            if (contacts.Count == 1 && patient.Email is null)
            {
                return PatientCommandFailure.LastContact;
            }

            var now = clock.GetUtcNow().UtcDateTime;
            ended.End(actor.StaffAccountId, now); // the channel grant, if any, is NOT revoked here (002B revocation does that)
            await db.SaveChangesAsync(cancellationToken);
            var promoted = contacts.Where(c => c.EndedAtUtc == null).OrderByDescending(c => c.CreatedAtUtc).ThenByDescending(c => c.Id).FirstOrDefault();
            if (promoted is not null && !contacts.Any(c => c.EndedAtUtc == null && c.IsPrimary))
            {
                promoted.SetPrimary(true);
            }

            await ReviseAsync(db, patient, RevisionActions.ContactEnded, new { contactId, phone }, reason, actor, now, cancellationToken);
            await context.AuditAsync(AccessAuditActions.Release, AccessAuditResources.Patient, patient.Id, "contact_end", cancellationToken);
            return null;
        }, cancellationToken);
        return (failure, outcome);
    }

    // ---------------- relationships (FR-PAT-04, OD-LEG-02: labels only) ----------------

    public async Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)> AddRelationshipAsync(
        StaffActor actor, RelationshipCommand command, CancellationToken cancellationToken)
    {
        var outcome = new DirectoryOutcome();
        var failure = await RunAsync(actor, StaffPermissions.PatientsWrite, async context =>
        {
            var db = context.Db;
            var (patient, failed) = await LockEditableAsync(db, command.PatientId, command.ExpectedVersion, outcome, cancellationToken);
            if (patient is null)
            {
                return failed;
            }

            if (command.RelatedPatientId is { } relatedId)
            {
                if (relatedId == patient.Id)
                {
                    return PatientCommandFailure.RelationshipConflict;
                }

                // Share-locked: a concurrent merge of the related record waits for this commit, or is seen.
                var related = await db.Patients.FromSql($"SELECT * FROM patients.patients WHERE id = {relatedId} FOR SHARE")
                    .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
                if (related is null)
                {
                    return PatientCommandFailure.RelatedPatientNotFound;
                }

                if (related.IsMerged)
                {
                    outcome.CanonicalPatientId = related.CanonicalPatientId;
                    return PatientCommandFailure.RecordMerged;
                }
            }

            var active = await db.PatientRelationships.Where(r => r.PatientId == patient.Id && r.EndedAtUtc == null).ToListAsync(cancellationToken);
            var now = clock.GetUtcNow().UtcDateTime;
            PatientRelationship? replaced = null;
            if (command.ReplacesRelationshipId is { } replacesId)
            {
                replaced = active.SingleOrDefault(r => r.Id == replacesId);
                if (replaced is null)
                {
                    return PatientCommandFailure.RelationshipNotFound;
                }

                replaced.End(actor.StaffAccountId, command.Reason ?? "replaced", now);
            }

            var remaining = active.Where(r => r.EndedAtUtc == null).ToList();
            if (remaining.Any(r => r.Kind == command.Kind
                                   // Without a record, a person is name + phone: a family may share one phone.
                                   && (command.RelatedPatientId is { } id
                                       ? r.RelatedPatientId == id
                                       : r.RelatedPhoneE164 == command.RelatedPhone && r.RelatedName == command.RelatedName)))
            {
                return PatientCommandFailure.RelationshipConflict; // no duplicate active relationship
            }

            if (command.IsPrimary)
            {
                foreach (var previous in remaining.Where(r => r.Kind == command.Kind && r.IsPrimary))
                {
                    previous.SetPrimary(false); // one active primary per kind; the previous one stays active
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            var relationship = new PatientRelationship(patient.Id, command.Kind, command.RelatedPatientId, command.RelatedName, command.RelatedPhone,
                command.IsPrimary, actor.StaffAccountId, now);
            db.PatientRelationships.Add(relationship);
            await ReviseAsync(db, patient, RevisionActions.RelationshipAdded,
                new { relationshipId = relationship.Id, kind = command.Kind, relatedPatientId = command.RelatedPatientId, replaced = replaced?.Id },
                command.Reason, actor, now, cancellationToken);
            await context.AuditAsync(AccessAuditActions.Create, AccessAuditResources.Patient, patient.Id, "relationship_add", cancellationToken);
            return null;
        }, cancellationToken);
        return (failure, outcome);
    }

    public async Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)> EndRelationshipAsync(
        StaffActor actor, Guid patientId, Guid relationshipId, int expectedVersion, string reason, CancellationToken cancellationToken)
    {
        var outcome = new DirectoryOutcome();
        var failure = await RunAsync(actor, StaffPermissions.PatientsWrite, async context =>
        {
            var db = context.Db;
            var (patient, failed) = await LockEditableAsync(db, patientId, expectedVersion, outcome, cancellationToken);
            if (patient is null)
            {
                return failed;
            }

            var relationship = await db.PatientRelationships
                .SingleOrDefaultAsync(r => r.Id == relationshipId && r.PatientId == patient.Id && r.EndedAtUtc == null, cancellationToken);
            if (relationship is null)
            {
                return PatientCommandFailure.RelationshipNotFound;
            }

            var now = clock.GetUtcNow().UtcDateTime;
            relationship.End(actor.StaffAccountId, reason, now);
            await ReviseAsync(db, patient, RevisionActions.RelationshipEnded, new { relationshipId }, reason, actor, now, cancellationToken);
            await context.AuditAsync(AccessAuditActions.Release, AccessAuditResources.Patient, patient.Id, "relationship_end", cancellationToken);
            return null;
        }, cancellationToken);
        return (failure, outcome);
    }

    // ---------------- archive (FR-PAT-07) ----------------

    public async Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)> SetArchivedAsync(
        StaffActor actor, Guid patientId, int expectedVersion, bool archive, string reason, CancellationToken cancellationToken)
    {
        var outcome = new DirectoryOutcome();
        var failure = await RunAsync(actor, StaffPermissions.PatientsArchive, async context =>
        {
            var db = context.Db;
            var (patient, failed) = await LockEditableAsync(db, patientId, expectedVersion, outcome, cancellationToken);
            if (patient is null)
            {
                return failed;
            }

            if (archive == (patient.RecordStatus == RecordStatuses.Archived))
            {
                return archive ? PatientCommandFailure.AlreadyArchived : PatientCommandFailure.NotArchived;
            }

            // Deletes nothing, cancels no appointment and revokes no grant: only the status (and its revision) change.
            var now = clock.GetUtcNow().UtcDateTime;
            patient.SetRecordStatus(archive ? RecordStatuses.Archived : RecordStatuses.Active);
            await ReviseAsync(db, patient, archive ? RevisionActions.Archived : RevisionActions.Reactivated, null, reason, actor, now, cancellationToken);
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id,
                archive ? "archive" : "reactivate", cancellationToken);
            return null;
        }, cancellationToken);
        return (failure, outcome);
    }

    // ---------------- merge and reversal (FR-PAT-09, OD-AUTH-05: doctor only) ----------------

    public async Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)> MergeAsync(
        StaffActor actor, MergeCommand command, CancellationToken cancellationToken)
    {
        var outcome = new DirectoryOutcome();
        var failure = await RunAsync(actor, StaffPermissions.PatientsMerge, async context =>
        {
            var db = context.Db;
            if (command.SourceId == command.TargetId)
            {
                return PatientCommandFailure.MergeNotAllowed;
            }

            // One merge or reversal at a time: no cycle and no opposite concurrent merge can commit.
            await AdvisoryLockAsync(db, MergeLock, cancellationToken);
            var members = await db.Patients.AsNoTracking().Where(p => p.CanonicalPatientId == command.SourceId && p.Id != command.SourceId)
                .Select(p => p.Id).ToListAsync(cancellationToken);
            var rows = await LockAscendingAsync(db, [command.SourceId, command.TargetId, .. members], cancellationToken);
            if (!rows.TryGetValue(command.SourceId, out var source) || !rows.TryGetValue(command.TargetId, out var target))
            {
                return PatientCommandFailure.PatientNotFound;
            }

            foreach (var record in new[] { source, target })
            {
                if (record.IsMerged)
                {
                    outcome.PatientId = record.Id;
                    outcome.CanonicalPatientId = record.CanonicalPatientId;
                    return PatientCommandFailure.RecordMerged;
                }
            }

            if (source.Version != command.ExpectedSourceVersion || target.Version != command.ExpectedTargetVersion)
            {
                return PatientCommandFailure.VersionMismatch;
            }

            // OD-VER-05 default (fail closed): two records confirmed in person as different details are not merged;
            // staff revoke one side's confirmation first. A merge never moves or copies confirmation evidence.
            if (source.IsVerified && target.IsVerified
                && (!string.Equals(source.FullName, target.FullName, StringComparison.Ordinal) || source.DateOfBirth != target.DateOfBirth
                    || source.DobPrecision != target.DobPrecision || source.Sex != target.Sex))
            {
                return PatientCommandFailure.MergeIdentityConflict;
            }

            var now = clock.GetUtcNow().UtcDateTime;
            var merge = new PatientMerge(source.Id, target.Id, source.RecordStatus, command.Reason, actor.StaffAccountId, now);
            db.PatientMerges.Add(merge);
            db.PatientMergeMembers.Add(new PatientMergeMember(merge.Id, source.Id));
            foreach (var member in members)
            {
                db.PatientMergeMembers.Add(new PatientMergeMember(merge.Id, member));
            }

            await db.SaveChangesAsync(cancellationToken);

            // Only canonical pointers move. No appointment, subject, proof, receipt, grant, contact or history row is
            // re-pointed, copied or widened.
            source.SetRecordStatus(RecordStatuses.Merged);
            source.PointCanonicalAt(target.Id);
            await ReviseAsync(db, source, RevisionActions.MergedAway, new { mergeId = merge.Id, targetPatientId = target.Id }, command.Reason, actor, now, cancellationToken);
            foreach (var member in members)
            {
                rows[member].PointCanonicalAt(target.Id);
            }

            await ReviseAsync(db, target, RevisionActions.MergeTarget, new { mergeId = merge.Id, sourcePatientId = source.Id, members }, command.Reason, actor, now, cancellationToken);
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, source.Id, "merge_source", cancellationToken);
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, target.Id, "merge_target", cancellationToken);
            outcome.MergeId = merge.Id;
            outcome.PatientId = target.Id;
            return null;
        }, cancellationToken);
        return (failure, outcome);
    }

    public async Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)> ReverseMergeAsync(
        StaffActor actor, Guid mergeId, int expectedTargetVersion, string reason, CancellationToken cancellationToken)
    {
        var outcome = new DirectoryOutcome();
        var failure = await RunAsync(actor, StaffPermissions.PatientsMerge, async context =>
        {
            var db = context.Db;
            await AdvisoryLockAsync(db, MergeLock, cancellationToken);
            var merge = await db.PatientMerges.FromSql($"SELECT * FROM patients.patient_merges WHERE id = {mergeId} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken);
            if (merge is null)
            {
                return PatientCommandFailure.MergeNotFound;
            }

            // Only the latest unreversed merge into a target that is still canonical can be reversed.
            if (merge.ReversedAtUtc is not null
                || await db.PatientMerges.AnyAsync(m => m.TargetPatientId == merge.TargetPatientId && m.ReversedAtUtc == null
                                                        && (m.MergedAtUtc > merge.MergedAtUtc || (m.MergedAtUtc == merge.MergedAtUtc && m.Id.CompareTo(merge.Id) > 0)),
                    cancellationToken))
            {
                return PatientCommandFailure.MergeNotReversible;
            }

            var members = await db.PatientMergeMembers.Where(m => m.MergeId == merge.Id).Select(m => m.PatientId).ToListAsync(cancellationToken);
            var rows = await LockAscendingAsync(db, [merge.TargetPatientId, .. members], cancellationToken);
            var target = rows[merge.TargetPatientId];
            var source = rows[merge.SourcePatientId];
            if (target.IsMerged || members.Any(m => rows[m].CanonicalPatientId != target.Id))
            {
                return PatientCommandFailure.MergeNotReversible;
            }

            if (target.Version != expectedTargetVersion)
            {
                return PatientCommandFailure.VersionMismatch;
            }

            var now = clock.GetUtcNow().UtcDateTime;
            merge.Reverse(actor.StaffAccountId, reason, now);
            await db.SaveChangesAsync(cancellationToken);
            source.SetRecordStatus(merge.SourceStatusBefore);
            source.PointCanonicalAt(source.Id);
            await ReviseAsync(db, source, RevisionActions.MergeReversed, new { mergeId = merge.Id }, reason, actor, now, cancellationToken);
            foreach (var member in members.Where(m => m != source.Id))
            {
                rows[member].PointCanonicalAt(source.Id);
            }

            await ReviseAsync(db, target, RevisionActions.MergeTargetReversed, new { mergeId = merge.Id }, reason, actor, now, cancellationToken);

            // Rows the target gained after the merge stay on the target: list them for review (codes only).
            var since = merge.MergedAtUtc;
            var later = new List<string>();
            later.AddRange((await db.ContactPoints.Where(c => c.PatientId == target.Id && c.CreatedAtUtc > since).Select(c => c.Id).ToListAsync(cancellationToken))
                .Select(id => $"contact:{id}"));
            later.AddRange((await db.PatientRelationships.Where(r => r.PatientId == target.Id && r.CreatedAtUtc > since).Select(r => r.Id).ToListAsync(cancellationToken))
                .Select(id => $"relationship:{id}"));
            later.AddRange((await db.ChannelGrants.Where(g => g.PatientId == target.Id && g.GrantedAtUtc > since).Select(g => g.Id).ToListAsync(cancellationToken))
                .Select(id => $"grant:{id}"));
            outcome.LaterTargetChanges = later;
            outcome.MergedAtUtc = since;
            outcome.PatientId = target.Id;
            outcome.MergeId = merge.Id;
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, source.Id, "merge_reversal_source", cancellationToken);
            await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, target.Id, "merge_reversal_target", cancellationToken);
            return null;
        }, cancellationToken);
        return (failure, outcome);
    }

    // ---------------- helpers ----------------

    /// <summary>Candidates (FR-PAT-08), mapped to their canonical record, at most <see cref="MaxCandidates"/>, id order.</summary>
    internal static async Task<List<DuplicateCandidate>> CandidatesAsync(
        PatientsDbContext db, string fullName, string? phone, DateOnly? dateOfBirth, CancellationToken cancellationToken)
    {
        var suffix = phone is null ? null : phone[^PhoneSuffixDigits..];
        var rows = await db.Database.SqlQuery<DuplicateCandidate>(
            $"""
            WITH m AS (
                SELECT g.patient_id AS id, 'same_phone' AS rule FROM patients.channel_grants g
                 WHERE {phone}::text IS NOT NULL AND g.phone_e164 = {phone}::text AND g.revoked_at_utc IS NULL
                UNION ALL
                SELECT c.patient_id, 'same_phone' FROM patients.contact_points c
                 WHERE {phone}::text IS NOT NULL AND c.value = {phone}::text AND c.ended_at_utc IS NULL
                UNION ALL
                SELECT p.id, 'similar_name_dob' FROM patients.patients p
                 WHERE {dateOfBirth}::date IS NOT NULL AND p.date_of_birth = {dateOfBirth}::date
                   AND p.search_name % patients.search_normalize({fullName}::text)
                UNION ALL
                SELECT c.patient_id, 'similar_name_phone_suffix' FROM patients.contact_points c JOIN patients.patients p ON p.id = c.patient_id
                 WHERE {suffix}::text IS NOT NULL AND c.ended_at_utc IS NULL AND c.value LIKE '%' || {suffix}::text
                   AND p.search_name % patients.search_normalize({fullName}::text)
            )
            SELECT r.id AS "Id", r.record_number AS "RecordNumber", r.full_name AS "FullName", r.record_status AS "RecordStatus",
                   r.identity_status AS "IdentityStatus", r.date_of_birth AS "DateOfBirth", string_agg(DISTINCT m.rule, ',' ORDER BY m.rule) AS "Rules"
              FROM m JOIN patients.patients s ON s.id = m.id JOIN patients.patients r ON r.id = s.canonical_patient_id
             GROUP BY r.id
             ORDER BY r.id
             LIMIT {MaxCandidates}
            """).ToListAsync(cancellationToken);
        return rows;
    }

    /// <summary>Another record (or any, when <paramref name="exceptPatientId"/> is null) holds the phone by grant or contact.</summary>
    private static async Task<bool> PhoneHeldAsync(PatientsDbContext db, string phone, Guid? exceptPatientId, CancellationToken cancellationToken)
    {
        var except = exceptPatientId ?? Guid.Empty; // Guid.Empty is never a record id
        return await db.ChannelGrants.AnyAsync(g => g.PhoneE164 == phone && g.RevokedAtUtc == null && g.PatientId != except, cancellationToken)
               || await db.ContactPoints.AnyAsync(c => c.Value == phone && c.EndedAtUtc == null && c.PatientId != except, cancellationToken);
    }

    /// <summary>Locks the record for an edit: present, expected version, not merged (then the canonical id is reported).</summary>
    private static async Task<(Patient? Patient, PatientCommandFailure? Failure)> LockEditableAsync(
        PatientsDbContext db, Guid patientId, int expectedVersion, DirectoryOutcome outcome, CancellationToken cancellationToken)
    {
        var patient = await db.Patients.FromSql($"SELECT * FROM patients.patients WHERE id = {patientId} FOR UPDATE").SingleOrDefaultAsync(cancellationToken);
        if (patient is null)
        {
            return (null, PatientCommandFailure.PatientNotFound);
        }

        if (patient.IsMerged)
        {
            outcome.CanonicalPatientId = patient.CanonicalPatientId;
            return (null, PatientCommandFailure.RecordMerged);
        }

        return patient.Version == expectedVersion ? (patient, null) : (null, PatientCommandFailure.VersionMismatch);
    }

    private static async Task<Dictionary<Guid, Patient>> LockAscendingAsync(PatientsDbContext db, IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var rows = new Dictionary<Guid, Patient>();
        foreach (var id in ids.Distinct().Order())
        {
            var row = await db.Patients.FromSql($"SELECT * FROM patients.patients WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(cancellationToken);
            if (row is not null)
            {
                rows[id] = row;
            }
        }

        return rows;
    }

    /// <summary>
    /// Appends the revision of the next version FIRST, with its own statement (the database accepts a demographic or
    /// status change only together with it), then bumps the version and saves every pending change. Callers apply the
    /// change to the tracked record before calling, so the snapshot is the state after the change.
    /// </summary>
    private static async Task ReviseAsync(
        PatientsDbContext db, Patient patient, string action, object? change, string? reason, StaffActor actor, DateTime now, CancellationToken cancellationToken)
    {
        var version = patient.Version + 1;
        var snapshot = Snapshot(patient, change);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO patients.patient_revisions (patient_id, version, action, snapshot, reason, changed_by_staff_id, changed_at_utc) VALUES ({patient.Id}, {version}, {action}, {snapshot}::jsonb, {reason}, {actor.StaffAccountId}, {now})",
            cancellationToken);
        patient.Touch(now);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string Snapshot(Patient patient, object? change) => JsonSerializer.Serialize(new
    {
        fullName = patient.FullName,
        dateOfBirth = patient.DateOfBirth?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        dobPrecision = patient.DobPrecision,
        sex = patient.Sex,
        email = patient.Email,
        address = patient.Address,
        recordStatus = patient.RecordStatus,
        identityStatus = patient.IdentityStatus,
        canonicalPatientId = patient.CanonicalPatientId,
        change,
    }, SnapshotJson);

    private static Task AdvisoryLockAsync(PatientsDbContext db, string key, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);

    // A request without sex keeps the 002C fingerprint byte-identical (keys stored before V-1 still replay).
    private static byte[] Fingerprint(RegistrationCommand command) => SHA256.HashData(Encoding.UTF8.GetBytes(command.Sex is null
        ? JsonSerializer.Serialize(new
        {
            command.FullName,
            command.Phone,
            command.Email,
            dob = command.DateOfBirth?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            command.DobPrecision,
            command.Address,
        })
        : JsonSerializer.Serialize(new
        {
            command.FullName,
            command.Phone,
            command.Email,
            dob = command.DateOfBirth?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            command.DobPrecision,
            command.Address,
            command.Sex,
        })));
}
