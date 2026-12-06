using System.Data.Common;

namespace DentalClinic.Modules.Patients.Contracts;

/// <summary>
/// MVP-010 (DEC-023), extended by EDHR-002B: the patient record of a staff-created booking, WITHOUT an OTP. Implemented
/// by Patients, which owns the <c>patients</c> schema. Ids and codes only in the result.
/// <list type="bullet">
/// <item>Without a selection: no record holds the phone → one is created with its contact and grant (as before); exactly
///   one holds it → reused, never renamed, no grant added; two or more → <see cref="StaffPatientOutcome.SelectionRequired"/>.</item>
/// <item>With a selection or an explicit new record: a channel grant is added only when
///   <see cref="StaffPatientRegistrationRequest.AllowPhoneSelfService"/> is set with a reason.</item>
/// <item>Before phone-sharing activation a phone never gets a second record or a second active grant.</item>
/// </list>
/// Runs INSIDE the caller's open PostgreSQL transaction, under the per-phone lock, so it commits or rolls back with the
/// booking. A reused record row stays share-locked until then.
/// </summary>
public interface IStaffPatientRegistry
{
    Task<StaffPatientRegistration> RegisterAsync(StaffPatientRegistrationRequest request, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>Whether the holder of the phone can currently manage bookings of the record online.</summary>
    Task<bool> HasActiveGrantAsync(Guid patientId, string phoneE164, CancellationToken cancellationToken);
}

/// <param name="PhoneE164">Normalized E.164 (see <see cref="PatientIdentityRules"/>).</param>
/// <param name="FullName">Trimmed name, used only when a NEW patient is created.</param>
/// <param name="StaffAccountId">The authenticated staff account (from the session, never from a request body).</param>
public sealed record StaffPatientRegistrationRequest(string PhoneE164, string FullName, Guid StaffAccountId)
{
    /// <summary>A record staff explicitly chose, or null.</summary>
    public Guid? SelectedPatientId { get; init; }

    /// <summary>Staff explicitly asked for a new record.</summary>
    public bool CreateNewPatient { get; init; }

    /// <summary>Staff saw that other records hold this phone and still want a new one.</summary>
    public bool AcknowledgeDuplicate { get; init; }

    /// <summary>Explicit action: allow the holder of this phone to manage the record's bookings online.</summary>
    public bool AllowPhoneSelfService { get; init; }

    /// <summary>Administrative reason of that action (stored by Patients only).</summary>
    public string? GrantReason { get; init; }

    /// <summary>True for the pre-EDHR request shape.</summary>
    public bool IsImplicit => SelectedPatientId is null && !CreateNewPatient;

    /// <summary>Never print PII.</summary>
    public override string ToString() => $"StaffPatientRegistrationRequest {{ StaffAccountId = {StaffAccountId} }}";
}

public enum StaffPatientOutcome
{
    /// <summary>A new record was created with the typed name.</summary>
    Created = 1,

    /// <summary>An existing record is linked and its stored name was kept.</summary>
    Reused = 2,

    // ---- refusals: nothing was written ----

    /// <summary>Several records hold the phone: staff must choose. No names are returned.</summary>
    SelectionRequired = 3,

    PatientNotFound = 4,

    DuplicateAcknowledgementRequired = 5,

    PhoneSharingNotEnabled = 6,

    RecordQuarantined = 7,

    /// <summary>EDHR-002C: the record was merged; nothing new is filed under it.</summary>
    RecordMerged = 8,
}

public sealed record StaffPatientRegistration(Guid PatientId, StaffPatientOutcome Outcome)
{
    /// <summary>A new staff grant was written.</summary>
    public bool GrantAdded { get; init; }

    public bool Succeeded => Outcome is StaffPatientOutcome.Created or StaffPatientOutcome.Reused;

    public static StaffPatientRegistration Refused(StaffPatientOutcome outcome) => new(Guid.Empty, outcome);
}

/// <summary>Patient identity input rules shared with callers that validate staff input (same rules as the OTP flow).</summary>
public static class PatientIdentityRules
{
    /// <summary>"+" then 8–15 ASCII digits, first digit not zero (DEC-012; same as the database CHECK).</summary>
    public const string E164Pattern = @"^\+[1-9][0-9]{7,14}$";

    public const int FullNameMinLength = 2;

    public const int FullNameMaxLength = 100;

    /// <summary>Administrative reasons: 1–500 characters. No medical details.</summary>
    public const int ReasonMaxLength = 500;

    public static bool IsValidReason(string? trimmed) =>
        !string.IsNullOrEmpty(trimmed) && trimmed.Length <= ReasonMaxLength
        && !trimmed.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t');
}
