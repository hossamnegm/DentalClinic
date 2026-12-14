using System.Security.Cryptography;
using System.Text;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Patients.Identity;

/// <summary>Opens review cases, deduplicated while open.</summary>
internal static class ReviewQueue
{
    private const string LockPrefix = "patients.review:";

    /// <summary>
    /// Adds the case, or records another occurrence of the same open one. Needs the caller's transaction; the caller
    /// saves.
    /// </summary>
    public static async Task<ReviewCase> OpenAsync(PatientsDbContext db, ReviewCase candidate, CancellationToken cancellationToken)
    {
        var open = await FindOpenAsync(db, candidate.DedupeKey, cancellationToken);
        if (open is null)
        {
            db.ReviewCases.Add(candidate);
            return candidate;
        }

        open.SeenAgain(candidate.PatientId, candidate.LastSeenAtUtc);
        return open;
    }

    /// <summary>
    /// The open case of the key (row-locked), or null. The key stays serialized until commit, so a later
    /// <see cref="OpenAsync"/> in the same transaction records the occurrence on this case, or adds the candidate.
    /// </summary>
    public static async Task<ReviewCase?> FindOpenAsync(PatientsDbContext db, string key, CancellationToken cancellationToken)
    {
        // Serialized per key until commit. A phone lock is not enough: one record can hold two phones, so two first
        // occurrences of the same case could otherwise both insert it. Always the last advisory lock taken.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({LockPrefix + key}, 0))", cancellationToken);
        // Row-locked: a staff resolution committing meanwhile is seen (then a new case is opened) instead of racing.
        return db.ReviewCases.Local.FirstOrDefault(c => c.DedupeKey == key && c.Status == ReviewStatuses.Open)
               ?? await db.ReviewCases
                   .FromSql($"SELECT * FROM patients.review_cases WHERE dedupe_key = {key} AND status = 'open' FOR UPDATE")
                   .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>One open case per (kind, record, normalized declared name).</summary>
    public static string RecordKey(string kind, Guid patientId, string normalizedName = "") =>
        $"{kind}:{patientId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedName)))[..16]}";

    /// <summary>One open threshold alert per phone.</summary>
    public static string ThresholdKey(string phoneE164) => $"{ReviewKinds.PhoneThreshold}:{phoneE164}";
}
