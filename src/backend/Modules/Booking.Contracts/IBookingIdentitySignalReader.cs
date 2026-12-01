namespace DentalClinic.Modules.Booking.Contracts;

/// <summary>
/// EDHR-002B: booking facts that help staff prioritise identity review. They are signals, NOT proof that a record mixes
/// people, and nothing is attributed from them. Read-only; counts and ids only. Uses only data that exists before the
/// EDHR-002B migrations, so the dry run works on an unmigrated database.
/// </summary>
public interface IBookingIdentitySignalReader
{
    Task<IReadOnlyList<BookingIdentitySignal>> GetSignalsAsync(CancellationToken cancellationToken);
}

/// <param name="Appointments">All appointments filed under the record.</param>
/// <param name="OpenAppointments">Confirmed or checked in.</param>
/// <param name="OverlappingOpenAppointments">Two open appointments of the record overlap in time.</param>
/// <param name="OnlineBookings">Booked online with a verified phone.</param>
/// <param name="ReusedStaffBookings">Staff bookings that reused the record by phone.</param>
public sealed record BookingIdentitySignal(
    Guid PatientId, int Appointments, int OpenAppointments, bool OverlappingOpenAppointments, int OnlineBookings, int ReusedStaffBookings)
{
    /// <summary>A record worth a staff look: several or overlapping open bookings, or online and reused-staff bookings mixed.</summary>
    public bool NeedsReview => OpenAppointments > 1 || OverlappingOpenAppointments || (OnlineBookings > 0 && ReusedStaffBookings > 0);
}
