using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Identity;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Patients.Admin;

/// <summary>Confirmed values as the staff member read them back to the patient (all required).</summary>
internal sealed record ConfirmedValues(string FullName, DateOnly DateOfBirth, string DobPrecision, string Sex);

internal sealed record ConfirmationCommand(Guid PatientId, int ExpectedVersion, string IdempotencyKey, ConfirmedValues Values, string? Note)
{
    public override string ToString() => $"ConfirmationCommand {{ PatientId = {PatientId} }}";
}

internal sealed record ConfirmedCorrectionCommand(
    Guid PatientId, int ExpectedVersion, string IdempotencyKey, ConfirmedValues Values, string Reason, string? Note)
{
    public override string ToString() => $"ConfirmedCorrectionCommand {{ PatientId = {PatientId} }}";
}

internal sealed record ConfirmationRevocationCommand(Guid PatientId, int ExpectedVersion, string IdempotencyKey, string Reason)
{
    public override string ToString() => $"ConfirmationRevocationCommand {{ PatientId = {PatientId} }}";
}

internal sealed record ConfirmationRejectionCommand(Guid PatientId, int ExpectedVersion, string IdempotencyKey, string ReasonCode, string? Note)
{
    public override string ToString() => $"ConfirmationRejectionCommand {{ PatientId = {PatientId} }}";
}

/// <summary>What a confirmation command produced (also for an idempotent replay).</summary>
internal sealed class ConfirmationOutcome
{
    public Guid? EventId { get; set; }

    public int? Version { get; set; }

    public string? IdentityStatus { get; set; }

    public Guid? ReviewCaseId { get; set; }

    public bool Replayed { get; set; }

    public Guid? CanonicalPatientId { get; set; }

    /// <summary>For <see cref="PatientCommandFailure.IdentityFieldsIncomplete"/>: which stored details are missing.</summary>
    public IReadOnlyList<string> MissingFields { get; set; } = [];
}

/// <summary>
/// EDHR-002C-V in-person patient confirmation (DEC-034). One transaction per command, in the approved order:
/// staff access revalidated (share-locked) → idempotency key (advisory lock, then the stored event) → gate → record row
/// <c>FOR UPDATE</c> → state and expected version (a rejection then locks its review-case key) → evidence (version v+1) →
/// revision (v+1) → record update (v+1) → review case → access audit (content-free) → commit. Nothing here touches a contact, grant, proof, receipt,
/// appointment, subject, reference or record number, and nothing confirms a patient implicitly.
/// </summary>
internal sealed partial class PatientAdminCommands
{
    private const string ConfirmOperation = "confirm";
    private const string CorrectOperation = "correct";
    private const string RevokeOperation = "revoke";
    private const string RejectOperation = "reject";

    public Task<(PatientCommandFailure? Failure, ConfirmationOutcome Outcome)> ConfirmPatientAsync(
        StaffActor actor, ConfirmationCommand command, CancellationToken cancellationToken) =>
        RunConfirmationAsync(actor, ConfirmOperation, command.PatientId, command.ExpectedVersion, command.IdempotencyKey,
            new { command.Values.FullName, dob = Iso(command.Values.DateOfBirth), command.Values.DobPrecision, command.Values.Sex, command.Note },
            async (context, patient, outcome, now) =>
            {
                if (patient.RecordStatus == RecordStatuses.Archived)
                {
                    return PatientCommandFailure.RecordArchived;
                }

                if (patient.IdentityStatus == IdentityStatuses.Quarantined)
                {
                    return PatientCommandFailure.RecordQuarantined;
                }

                if (patient.IsVerified)
                {
                    return PatientCommandFailure.IdentityAlreadyVerified;
                }

                // Only stored details are confirmed (OD-VER-T4): anything missing is fixed first by the demographics edit.
                var missing = new List<string>();
                if (patient.DateOfBirth is null)
                {
                    missing.Add("dateOfBirth");
                }
                else if (patient.DobPrecision != DobPrecisions.Exact)
                {
                    missing.Add("dobPrecision"); // an estimated date is never turned into an exact one here
                }

                if (patient.Sex is null)
                {
                    missing.Add("sex");
                }

                if (missing.Count > 0)
                {
                    outcome.MissingFields = missing;
                    return PatientCommandFailure.IdentityFieldsIncomplete;
                }

                if (!Matches(patient, command.Values))
                {
                    return PatientCommandFailure.IdentityValuesChanged;
                }

                // An unresolved identity mismatch must not be overtaken by a fresh confirmation (OD-VER-06).
                if (await context.Db.ReviewCases.AnyAsync(
                        c => c.PatientId == patient.Id && c.Kind == ReviewKinds.VerificationMismatch && c.Status == ReviewStatuses.Open, cancellationToken))
                {
                    return PatientCommandFailure.IdentityMismatchOpen;
                }

                var evidence = NewEvidence(context, patient, VerificationActions.Verified, now)
                    .WithConfirmedValues(command.Values.FullName, command.Values.DateOfBirth, command.Values.DobPrecision, command.Values.Sex, command.Note);
                context.Db.IdentityVerifications.Add(evidence);
                await context.Db.SaveChangesAsync(cancellationToken);
                patient.ApplyConfirmation(evidence);
                await ReviseAsync(context.Db, patient, RevisionActions.IdentityVerified, new { verificationId = evidence.Id }, null, context.Actor, now, cancellationToken);
                await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id, "identity_confirm", cancellationToken);
                outcome.EventId = evidence.Id;
                return null;
            }, cancellationToken);

    public Task<(PatientCommandFailure? Failure, ConfirmationOutcome Outcome)> CorrectConfirmedPatientAsync(
        StaffActor actor, ConfirmedCorrectionCommand command, CancellationToken cancellationToken) =>
        RunConfirmationAsync(actor, CorrectOperation, command.PatientId, command.ExpectedVersion, command.IdempotencyKey,
            new { command.Values.FullName, dob = Iso(command.Values.DateOfBirth), command.Values.DobPrecision, command.Values.Sex, command.Reason, command.Note },
            async (context, patient, outcome, now) =>
            {
                if (!patient.IsVerified)
                {
                    return PatientCommandFailure.IdentityNotVerified;
                }

                if (patient.RecordStatus == RecordStatuses.Archived)
                {
                    return PatientCommandFailure.RecordArchived;
                }

                if (Matches(patient, command.Values))
                {
                    return PatientCommandFailure.Unchanged;
                }

                var evidence = NewEvidence(context, patient, VerificationActions.Corrected, now)
                    .WithConfirmedValues(command.Values.FullName, command.Values.DateOfBirth, command.Values.DobPrecision, command.Values.Sex, command.Note)
                    .WithReason(null, command.Reason);
                outcome.EventId = await ApplyCorrectionAsync(context, patient, evidence, command.Reason, now, cancellationToken);
                await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id, "identity_correct", cancellationToken);
                return null;
            }, cancellationToken);

    public Task<(PatientCommandFailure? Failure, ConfirmationOutcome Outcome)> RevokeConfirmationAsync(
        StaffActor actor, ConfirmationRevocationCommand command, CancellationToken cancellationToken) =>
        RunConfirmationAsync(actor, RevokeOperation, command.PatientId, command.ExpectedVersion, command.IdempotencyKey,
            new { command.Reason },
            async (context, patient, outcome, now) =>
            {
                // Removing trust stays possible on an archived record (design §2.5).
                if (!patient.IsVerified)
                {
                    return PatientCommandFailure.IdentityNotVerified;
                }

                var evidence = NewEvidence(context, patient, VerificationActions.Revoked, now).WithReason(null, command.Reason);
                context.Db.IdentityVerifications.Add(evidence);
                await context.Db.SaveChangesAsync(cancellationToken);
                patient.RevokeConfirmation();
                await ReviseAsync(context.Db, patient, RevisionActions.IdentityRevoked, new { verificationId = evidence.Id }, command.Reason, context.Actor, now, cancellationToken);
                await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id, "identity_revoke", cancellationToken);
                outcome.EventId = evidence.Id;
                return null;
            }, cancellationToken);

    public Task<(PatientCommandFailure? Failure, ConfirmationOutcome Outcome)> RejectConfirmationAsync(
        StaffActor actor, ConfirmationRejectionCommand command, CancellationToken cancellationToken) =>
        RunConfirmationAsync(actor, RejectOperation, command.PatientId, command.ExpectedVersion, command.IdempotencyKey,
            new { command.ReasonCode, command.Note },
            async (context, patient, outcome, now) =>
            {
                if (patient.RecordStatus == RecordStatuses.Archived)
                {
                    return PatientCommandFailure.RecordArchived;
                }

                if (patient.IdentityStatus == IdentityStatuses.Quarantined)
                {
                    return PatientCommandFailure.RecordQuarantined;
                }

                if (patient.IsVerified)
                {
                    return PatientCommandFailure.IdentityAlreadyVerified; // a confirmed record is revoked, not rejected
                }

                // The evidence names the case this rejection opens or re-occurs on, so a replay returns exactly that case. The
                // key stays locked until commit; the case row itself is still written at step 7 (deferred foreign key).
                var candidate = new ReviewCase(patient.Id, ReviewKinds.VerificationMismatch, ReviewSignals.InPersonMismatch,
                    ReviewQueue.RecordKey(ReviewKinds.VerificationMismatch, patient.Id), now, note: command.Note);
                var open = await ReviewQueue.FindOpenAsync(context.Db, candidate.DedupeKey, cancellationToken);
                var evidence = NewEvidence(context, patient, VerificationActions.Rejected, now)
                    .WithReason(command.ReasonCode, null).WithNote(command.Note).ForReviewCase((open ?? candidate).Id);
                context.Db.IdentityVerifications.Add(evidence);
                await context.Db.SaveChangesAsync(cancellationToken);
                // No field and no status changes: the version advances so the event, revision and record stay in step.
                await ReviseAsync(context.Db, patient, RevisionActions.IdentityRejected,
                    new { verificationId = evidence.Id, reasonCode = command.ReasonCode }, null, context.Actor, now, cancellationToken);
                var review = await ReviewQueue.OpenAsync(context.Db, candidate, cancellationToken);
                await context.Db.SaveChangesAsync(cancellationToken);
                await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id, "identity_reject", cancellationToken);
                outcome.EventId = evidence.Id;
                outcome.ReviewCaseId = review.Id;
                return null;
            }, cancellationToken);

    // ---------------- 002B actions on a confirmed record (design §2.4) ----------------

    private async Task<PatientCommandFailure?> CorrectConfirmedNameAsync(
        Context context, Patient patient, string newName, string reason, CancellationToken cancellationToken)
    {
        if (!context.Has(StaffPermissions.PatientsIdentityAttest))
        {
            return PatientCommandFailure.IdentityAttestRequired;
        }

        if (patient.RecordStatus == RecordStatuses.Archived)
        {
            return PatientCommandFailure.RecordArchived;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        // 002B corrections are made after in-person confirmation (OD-ID-07); the other confirmed values stay as they are.
        var evidence = NewEvidence(context, patient, VerificationActions.Corrected, now)
            .WithConfirmedValues(newName, patient.DateOfBirth!.Value, patient.DobPrecision!, patient.Sex!, null)
            .WithReason(null, reason);
        await ApplyCorrectionAsync(context, patient, evidence, reason, now, cancellationToken);
        await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id, "name_correction_confirmed", cancellationToken);
        return null;
    }

    private async Task<PatientCommandFailure?> QuarantineConfirmedAsync(
        Context context, Patient patient, string reason, CancellationToken cancellationToken)
    {
        if (!context.Has(StaffPermissions.PatientsIdentityAttest))
        {
            return PatientCommandFailure.IdentityAttestRequired;
        }

        var db = context.Db;
        var now = clock.GetUtcNow().UtcDateTime;
        var evidence = NewEvidence(context, patient, VerificationActions.Revoked, now).WithReason(ConfirmationReasonCodes.Quarantined, reason);
        db.IdentityVerifications.Add(evidence);
        await db.SaveChangesAsync(cancellationToken);
        patient.Quarantine(); // removes the current confirmation in the same update
        await ReviseAsync(db, patient, RevisionActions.IdentityRevoked, new { verificationId = evidence.Id, quarantined = true }, reason, context.Actor, now, cancellationToken);
        await ReviewQueue.OpenAsync(db,
            new ReviewCase(patient.Id, ReviewKinds.Quarantine, ReviewSignals.StaffQuarantine,
                ReviewQueue.RecordKey(ReviewKinds.Quarantine, patient.Id), now, note: reason),
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await context.AuditAsync(AccessAuditActions.StatusChange, AccessAuditResources.Patient, patient.Id, "quarantine_confirmed", cancellationToken);
        return null;
    }

    // ---------------- helpers ----------------

    /// <summary>Evidence first, then (when the name changes) the 002B name evidence the name guard requires, then revision + update.</summary>
    private static async Task<Guid> ApplyCorrectionAsync(
        Context context, Patient patient, PatientIdentityVerification evidence, string reason, DateTime now, CancellationToken cancellationToken)
    {
        var db = context.Db;
        db.IdentityVerifications.Add(evidence);
        if (!string.Equals(patient.FullName, evidence.FullName, StringComparison.Ordinal))
        {
            db.NameRevisions.Add(new NameRevision(patient.Id, patient.Version + 1, patient.FullName, evidence.FullName!, reason, context.Actor.StaffAccountId, now));
        }

        await db.SaveChangesAsync(cancellationToken);
        patient.ApplyConfirmation(evidence);
        await ReviseAsync(db, patient, RevisionActions.IdentityCorrected, new { verificationId = evidence.Id }, reason, context.Actor, now, cancellationToken);
        return evidence.Id;
    }

    private static PatientIdentityVerification NewEvidence(Context context, Patient patient, string action, DateTime now) =>
        new(patient.Id, patient.Version + 1, action, context.Actor.StaffAccountId, now, context.IdempotencyKey, context.Fingerprint);

    private static bool Matches(Patient patient, ConfirmedValues values) =>
        string.Equals(patient.FullName, values.FullName, StringComparison.Ordinal)
        && patient.DateOfBirth == values.DateOfBirth
        && patient.DobPrecision == values.DobPrecision
        && patient.Sex == values.Sex;

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The shared frame: the fingerprint binds the operation, the target record, the expected version and the body, so a
    /// key reused for another record, operation or body is refused instead of replayed.
    /// </summary>
    private async Task<(PatientCommandFailure? Failure, ConfirmationOutcome Outcome)> RunConfirmationAsync(
        StaffActor actor, string operation, Guid patientId, int expectedVersion, string idempotencyKey, object body,
        Func<Context, Patient, ConfirmationOutcome, DateTime, Task<PatientCommandFailure?>> apply, CancellationToken cancellationToken)
    {
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { operation, patientId, expectedVersion, body })));
        var outcome = new ConfirmationOutcome();
        var failure = await RunAsync(actor, StaffPermissions.PatientsIdentityAttest, async context =>
        {
            outcome = new ConfirmationOutcome(); // a retried attempt starts clean
            var db = context.Db;
            await AdvisoryLockAsync(db, $"patients.identity-key:{actor.StaffAccountId:N}:{idempotencyKey}", cancellationToken);
            var existing = await db.IdentityVerifications.AsNoTracking()
                .SingleOrDefaultAsync(v => v.ActorStaffId == actor.StaffAccountId && v.IdempotencyKey == idempotencyKey, cancellationToken);
            if (existing is not null)
            {
                if (!existing.RequestFingerprint.AsSpan().SequenceEqual(fingerprint))
                {
                    return PatientCommandFailure.IdempotencyConflict;
                }

                outcome.Replayed = true;
                outcome.EventId = existing.Id;
                outcome.Version = existing.PatientVersion;
                outcome.IdentityStatus = await db.Database.SqlQuery<string>(
                        $"SELECT snapshot ->> 'identityStatus' AS \"Value\" FROM patients.patient_revisions WHERE patient_id = {existing.PatientId} AND version = {existing.PatientVersion}")
                    .SingleAsync(cancellationToken);
                outcome.ReviewCaseId = existing.ReviewCaseId;
                return null;
            }

            if (!await db.IdentityMarkers.AnyAsync(m => m.Marker == IdentityMarkerNames.PatientConfirmationEnabled, cancellationToken))
            {
                return PatientCommandFailure.VerificationDisabled;
            }

            var patient = await db.Patients.FromSql($"SELECT * FROM patients.patients WHERE id = {patientId} FOR UPDATE").SingleOrDefaultAsync(cancellationToken);
            if (patient is null)
            {
                return PatientCommandFailure.PatientNotFound;
            }

            if (patient.IsMerged)
            {
                outcome.CanonicalPatientId = patient.CanonicalPatientId;
                return PatientCommandFailure.RecordMerged;
            }

            if (patient.Version != expectedVersion)
            {
                return PatientCommandFailure.VersionMismatch;
            }

            var keyed = context with { IdempotencyKey = idempotencyKey, Fingerprint = fingerprint };
            var failed = await apply(keyed, patient, outcome, clock.GetUtcNow().UtcDateTime);
            if (failed is null)
            {
                outcome.Version = patient.Version;
                outcome.IdentityStatus = patient.IdentityStatus;
            }

            return failed;
        }, cancellationToken);
        return (failure, outcome);
    }
}
