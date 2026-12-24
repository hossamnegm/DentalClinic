namespace DentalClinic.Modules.IdentityAccess.Contracts;

/// <summary>
/// The fixed, code-defined staff roles (EDHR-002A, OD-AUTH-01). An account holds zero or more active roles; its
/// permissions are the union of the roles' explicit grants. No wildcard, no inheritance. <c>owner</c> is not clinical.
/// </summary>
public static class StaffRoles
{
    /// <summary>Compatibility role (OD-AUTH-02): exactly the pre-EDHR admin capabilities. Every pre-existing account has it.</summary>
    public const string ClinicAdmin = "clinic_admin";

    public const string Owner = "owner";

    public const string Receptionist = "receptionist";

    public const string Doctor = "doctor";

    public static readonly IReadOnlyList<string> All = [ClinicAdmin, Owner, Receptionist, Doctor];

    public static bool IsKnown(string? role) => role is ClinicAdmin or Owner or Receptionist or Doctor;
}

/// <summary>
/// Operational permissions enforced on today's <c>/api/admin</c> endpoints (EDHR-002A). Names of the future EDHR
/// permissions (patients.*, clinical.*, …) are reserved in docs/edhr/ROLES_AND_PERMISSIONS.md; none is granted or
/// enforced before its slice ships.
/// </summary>
public static class StaffPermissions
{
    /// <summary>List/read appointments (with patient contact), calendar blocks, reschedule context.</summary>
    public const string AppointmentsRead = "appointments.read";

    /// <summary>Book, reschedule, cancel, check-in, no-show (and their previews).</summary>
    public const string AppointmentsManage = "appointments.manage";

    /// <summary>Start and complete an appointment. Operational only: never clinical encounter finalization.</summary>
    public const string AppointmentsProgress = "appointments.progress";

    /// <summary>Create/release manual calendar blocks. Scope: all doctors (clinic_admin) or the own linked active doctor (doctor).</summary>
    public const string CalendarBlocksManage = "calendar.blocks.manage";

    /// <summary>Doctors, services, working hours and closures.</summary>
    public const string ClinicConfigure = "clinic.configure";

    /// <summary>Booking settings (grid, lead time, horizon).</summary>
    public const string BookingConfigure = "booking.configure";

    public const string ReportsRead = "reports.read";

    /// <summary>Account administration. Exercised only through the owner-run offline CLI (OD-AUTH-04); no HTTP endpoint.</summary>
    public const string AccountsManage = "accounts.manage";

    public const string AuditRead = "audit.read";

    // EDHR-002B (OD-AUTH-09). Operational and nonclinical: none of these is a clinical permission.

    /// <summary>Limited phone lookup and the minimum nonclinical record fields. Not a patient directory.</summary>
    public const string PatientsRead = "patients.read";

    /// <summary>Grant, revoke and change the phone that may self-manage a record's bookings.</summary>
    public const string PatientsChannelManage = "patients.channel.manage";

    /// <summary>Administrative name correction, quarantine and the review queue (002B). Never in-person confirmation.</summary>
    public const string PatientsIdentityVerify = "patients.identity.verify";

    /// <summary>Record whom a visit is actually for.</summary>
    public const string AppointmentsSubjectAssign = "appointments.subject.assign";

    // EDHR-002C (OD-AUTH-05, owner-approved in Issue #44/#47). Nonclinical: none of these is a clinical permission.

    /// <summary>Standalone registration, demographic edits, contacts and nonclinical relationships, revision history.</summary>
    public const string PatientsWrite = "patients.write";

    /// <summary>Archive and reactivate a record (never deletes, cancels or revokes anything).</summary>
    public const string PatientsArchive = "patients.archive";

    /// <summary>Controlled merge and reversal of two records (doctor only).</summary>
    public const string PatientsMerge = "patients.merge";

    // EDHR-002C-V (OD-VER-01, OD-VER-T1, DEC-034). Nonclinical; never inherited from patients.identity.verify.

    /// <summary>
    /// In-person patient confirmation: confirm, confirmed correction, revocation and identity-mismatch rejection; also
    /// required for the 002B name correction and quarantine of a confirmed record. Doctor and clinic_admin only.
    /// </summary>
    public const string PatientsIdentityAttest = "patients.identity.attest";

    public static readonly IReadOnlyList<string> All =
    [
        AppointmentsRead, AppointmentsManage, AppointmentsProgress, CalendarBlocksManage, ClinicConfigure, BookingConfigure,
        ReportsRead, AccountsManage, AuditRead, PatientsRead, PatientsChannelManage, PatientsIdentityVerify, AppointmentsSubjectAssign,
        PatientsWrite, PatientsArchive, PatientsMerge, PatientsIdentityAttest,
    ];
}

/// <summary>How an <c>/api/admin</c> endpoint is protected. Every admin endpoint declares exactly one.</summary>
public enum StaffEndpointAccessKind
{
    /// <summary>Explicit anonymous exception (CSRF token, login). Still HTTPS + same-origin + antiforgery protected.</summary>
    Anonymous = 1,

    /// <summary>Any valid staff session with at least one role, no business permission (me, logout).</summary>
    AuthenticatedSession = 2,

    /// <summary>A valid staff session whose CURRENT server-side roles grant <see cref="StaffEndpointAccess.Permission"/>.</summary>
    Permission = 3,
}

/// <summary>
/// Endpoint metadata declaring the access rule of one <c>/api/admin</c> endpoint. The host refuses to start when an
/// admin endpoint has none (or more than one), and the authorization handler denies an endpoint without it.
/// </summary>
public sealed record StaffEndpointAccess(StaffEndpointAccessKind Kind, string? Permission)
{
    public static StaffEndpointAccess Require(string permission) =>
        StaffPermissions.All.Contains(permission)
            ? new StaffEndpointAccess(StaffEndpointAccessKind.Permission, permission)
            : throw new ArgumentException($"Unknown staff permission '{permission}'.", nameof(permission));

    public static StaffEndpointAccess Session() => new(StaffEndpointAccessKind.AuthenticatedSession, null);

    public static StaffEndpointAccess Anonymous() => new(StaffEndpointAccessKind.Anonymous, null);
}

/// <summary>
/// The access of the signed-in staff member for THIS request, loaded from the database by the session validator (never
/// from cookie claims or the client). <see cref="LinkedDoctorId"/> is the account's active doctor link, if any; whether
/// that doctor is still active is checked by the consumer through the Clinic contract.
/// </summary>
public sealed record StaffAccessSnapshot(
    Guid StaffAccountId,
    Guid SessionId,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    Guid? LinkedDoctorId)
{
    public bool Has(string permission) => Permissions.Contains(permission, StringComparer.Ordinal);

    public bool HasRole(string role) => Roles.Contains(role, StringComparer.Ordinal);

    /// <summary>
    /// OD-AUTH-07: only an explicit <c>clinic_admin</c> grant manages every doctor's blocks. Owner or receptionist roles
    /// never widen it; a doctor without clinic_admin is limited to the own linked active doctor.
    /// </summary>
    public bool HasGlobalCalendarBlockScope => HasRole(StaffRoles.ClinicAdmin) && Has(StaffPermissions.CalendarBlocksManage);

    /// <summary>The doctor whose blocks a doctor-role account may manage (link only; doctor activity is checked separately).</summary>
    public Guid? OwnCalendarBlockDoctorId =>
        HasRole(StaffRoles.Doctor) && Has(StaffPermissions.CalendarBlocksManage) ? LinkedDoctorId : null;

    /// <summary>Key under which the session validator stores the snapshot in <c>HttpContext.Items</c>.</summary>
    public static readonly object ItemsKey = typeof(StaffAccessSnapshot);

    public static StaffAccessSnapshot? From(IDictionary<object, object?> items) =>
        items.TryGetValue(ItemsKey, out var value) ? value as StaffAccessSnapshot : null;
}
