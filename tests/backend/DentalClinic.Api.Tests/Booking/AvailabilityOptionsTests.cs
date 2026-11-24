using DentalClinic.Modules.Booking.Availability;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// Availability policy values are unapproved business decisions: they must be configured explicitly and within
/// bounds, otherwise availability is "not configured" (fail closed). There are no built-in defaults.
/// </summary>
public sealed class AvailabilityOptionsTests
{
    [Fact]
    public void Complete_in_bounds_configuration_produces_a_policy()
    {
        var result = AvailabilityPolicyProvider.Validate(Valid());

        Assert.True(result.IsConfigured, string.Join("; ", result.Errors));
        Assert.Equal("Africa/Cairo", result.Policy!.TimeZone.Id);
        Assert.Equal(15, result.Policy.SlotIncrementMinutes);
        Assert.Equal(60, result.Policy.MinimumLeadTimeMinutes);
        Assert.Equal(30, result.Policy.MaximumDaysAhead);
    }

    [Fact]
    public void Empty_configuration_is_not_configured_and_names_every_missing_key()
    {
        var result = AvailabilityPolicyProvider.Validate(new AvailabilityOptions());

        Assert.False(result.IsConfigured);
        Assert.Null(result.Policy);
        Assert.Equal(4, result.Errors.Count);
        Assert.Contains(result.Errors, e => e.Contains("Booking:Availability:TimeZoneId is not set", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("SlotIncrementMinutes is not set", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("MinimumLeadTimeMinutes is not set", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("MaximumDaysAhead is not set", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("Egypt Standard Time")] // Windows id: rejected, the setting must be portable IANA
    [InlineData("africa/cairo")]        // wrong case is not the canonical IANA id
    public void Missing_unknown_or_non_IANA_time_zones_are_rejected(string timeZoneId)
    {
        var options = Valid();
        options.TimeZoneId = timeZoneId;

        var result = AvailabilityPolicyProvider.Validate(options);

        Assert.False(result.IsConfigured);
        Assert.Single(result.Errors);
        Assert.Contains("TimeZoneId", result.Errors[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(AvailabilityOptions.SlotIncrementMinutes), 4)]
    [InlineData(nameof(AvailabilityOptions.SlotIncrementMinutes), 0)]
    [InlineData(nameof(AvailabilityOptions.SlotIncrementMinutes), 241)]
    [InlineData(nameof(AvailabilityOptions.MinimumLeadTimeMinutes), -1)]
    [InlineData(nameof(AvailabilityOptions.MinimumLeadTimeMinutes), 10081)]
    [InlineData(nameof(AvailabilityOptions.MaximumDaysAhead), -1)]
    [InlineData(nameof(AvailabilityOptions.MaximumDaysAhead), 91)]
    public void Out_of_bounds_values_are_rejected(string setting, int value)
    {
        var options = Valid();
        typeof(AvailabilityOptions).GetProperty(setting)!.SetValue(options, value);

        var result = AvailabilityPolicyProvider.Validate(options);

        Assert.False(result.IsConfigured);
        Assert.Contains(setting, Assert.Single(result.Errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(5, 0, 0)]
    [InlineData(240, 10080, 90)]
    public void Boundary_values_are_accepted(int increment, int leadTime, int daysAhead)
    {
        var options = Valid();
        options.SlotIncrementMinutes = increment;
        options.MinimumLeadTimeMinutes = leadTime;
        options.MaximumDaysAhead = daysAhead;

        Assert.True(AvailabilityPolicyProvider.Validate(options).IsConfigured);
    }

    private static AvailabilityOptions Valid() => new()
    {
        TimeZoneId = "Africa/Cairo",
        SlotIncrementMinutes = 15,
        MinimumLeadTimeMinutes = 60,
        MaximumDaysAhead = 30,
    };
}
