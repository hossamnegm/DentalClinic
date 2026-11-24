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
        if (!IsEnabled || token is not { Length: TokenLength } || !token.All(IsBase64UrlChar))
        {
            return VerifiedProofResult.Invalid;
        }

        var hash = OtpService.HashToken(token);
        var now = clock.GetUtcNow().UtcDateTime;
        var db = services.GetRequiredService<PatientsDbContext>();
        var proof = await db.VerificationProofs.AsNoTracking()
            .Where(p => p.TokenHash == hash && p.ExpiresAtUtc > now)
            .Select(p => new VerifiedProof(p.Id, p.PatientId, p.ExpiresAtUtc))
            .SingleOrDefaultAsync(cancellationToken);

        return proof is null ? VerifiedProofResult.Invalid : VerifiedProofResult.Valid(proof);
    }

    private static bool IsBase64UrlChar(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_';
}

/// <summary>Patients' implementation of <see cref="IPatientContactReader"/>; used only by Notifications at dispatch time.</summary>
/// <remarks>DbContext resolved lazily (see <see cref="PatientVerification"/>).</remarks>
internal sealed class PatientContactReader(IServiceProvider services) : IPatientContactReader
{
    public Task<PatientContact?> GetContactAsync(Guid patientId, CancellationToken cancellationToken) =>
        services.GetRequiredService<PatientsDbContext>().Patients.AsNoTracking()
            .Where(p => p.Id == patientId)
            .Select(p => new PatientContact(p.Id, p.FullName, p.PhoneE164))
            .SingleOrDefaultAsync(cancellationToken);
}
