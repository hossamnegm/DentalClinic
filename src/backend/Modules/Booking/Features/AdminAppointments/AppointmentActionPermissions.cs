using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.IdentityAccess.Contracts;

namespace DentalClinic.Modules.Booking.Features.AdminAppointments;

/// <summary>
/// EDHR-002A: the ONE mapping from an appointment target state to the permission it needs. Start and complete are
/// operational progress (never clinical finalization); check-in, no-show and cancellation need
/// <c>appointments.manage</c>. Used by the command endpoint, the transaction revalidation and <c>allowedActions</c>.
/// </summary>
internal static class AppointmentActionPermissions
{
    public static string For(AppointmentStatus target) =>
        target is AppointmentStatus.InProgress or AppointmentStatus.Completed
            ? StaffPermissions.AppointmentsProgress
            : StaffPermissions.AppointmentsManage;
}
