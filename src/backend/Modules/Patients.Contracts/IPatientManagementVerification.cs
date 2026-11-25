namespace DentalClinic.Modules.Patients.Contracts;

/// <summary>
/// MVP-009 (DEC-022): resolves a booking-MANAGEMENT token issued by <c>POST /api/otp/verify-management</c>. Distinct
/// from <see cref="IPatientVerification"/>: a booking-creation token is never a management token and vice versa.
/// Implemented by Patients; ids only.
/// </summary>
public interface IPatientManagementVerification
{
    /// <summary>Same fail-closed rule as <see cref="IPatientVerification.IsEnabled"/>.</summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Valid only when the token is authentic AND was issued for <paramref name="bookingReference"/> (case-insensitive,
    /// trimmed). An expired proof is returned only when <paramref name="includeExpired"/> is true, and then may be used
    /// ONLY to replay an already committed result; check <see cref="ManagementProof.IsExpired"/>.
    /// </summary>
    Task<ManagementProof?> ResolveAsync(string token, string bookingReference, bool includeExpired, CancellationToken cancellationToken);
}

/// <summary>
/// A phone verified for managing one booking reference. <see cref="PatientId"/> is the patient that already owned the
/// phone when it was verified, or null (then the proof matches no booking).
/// </summary>
public sealed record ManagementProof(Guid ProofId, Guid? PatientId, DateTime ExpiresAtUtc)
{
    public bool IsExpired(DateTime nowUtc) => ExpiresAtUtc <= nowUtc;
}
