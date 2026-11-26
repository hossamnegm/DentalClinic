namespace DentalClinic.Modules.Booking.Contracts;

/// <summary>
/// Read-only, Booking-owned view of the global booking policy (<c>booking.booking_policy</c>, MVP-012, DEC-024). Used by
/// the Clinic provisioning command (MVP-013) to validate, never to change, the policy it relies on. It reads the row
/// fresh on every call, without the policy lock, so it is a preview like availability.
/// </summary>
public interface IBookingPolicyReader
{
    /// <summary>The valid policy, or null when the row is missing or invalid or the database cannot be reached (fail closed).</summary>
    Task<BookingPolicyView?> GetAsync(CancellationToken cancellationToken);
}

/// <summary>A valid persisted policy: IANA zone, start grid, minimum notice (minutes) and horizon (days), plus its version.</summary>
public sealed record BookingPolicyView(string TimeZoneId, int SlotIncrementMinutes, int MinimumLeadTimeMinutes, int MaximumDaysAhead, int Version);
