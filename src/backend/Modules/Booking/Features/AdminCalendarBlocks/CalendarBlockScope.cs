using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;

namespace DentalClinic.Modules.Booking.Features.AdminCalendarBlocks;

/// <summary>
/// The ONE resource rule for manual calendar blocks (EDHR-002A, OD-AUTH-07): an explicit <c>clinic_admin</c> grant
/// manages every doctor; a <c>doctor</c> manages only the own actively linked, ACTIVE doctor; everybody else (owner,
/// receptionist, unlinked or inactive-doctor accounts) none. The doctor id is always the server's: the request target
/// on create, the stored block's doctor on release.
/// </summary>
internal static class CalendarBlockScope
{
    /// <summary>
    /// The doctors whose blocks the caller may manage: <c>All</c>, or at most one doctor. A caller that must stay correct
    /// until its own commit holds that doctor's <see cref="ClinicScheduleLock"/> in shared mode first.
    /// </summary>
    public static async Task<Scope> ResolveAsync(StaffAccessSnapshot access, IClinicDoctorStatusReader doctors, CancellationToken cancellationToken)
    {
        if (access.HasGlobalCalendarBlockScope)
        {
            return new Scope(true, null);
        }

        return access.OwnCalendarBlockDoctorId is { } own
               && await doctors.GetDoctorStatusAsync(own, cancellationToken) == ClinicDoctorStatus.Active
            ? new Scope(false, own)
            : new Scope(false, null);
    }

    internal readonly record struct Scope(bool All, Guid? OwnDoctorId)
    {
        public bool Allows(Guid doctorId) => All || OwnDoctorId == doctorId;
    }
}
