using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Contracts;

namespace DentalClinic.Modules.Booking.Features;

/// <summary><see cref="IBookingPolicyReader"/> over <see cref="BookingPolicyStore"/>: the same validation every consumer uses.</summary>
internal sealed class BookingPolicyReader(BookingPolicyStore store) : IBookingPolicyReader
{
    public async Task<BookingPolicyView?> GetAsync(CancellationToken cancellationToken)
    {
        var row = await store.ReadAsync(cancellationToken);
        return BookingPolicyStore.Validate(row).Policy is { } policy
            ? new BookingPolicyView(row!.TimeZoneId, policy.SlotIncrementMinutes, policy.MinimumLeadTimeMinutes, policy.MaximumDaysAhead, row.Version)
            : null;
    }
}
