using System.Security.Cryptography;
using System.Text;
using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Identity;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace DentalClinic.Modules.Patients.Operations;

/// <summary>Counts only: no name, phone, id or reference.</summary>
internal sealed record IdentityReport(
    int Patients, int CreatedByOtp, int CreatedByStaff, int WithOneAppointment, int WithTwoAppointments, int WithThreeOrMore,
    int WithSeveralOpenBookings, int WithOverlappingOpenBookings, int MixingOnlineAndReusedStaffBookings, int ReusedStaffBookings,
    int NeedingReview);

/// <summary>
/// The dry run (phase 0) and the post-migration review queue. The signals only prioritise a staff look; they are not
/// proof of ambiguity (overwritten and typed names cannot be reconstructed), so every legacy record stays unverified
/// whether or not it is flagged.
/// </summary>
internal sealed class IdentityReview(
    NpgsqlDataSource dataSource, PatientsDbContext db, IBookingIdentitySignalReader signals, IStaffAccessGuard guard, IAccessAudit audit,
    TimeProvider clock)
{
    private const string CliRoute = "CLI patients:identity:open-review-cases";

    /// <summary>Read-only and valid before the EDHR-002B migrations (uses only earlier columns).</summary>
    public async Task<IdentityReport> ReportAsync(CancellationToken cancellationToken)
    {
        int total = 0, otp = 0, staff = 0;
        await using (var command = dataSource.CreateCommand(
            "SELECT count(*), count(*) FILTER (WHERE registered_via = 'otp'), count(*) FILTER (WHERE registered_via = 'staff') FROM patients.patients"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                (total, otp, staff) = ((int)reader.GetInt64(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2));
            }
        }

        var rows = await signals.GetSignalsAsync(cancellationToken);
        return new IdentityReport(
            total, otp, staff,
            rows.Count(r => r.Appointments == 1), rows.Count(r => r.Appointments == 2), rows.Count(r => r.Appointments >= 3),
            rows.Count(r => r.OpenAppointments > 1), rows.Count(r => r.OverlappingOpenAppointments),
            rows.Count(r => r is { OnlineBookings: > 0, ReusedStaffBookings: > 0 }), rows.Sum(r => r.ReusedStaffBookings),
            rows.Count(r => r.NeedsReview));
    }

    /// <summary>
    /// How many <c>legacy_ambiguous</c> cases an apply would open: records backfilled from the legacy phone column that
    /// show a signal and were never flagged this way before.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> CandidatesAsync(CancellationToken cancellationToken)
    {
        var flagged = (await signals.GetSignalsAsync(cancellationToken)).Where(s => s.NeedsReview).Select(s => s.PatientId).ToList();
        return await db.Patients.AsNoTracking()
            .Where(p => flagged.Contains(p.Id)
                        && db.ChannelGrants.Any(g => g.PatientId == p.Id && g.Source == GrantSources.LegacyBackfill)
                        && !db.ReviewCases.Any(c => c.PatientId == p.Id && c.Kind == ReviewKinds.LegacyAmbiguous && c.Signal == ReviewSignals.BookingSignals))
            .OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Opens the cases in one audited transaction. It quarantines nothing and attributes nothing. Null when the actor may
    /// no longer do this.
    /// </summary>
    public async Task<int?> OpenCasesAsync(Guid actorId, CancellationToken cancellationToken)
    {
        var candidates = await CandidatesAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await guard.RevalidateActorAsync(actorId, StaffPermissions.PatientsIdentityVerify, transaction.GetDbTransaction(), cancellationToken))
        {
            return null;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var id in candidates)
        {
            var review = new ReviewCase(id, ReviewKinds.LegacyAmbiguous, ReviewSignals.BookingSignals,
                ReviewQueue.RecordKey(ReviewKinds.LegacyAmbiguous, id, ReviewSignals.BookingSignals), now);
            db.ReviewCases.Add(review);
            await audit.RecordAsync(
                new AccessAuditEntry(actorId, null, StaffPermissions.PatientsIdentityVerify, AccessAuditActions.Create,
                    AccessAuditResources.PatientReview, review.Id, AccessAuditOutcomes.Allowed, CliRoute, "legacy_signal"),
                transaction.GetDbTransaction(), cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return candidates.Count;
    }
}

/// <summary>
/// Whether this release may activate phone sharing. There is deliberately no configuration value, endpoint or flag: the
/// only registered implementation is closed, and the database independently refuses the marker outside synthetic test
/// databases. Opening it needs a later, separately approved release.
/// </summary>
internal interface IPhoneSharingActivationGate
{
    bool IsOpen { get; }
}

internal sealed class ClosedPhoneSharingActivationGate : IPhoneSharingActivationGate
{
    public bool IsOpen => false;
}

internal sealed record ActivationPreview(bool AlreadyActive, bool Available, int Patients, int Quarantined, int OpenReviewCases, string Fingerprint);

internal enum ActivationResult
{
    Activated,
    UnavailableInThisRelease,
    AlreadyActive,
    ActorNotAllowed,
    PlanChanged,
}

/// <summary>The one-way, previewed and confirmed phone-sharing activation (synthetic verification only today).</summary>
internal sealed class PhoneSharingActivation(
    PatientsDbContext db, IStaffAccessGuard guard, IAccessAudit audit, IPhoneSharingActivationGate gate, TimeProvider clock)
{
    private const string CliRoute = "CLI patients:identity:activate-phone-sharing";

    public async Task<ActivationPreview> PreviewAsync(CancellationToken cancellationToken)
    {
        var active = await db.IdentityMarkers.AnyAsync(m => m.Marker == IdentityMarkerNames.PhoneSharingActivation, cancellationToken);
        var patients = await db.Patients.CountAsync(cancellationToken);
        var quarantined = await db.Patients.CountAsync(p => p.IdentityStatus == IdentityStatuses.Quarantined, cancellationToken);
        var open = await db.ReviewCases.CountAsync(c => c.Status == ReviewStatuses.Open, cancellationToken);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"phone-sharing:v1|{active}|{patients}|{quarantined}|{open}")))[..16].ToLowerInvariant();
        return new ActivationPreview(active, gate.IsOpen, patients, quarantined, open, fingerprint);
    }

    public async Task<ActivationResult> ApplyAsync(Guid actorId, string fingerprint, CancellationToken cancellationToken)
    {
        if (!gate.IsOpen)
        {
            return ActivationResult.UnavailableInThisRelease; // before any read lock or write
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await guard.RevalidateActorAsync(actorId, StaffPermissions.AccountsManage, transaction.GetDbTransaction(), cancellationToken))
        {
            return ActivationResult.ActorNotAllowed;
        }

        var preview = await PreviewAsync(cancellationToken);
        if (preview.AlreadyActive)
        {
            return ActivationResult.AlreadyActive;
        }

        if (!string.Equals(preview.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return ActivationResult.PlanChanged;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO patients.identity_markers (marker, recorded_at_utc, recorded_by_staff_id) VALUES ({IdentityMarkerNames.PhoneSharingActivation}, {now}, {actorId})",
            cancellationToken);
        await audit.RecordAsync(
            new AccessAuditEntry(actorId, null, StaffPermissions.AccountsManage, AccessAuditActions.StatusChange, AccessAuditResources.PatientChannel,
                null, AccessAuditOutcomes.Allowed, CliRoute, "phone_sharing_activation"),
            transaction.GetDbTransaction(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ActivationResult.Activated;
    }
}

/// <param name="Violations">Rows breaking the condition; 0 means satisfied.</param>
internal sealed record RollbackCondition(string Code, string Description, long Violations);

/// <summary>
/// The data conditions for rolling the APPLICATION back to an EDHR-002A build (schema kept), checked with the
/// application stopped: docs/edhr/ROLLBACK_RUNBOOK.md. Read-only, in one repeatable-read snapshot. Any violation means
/// roll forward only. It cannot check that the application is stopped, that a verified backup exists, or which build is
/// deployed.
/// </summary>
internal sealed class ApplicationRollbackCheck(NpgsqlDataSource dataSource, TimeProvider clock)
{
    private static readonly (string Code, string Description, string Sql)[] Conditions =
    [
        ("phone_sharing_not_activated", "Phone sharing has never been activated",
            "SELECT count(*) FROM patients.identity_markers WHERE marker = 'phone_sharing_activation'"),
        ("no_irreversible_identity_write", "No name correction or formal verification has ever happened",
            "SELECT (SELECT count(*) FROM patients.identity_markers WHERE marker IN ('first_name_correction', 'first_formal_verification')) " +
            "+ (SELECT count(*) FROM patients.patient_name_revisions)"),
        ("every_record_anchored", "Every record has a legacy phone anchor",
            "SELECT count(*) FROM patients.patients WHERE phone_e164 IS NULL"),
        ("one_grant_matching_anchor", "Every record has exactly one active grant, for its own anchor",
            "SELECT count(*) FROM patients.patients p WHERE " +
            "(SELECT count(*) FROM patients.channel_grants g WHERE g.patient_id = p.id AND g.revoked_at_utc IS NULL) <> 1 " +
            "OR NOT EXISTS (SELECT 1 FROM patients.channel_grants g WHERE g.patient_id = p.id AND g.revoked_at_utc IS NULL AND g.phone_e164 = p.phone_e164)"),
        ("contact_matches_anchor", "Every record's only active contact is its anchor",
            "SELECT count(*) FROM patients.patients p WHERE EXISTS (SELECT 1 FROM patients.contact_points c " +
            "WHERE c.patient_id = p.id AND c.ended_at_utc IS NULL AND c.value IS DISTINCT FROM p.phone_e164) " +
            "OR NOT EXISTS (SELECT 1 FROM patients.contact_points c WHERE c.patient_id = p.id AND c.ended_at_utc IS NULL AND c.is_primary)"),
        ("no_quarantined_or_provisional_record", "No record is quarantined or provisional (an older build ignores identity status)",
            "SELECT count(*) FROM patients.patients WHERE identity_status <> 'unverified'"),
        ("every_proof_expired", "Every verification and management proof has expired (an older build checks no grant)",
            "SELECT (SELECT count(*) FROM patients.verification_proofs WHERE expires_at_utc > @now) " +
            "+ (SELECT count(*) FROM patients.management_proofs WHERE expires_at_utc > @now)"),
        // EDHR-002C: an older build ignores record status, merges and the directory history.
        ("no_directory_write", "No EDHR-002C registration, revision, relationship, archive or merge exists (an older build ignores them)",
            "SELECT (SELECT count(*) FROM patients.patient_revisions) + (SELECT count(*) FROM patients.patient_relationships) " +
            "+ (SELECT count(*) FROM patients.patient_merges) + (SELECT count(*) FROM patients.patient_registration_keys) " +
            "+ (SELECT count(*) FROM patients.patients WHERE record_status <> 'active')"),
    ];

    public async Task<IReadOnlyList<RollbackCondition>> CheckAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        var result = new List<RollbackCondition>(Conditions.Length);
        foreach (var (code, description, sql) in Conditions)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("now", now);
            result.Add(new RollbackCondition(code, description, Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture)));
        }

        return result;
    }
}
