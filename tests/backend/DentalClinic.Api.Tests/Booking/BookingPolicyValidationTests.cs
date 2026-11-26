using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// MVP-012: the persisted policy row is validated on every read. A missing row, an unknown or non-IANA zone, or a value
/// outside the technical bounds makes the policy "not configured" (fail closed). There is no configuration fallback.
/// </summary>
public sealed class BookingPolicyValidationTests
{
    [Fact]
    public void The_owner_approved_baseline_row_produces_the_policy()
    {
        var result = BookingPolicyStore.Validate(Row());

        Assert.True(result.IsConfigured, string.Join("; ", result.Errors));
        Assert.Equal("Africa/Cairo", result.Policy!.TimeZone.Id);
        Assert.Equal(15, result.Policy.SlotIncrementMinutes);
        Assert.Equal(60, result.Policy.MinimumLeadTimeMinutes);
        Assert.Equal(30, result.Policy.MaximumDaysAhead);
    }

    [Fact]
    public void A_missing_row_is_not_configured()
    {
        var result = BookingPolicyStore.Validate(null);

        Assert.False(result.IsConfigured);
        Assert.Contains("no policy row", Assert.Single(result.Errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("Egypt Standard Time")] // Windows id: rejected, the value must be portable IANA
    [InlineData("africa/cairo")]        // wrong case is not the canonical IANA id
    public void Missing_unknown_or_non_IANA_time_zones_are_rejected(string timeZoneId)
    {
        var result = BookingPolicyStore.Validate(Row(zone: timeZoneId));

        Assert.False(result.IsConfigured);
        Assert.Contains("time_zone_id", Assert.Single(result.Errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("slot_increment_minutes", 4, 60, 30)]
    [InlineData("slot_increment_minutes", 241, 60, 30)]
    [InlineData("minimum_lead_time_minutes", 15, -1, 30)]
    [InlineData("minimum_lead_time_minutes", 15, 10081, 30)]
    [InlineData("maximum_days_ahead", 15, 60, -1)]
    [InlineData("maximum_days_ahead", 15, 60, 91)]
    public void Out_of_bounds_values_are_rejected(string column, int slot, int lead, int days)
    {
        var result = BookingPolicyStore.Validate(Row(slot: slot, lead: lead, days: days));

        Assert.False(result.IsConfigured);
        Assert.Contains(column, Assert.Single(result.Errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(5, 0, 0)]
    [InlineData(240, 10080, 90)]
    public void Boundary_values_are_accepted(int slot, int lead, int days) =>
        Assert.True(BookingPolicyStore.Validate(Row(slot: slot, lead: lead, days: days)).IsConfigured);

    [Fact]
    public void Leftover_Booking_Availability_settings_are_detected_and_empty_ones_ignored()
    {
        Assert.Empty(new LegacyAvailabilitySettings { TimeZoneId = "", SlotIncrementMinutes = "  " }.PresentKeys());
        Assert.Equal(
            ["Booking:Availability:TimeZoneId", "Booking:Availability:MaximumDaysAhead"],
            new LegacyAvailabilitySettings { TimeZoneId = "Africa/Cairo", MaximumDaysAhead = "30" }.PresentKeys());
    }

    private static BookingPolicySettings Row(string zone = "Africa/Cairo", int slot = 15, int lead = 60, int days = 30) =>
        new(zone, slot, lead, days, 1, DateTime.UtcNow, null);
}
