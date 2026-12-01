using System.Data.Common;

namespace DentalClinic.Modules.Patients.Contracts;

/// <summary>
/// EDHR-002B: whether a verified proof may act on a booking record, decided by channel grants. The proof's phone needs a
/// grant for that record that already existed when the proof was created and is not revoked now. Proof authenticity,
/// expiry and the management reference binding are checked separately.
/// </summary>
public interface IPatientChannelAuthority
{
    /// <summary>
    /// For a new booking, INSIDE the booking transaction: the grant row stays share-locked until it ends, so a
    /// revocation cannot commit in between. After phone-sharing activation a quarantined record is refused; the record
    /// row is share-locked too (before the grant), so a quarantine cannot commit in between either.
    /// </summary>
    Task<bool> MayBookAsync(Guid verificationProofId, Guid patientId, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// For lookup (<paramref name="transaction"/> null), or for cancellation inside its transaction (share-locked).
    /// <paramref name="bookingPatientId"/> is the immutable record the booking was filed under; neither a visit subject
    /// nor anything else widens or narrows it.
    /// </summary>
    Task<bool> MayManageAsync(Guid managementProofId, Guid bookingPatientId, DbTransaction? transaction, CancellationToken cancellationToken);
}

/// <summary>EDHR-002B: validates a record that another module is about to reference operationally.</summary>
public interface IPatientRecordGuard
{
    /// <summary>
    /// True when the record exists and is not quarantined; it is then share-locked until the caller's transaction ends.
    /// Says nothing about identity verification and never unlocks clinical use.
    /// </summary>
    Task<bool> LockUsableRecordAsync(Guid patientId, DbTransaction transaction, CancellationToken cancellationToken);
}
