using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Modules.Patients.Otp;

/// <summary>Patients' implementation of <see cref="IPatientVerification"/> (registered by <see cref="PatientsModule"/>).</summary>
/// <remarks>
/// The DbContext is resolved lazily, only when a proof is actually resolved: <see cref="IsEnabled"/> is a pure
/// configuration check and must work even when no database is configured (e.g. for the capabilities endpoint).
/// </remarks>
internal sealed class PatientVerification(IServiceProvider services, OtpPolicyProvider policies, IOtpSender sender, TimeProvider clock)
    : IPatientVerification
{
    /// <summary>Base64url of 32 bytes, no padding.</summary>
    private const int TokenLength = 43;

    public bool IsEnabled => policies.Current is not null && sender.IsConfigured;

    public async Task<VerifiedProofResult> ResolveProofAsync(string token, CancellationToken cancellationToken)
    {
        var proof = await FindAsync(token, cancellationToken);
        return proof is null || proof.IsExpired(clock.GetUtcNow().UtcDateTime) ? VerifiedProofResult.Invalid : VerifiedProofResult.Valid(proof);
    }

    public async Task<VerifiedProofResult> AuthenticateProofForReplayAsync(string token, CancellationToken cancellationToken)
    {
        var proof = await FindAsync(token, cancellationToken);
        return proof is null ? VerifiedProofResult.Invalid : VerifiedProofResult.Valid(proof);
    }

    private async Task<VerifiedProof?> FindAsync(string token, CancellationToken cancellationToken)
    {
        if (!IsEnabled || token is not { Length: TokenLength } || !token.All(IsBase64UrlChar))
        {
            return null;
        }

        var hash = OtpService.HashToken(token);
        return await services.GetRequiredService<PatientsDbContext>().VerificationProofs.AsNoTracking()
            .Where(p => p.TokenHash == hash)
            .Select(p => new VerifiedProof(p.Id, p.PatientId, p.ExpiresAtUtc))
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static bool IsBase64UrlChar(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_';
}

/// <summary>Patients' implementation of <see cref="IPatientManagementVerification"/> (MVP-009, DEC-022).</summary>
internal sealed class PatientManagementVerification(IServiceProvider services, OtpPolicyProvider policies, IOtpSender sender, TimeProvider clock)
    : IPatientManagementVerification
{
    private const int TokenLength = 43;

    public bool IsEnabled => policies.Current is not null && sender.IsConfigured;

    public async Task<Contracts.ManagementProof?> ResolveAsync(string token, string bookingReference, bool includeExpired, CancellationToken cancellationToken)
    {
        if (!IsEnabled || token is not { Length: TokenLength } || !token.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
        {
            return null;
        }

        var hash = OtpService.HashToken(token);
        var proof = await services.GetRequiredService<PatientsDbContext>().ManagementProofs.AsNoTracking()
            .Where(p => p.TokenHash == hash)
            .Select(p => new { p.Id, p.ExpiresAtUtc, p.ReferenceHash })
            .SingleOrDefaultAsync(cancellationToken);
        if (proof is null || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(proof.ReferenceHash, OtpService.HashReference(bookingReference)))
        {
            return null;
        }

        var result = new Contracts.ManagementProof(proof.Id, proof.ExpiresAtUtc);
        return includeExpired || !result.IsExpired(clock.GetUtcNow().UtcDateTime) ? result : null;
    }
}

/// <summary>
/// Patients' implementation of <see cref="IPatientContactReader"/>: Notifications at dispatch time and authorized staff
/// views. The phone is the record's CURRENT active primary contact (never the legacy anchor, never an ended number).
/// </summary>
/// <remarks>DbContext resolved lazily (see <see cref="PatientVerification"/>).</remarks>
internal sealed class PatientContactReader(IServiceProvider services) : IPatientContactReader
{
    public async Task<PatientContact?> GetContactAsync(Guid patientId, CancellationToken cancellationToken) =>
        (await GetContactsAsync([patientId], cancellationToken)).GetValueOrDefault(patientId);

    public async Task<IReadOnlyDictionary<Guid, PatientContact>> GetContactsAsync(IReadOnlyCollection<Guid> patientIds, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(patientIds.Count, IPatientContactReader.MaxIdsPerCall);
        if (patientIds.Count == 0)
        {
            return new Dictionary<Guid, PatientContact>();
        }

        var ids = patientIds.Distinct().ToArray();
        var db = services.GetRequiredService<PatientsDbContext>();
        return await db.Patients.AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .Select(p => new PatientContact(
                p.Id,
                p.FullName,
                db.ContactPoints.Where(c => c.PatientId == p.Id && c.IsPrimary && c.EndedAtUtc == null).Select(c => c.Value).FirstOrDefault(),
                p.RecordNumber))
            .ToDictionaryAsync(c => c.PatientId, cancellationToken);
    }
}
