using System.Data.Common;

namespace DentalClinic.Modules.Patients.Contracts;

/// <summary>
/// MVP-010 (DEC-023): staff registration of the patient of a staff-created booking, WITHOUT an OTP. Implemented by
/// Patients, which owns <c>patients.patients</c>. Ids only in the result.
/// <list type="bullet">
/// <item>An existing patient with the phone is REUSED and never renamed (the typed name is ignored for that patient).</item>
/// <item>A new phone creates a patient with the typed name, attributed to staff entry (it is NOT marked as verified by
///   OTP and records the staff account).</item>
/// <item>Race-safe: concurrent staff registrations and OTP verifications of one phone produce one patient row.</item>
/// </list>
/// The registration runs INSIDE the caller's open PostgreSQL transaction (<paramref name="transaction"/>, same
/// database and connection pool), so it commits or rolls back together with the booking: a booking that fails for any
/// reason leaves no new patient behind. The reused patient row is share-locked until that transaction ends, so the
/// stored name reported to staff cannot change underneath the booking.
/// </summary>
public interface IStaffPatientRegistry
{
    Task<StaffPatientRegistration> RegisterAsync(StaffPatientRegistrationRequest request, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <param name="PhoneE164">Normalized E.164 (see <see cref="PatientIdentityRules"/>).</param>
/// <param name="FullName">Trimmed name, used only when a NEW patient is created.</param>
/// <param name="StaffAccountId">The authenticated staff account (from the session, never from a request body).</param>
public sealed record StaffPatientRegistrationRequest(string PhoneE164, string FullName, Guid StaffAccountId)
{
    /// <summary>Never print PII.</summary>
    public override string ToString() => $"StaffPatientRegistrationRequest {{ StaffAccountId = {StaffAccountId} }}";
}

public enum StaffPatientOutcome
{
    /// <summary>No patient had this phone: one was created with the typed name.</summary>
    Created = 1,

    /// <summary>An existing patient has this phone: it is linked and its stored name was kept.</summary>
    Reused = 2,
}

public sealed record StaffPatientRegistration(Guid PatientId, StaffPatientOutcome Outcome);

/// <summary>Patient identity input rules shared with callers that validate staff input (same rules as the OTP flow).</summary>
public static class PatientIdentityRules
{
    /// <summary>"+" then 8–15 ASCII digits, first digit not zero (DEC-012; same as the database CHECK).</summary>
    public const string E164Pattern = @"^\+[1-9][0-9]{7,14}$";

    public const int FullNameMinLength = 2;

    public const int FullNameMaxLength = 100;
}
