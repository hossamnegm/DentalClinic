using System.Security.Cryptography;
using System.Text;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Patients.Identity;

/// <summary>Opens review cases, deduplicated while open. Callers hold the lock that serializes the key.</summary>
internal static class ReviewQueue
{
    /// <summary>Adds the case, or records another occurrence of the same open one. The caller saves.</summary>
    public static async Task OpenAsync(PatientsDbContext db, ReviewCase candidate, CancellationToken cancellationToken)
    {
        var key = candidate.DedupeKey;
        // Row-locked: a staff resolution committing meanwhile is seen (then a new case is opened) instead of racing.
        var open = db.ReviewCases.Local.FirstOrDefault(c => c.DedupeKey == key && c.Status == ReviewStatuses.Open)
                   ?? await db.ReviewCases
                       .FromSql($"SELECT * FROM patients.review_cases WHERE dedupe_key = {key} AND status = 'open' FOR UPDATE")
                       .SingleOrDefaultAsync(cancellationToken);
        if (open is null)
        {
            db.ReviewCases.Add(candidate);
        }
        else
        {
            open.SeenAgain(candidate.PatientId, candidate.LastSeenAtUtc);
        }
    }

    /// <summary>One open case per (kind, record, normalized declared name).</summary>
    public static string RecordKey(string kind, Guid patientId, string normalizedName = "") =>
        $"{kind}:{patientId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedName)))[..16]}";

    /// <summary>One open threshold alert per phone.</summary>
    public static string ThresholdKey(string phoneE164) => $"{ReviewKinds.PhoneThreshold}:{phoneE164}";
}
