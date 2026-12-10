using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DentalClinic.Modules.Patients.Identity;

/// <summary>
/// Which record a successful BOOKING verification books under (docs/edhr/IDENTITY_AND_MIGRATION.md §3). Runs inside the
/// verification transaction, after the challenge row lock and <see cref="PatientChannelLock"/> (then, when it flags a
/// case, the <see cref="ReviewQueue"/> key lock). It never renames, never merges and its outcome is invisible in the
/// response.
/// <para><c>G</c> = records with an active grant for the phone that are not quarantined.</para>
/// <list type="bullet">
/// <item>No active grant: create an <c>unverified</c> record, contact and grant (anchor only if free), and flag it
///   when other records hold the phone as a contact.</item>
/// <item>Before phone-sharing activation: use the sole granted record without renaming it, even when quarantined, and
///   flag a mismatch or quarantine for review.</item>
/// <item>After activation: use the ONE matching record of <c>G</c>; otherwise create (or, when several match, reuse the
///   one previously created for that ambiguity) a distinct <c>provisional</c> record.</item>
/// </list>
/// </summary>
internal sealed class PublicIdentityResolver(PatientsDbContext db, IOptions<IdentityOptions> options)
{
    private sealed record Granted(Patient Patient, DateTime GrantedAtUtc);

    public async Task<Guid> ResolveAsync(string phoneE164, string fullName, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var granted = await (
                from grant in db.ChannelGrants
                join patient in db.Patients on grant.PatientId equals patient.Id
                where grant.PhoneE164 == phoneE164 && grant.RevokedAtUtc == null
                orderby grant.GrantedAtUtc descending, grant.Id descending
                select new Granted(patient, grant.GrantedAtUtc))
            .ToListAsync(cancellationToken);

        var normalized = PatientNameNormalizer.Normalize(fullName);
        if (granted.Count == 0)
        {
            // Records may hold the number as a contact only (staff-entered). A contact gives no access and nothing is
            // inferred from it: the holder still gets a record of their own, and staff are told to look at both.
            var contactOnly = await db.ContactPoints.AnyAsync(c => c.Value == phoneE164 && c.EndedAtUtc == null, cancellationToken);
            var own = await CreateAsync(phoneE164, fullName, IdentityStatuses.Unverified, nowUtc, cancellationToken);
            if (contactOnly)
            {
                await FlagAsync(own.Id, ReviewKinds.LegacyAmbiguous, ReviewSignals.ContactOnlyRecord, phoneE164, fullName, normalized, nowUtc, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }

            return own.Id;
        }

        var activated = await db.IdentityMarkers.AnyAsync(m => m.Marker == IdentityMarkerNames.PhoneSharingActivation, cancellationToken);
        bool Matches(Granted g) => string.Equals(PatientNameNormalizer.Normalize(g.Patient.FullName), normalized, StringComparison.Ordinal);

        if (!activated)
        {
            // A second record is not allowed yet (the database enforces one active grant per phone).
            var sole = granted[0].Patient;
            if (sole.IsMerged)
            {
                // EDHR-002C: booking under a merged record is refused (PatientChannelAuthority); staff are told why.
                await FlagAsync(sole.Id, ReviewKinds.LegacyAmbiguous, ReviewSignals.MergedRecord, phoneE164, fullName, normalized, nowUtc, cancellationToken);
            }
            else if (sole.IdentityStatus == IdentityStatuses.Quarantined)
            {
                await FlagAsync(sole.Id, ReviewKinds.LegacyAmbiguous, ReviewSignals.QuarantinedRecord, phoneE164, fullName, normalized, nowUtc, cancellationToken);
            }
            else if (!Matches(granted[0]))
            {
                await FlagAsync(sole.Id, ReviewKinds.NameMismatch, ReviewSignals.NameMismatch, phoneE164, fullName, normalized, nowUtc, cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
            return sole.Id;
        }

        var eligible = granted.Where(g => g.Patient.IdentityStatus != IdentityStatuses.Quarantined && !g.Patient.IsMerged).ToList();
        var matches = eligible.Where(Matches).ToList();
        if (matches.Count == 1)
        {
            await AlertThresholdAsync(phoneE164, matches[0].Patient.Id, nowUtc, cancellationToken);
            return matches[0].Patient.Id;
        }

        string signal;
        if (matches.Count > 1)
        {
            // Never attach to one of several candidates. Repeats of the same ambiguity reuse the record created for it.
            var ids = matches.Select(m => m.Patient.Id).ToList();
            var earlier = await db.ReviewCases.AsNoTracking()
                .Where(c => ids.Contains(c.PatientId) && c.Kind == ReviewKinds.ProvisionalBooking
                            && c.Signal == ReviewSignals.AmbiguousName && c.PhoneE164 == phoneE164)
                .OrderBy(c => c.OpenedAtUtc).ThenBy(c => c.Id)
                .Select(c => (Guid?)c.PatientId)
                .FirstOrDefaultAsync(cancellationToken);
            if (earlier is { } reuse)
            {
                await AlertThresholdAsync(phoneE164, reuse, nowUtc, cancellationToken);
                return reuse;
            }

            signal = ReviewSignals.AmbiguousName;
        }
        else
        {
            signal = eligible.Count > 0 ? ReviewSignals.NoMatch
                : granted.Any(g => g.Patient.IsMerged) ? ReviewSignals.MergedOnly : ReviewSignals.QuarantinedOnly;
        }

        var created = await CreateAsync(phoneE164, fullName, IdentityStatuses.Provisional, nowUtc, cancellationToken);
        await FlagAsync(created.Id, ReviewKinds.ProvisionalBooking, signal, phoneE164, fullName, normalized, nowUtc, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await AlertThresholdAsync(phoneE164, created.Id, nowUtc, cancellationToken);
        return created.Id;
    }

    private async Task<Patient> CreateAsync(string phoneE164, string fullName, string status, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var anchorTaken = await db.Patients.AnyAsync(p => p.PhoneE164 == phoneE164, cancellationToken);
        var patient = new Patient(fullName, anchorTaken ? null : phoneE164, PatientRegistrationSource.Otp, null, status, nowUtc);
        db.Patients.Add(patient);
        db.ContactPoints.Add(new ContactPoint(patient.Id, phoneE164, isPrimary: true, nowUtc, staffId: null));
        db.ChannelGrants.Add(new ChannelGrant(patient.Id, phoneE164, GrantSources.Otp, nowUtc));
        await db.SaveChangesAsync(cancellationToken);
        return patient;
    }

    private Task FlagAsync(
        Guid patientId, string kind, string signal, string phoneE164, string declaredName, string normalizedName, DateTime nowUtc,
        CancellationToken cancellationToken) =>
        ReviewQueue.OpenAsync(db,
            new ReviewCase(patientId, kind, signal, ReviewQueue.RecordKey(kind, patientId, normalizedName), nowUtc, phoneE164, declaredName),
            cancellationToken);

    /// <summary>Soft threshold: one open alert per phone, escalated again on every further use above it.</summary>
    private async Task AlertThresholdAsync(string phoneE164, Guid patientId, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var open = await (
                from grant in db.ChannelGrants
                join patient in db.Patients on grant.PatientId equals patient.Id
                where grant.PhoneE164 == phoneE164 && grant.RevokedAtUtc == null && patient.IdentityStatus == IdentityStatuses.Provisional
                select patient.Id)
            .CountAsync(cancellationToken);
        if (open <= options.Value.ProvisionalAlertThreshold)
        {
            return;
        }

        await ReviewQueue.OpenAsync(db,
            new ReviewCase(patientId, ReviewKinds.PhoneThreshold, ReviewSignals.ProvisionalThreshold, ReviewQueue.ThresholdKey(phoneE164), nowUtc, phoneE164),
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }
}
