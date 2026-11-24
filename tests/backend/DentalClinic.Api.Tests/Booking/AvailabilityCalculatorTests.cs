using System.Globalization;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Clinic.Contracts;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// Pure availability rules (no database): windows, closures, duration + buffer, grid, occupancy, lead time, DST.
/// Times in test names are clinic-local wall-clock times.
/// </summary>
public sealed class AvailabilityCalculatorTests
{
    // Cairo in January is UTC+02:00 in every time zone database version, so these cases are deterministic.
    private static readonly TimeZoneInfo Cairo = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static readonly DateOnly Sunday = new(2030, 1, 6);
    private static readonly DateTimeOffset LongBefore = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero); // before every test date

    [Fact]
    public void Split_shift_slots_fit_duration_plus_buffer_inside_each_window_and_never_cross_the_break()
    {
        var schedule = Schedule(duration: 30, buffer: 10, windows: [W("09:00", "12:00"), W("17:00", "19:00")]);

        var slots = Calculate(schedule, increment: 15);

        var starts = LocalStarts(slots);
        Assert.Equal("09:00", starts.First());
        Assert.Equal("11:15", starts.Last(s => string.CompareOrdinal(s, "12:00") < 0)); // 11:15 + 40 = 11:55; 11:30 would end 12:10
        Assert.Equal("17:00", starts.First(s => string.CompareOrdinal(s, "12:00") > 0));
        Assert.Equal("18:15", starts.Last()); // 18:15 + 40 = 18:55; 18:30 would end 19:10
        Assert.DoesNotContain(starts, s => string.CompareOrdinal(s, "11:15") > 0 && string.CompareOrdinal(s, "17:00") < 0);
        Assert.All(slots, s => Assert.Equal(TimeSpan.FromMinutes(40), s.EndAtUtc - s.StartAtUtc));
    }

    [Fact]
    public void A_slot_may_end_exactly_at_the_window_end_but_not_after_it()
    {
        var schedule = Schedule(duration: 45, buffer: 15, windows: [W("10:00", "11:00")]);

        Assert.Equal(["10:00"], LocalStarts(Calculate(schedule, increment: 15)));
    }

    [Fact]
    public void Local_times_are_converted_to_utc_with_the_clinic_offset()
    {
        var slot = Assert.Single(Calculate(Schedule(duration: 30, buffer: 0, windows: [W("10:00", "10:30")]), increment: 30));

        Assert.Equal(new DateTime(2030, 1, 6, 8, 0, 0, DateTimeKind.Utc), slot.StartAtUtc);
        Assert.Equal(new DateTime(2030, 1, 6, 8, 30, 0, DateTimeKind.Utc), slot.EndAtUtc);
        Assert.Equal(DateTimeKind.Utc, slot.StartAtUtc.Kind);
        Assert.Equal(new DateTimeOffset(2030, 1, 6, 10, 0, 0, TimeSpan.FromHours(2)), slot.StartLocal);
        Assert.Equal(TimeSpan.FromHours(2), slot.StartLocal.Offset);
    }

    [Fact]
    public void Occupied_intervals_remove_overlapping_slots_and_adjacent_slots_stay_available()
    {
        var schedule = Schedule(duration: 30, buffer: 0, windows: [W("09:00", "12:00")]);
        OccupiedInterval[] occupied = [Occupied("10:00", "10:30")];

        Assert.Equal(["09:00", "09:30", "10:30", "11:00", "11:30"], LocalStarts(Calculate(schedule, increment: 30, occupied: occupied)));
        Assert.Equal(["09:00", "09:15", "09:30", "10:30", "10:45", "11:00", "11:15", "11:30"],
            LocalStarts(Calculate(schedule, increment: 15, occupied: occupied)));
    }

    [Fact]
    public void Buffer_counts_as_occupied_time_when_checking_overlap()
    {
        // 09:30 + 30 min + 15 min buffer = 10:15 overlaps an occupation starting at 10:00.
        var schedule = Schedule(duration: 30, buffer: 15, windows: [W("09:00", "12:00")]);

        var starts = LocalStarts(Calculate(schedule, increment: 15, occupied: [Occupied("10:00", "10:30")]));

        Assert.Contains("09:15", starts); // 09:15–10:00 ends exactly when the occupation starts
        Assert.DoesNotContain("09:30", starts);
        Assert.Contains("10:30", starts);
    }

    [Fact]
    public void Partial_closures_split_windows_and_the_grid_restarts_after_the_closure()
    {
        var schedule = Schedule(duration: 30, buffer: 0, windows: [W("09:00", "12:00")], closures: [W("10:10", "10:40")]);

        Assert.Equal(["09:00", "09:30", "10:40", "11:10"], LocalStarts(Calculate(schedule, increment: 30)));
    }

    [Fact]
    public void Overlapping_and_out_of_window_closures_are_merged()
    {
        var segments = AvailabilityCalculator.PermittedSegments(
            [W("09:00", "12:00"), W("14:00", "16:00")],
            [W("08:00", "09:30"), W("10:00", "11:00"), W("10:30", "11:15"), W("13:00", "14:30"), W("15:59", "18:00")]);

        Assert.Equal(
            [("09:30", "10:00"), ("11:15", "12:00"), ("14:30", "15:59")],
            segments.Select(s => (Hm(s.Start), Hm(s.End))));
    }

    [Fact]
    public void A_full_day_closure_or_a_day_without_working_hours_has_no_slots()
    {
        Assert.Empty(Calculate(Schedule(duration: 30, buffer: 0, windows: [W("09:00", "12:00")], closedAllDay: true), increment: 15));
        Assert.Empty(Calculate(Schedule(duration: 30, buffer: 0, windows: []), increment: 15));
        Assert.Empty(Calculate(Schedule(duration: 30, buffer: 0, windows: [W("09:00", "12:00")], closures: [W("08:00", "13:00")]), increment: 15));
    }

    [Fact]
    public void Same_day_past_starts_are_excluded_and_lead_time_pushes_the_first_slot_later()
    {
        var schedule = Schedule(duration: 30, buffer: 0, windows: [W("09:00", "13:00")]);
        var now = new DateTimeOffset(2030, 1, 6, 10, 5, 0, TimeSpan.FromHours(2)); // 10:05 local

        Assert.Equal("10:30", LocalStarts(Calculate(schedule, increment: 30, now: now)).First());
        Assert.Equal("11:30", LocalStarts(Calculate(schedule, increment: 30, now: now, leadTime: 60)).First());
        Assert.Empty(Calculate(schedule, increment: 30, now: now.AddHours(5)));
    }

    [Fact]
    public void A_start_exactly_at_now_is_still_offered()
    {
        var schedule = Schedule(duration: 30, buffer: 0, windows: [W("09:00", "10:00")]);
        var now = new DateTimeOffset(2030, 1, 6, 9, 30, 0, TimeSpan.FromHours(2));

        Assert.Equal(["09:30"], LocalStarts(Calculate(schedule, increment: 30, now: now)));
    }

    [Fact]
    public void Output_is_sorted_unique_and_identical_for_identical_input()
    {
        var schedule = Schedule(duration: 20, buffer: 5, windows: [W("16:00", "18:00"), W("08:00", "10:00")]);

        var first = Calculate(schedule, increment: 10);
        var second = Calculate(schedule, increment: 10);

        Assert.Equal(first, second);
        Assert.Equal(first.OrderBy(s => s.StartAtUtc), first);
        Assert.Equal(first.Count, first.Select(s => s.StartAtUtc).Distinct().Count());
    }

    // ---- Daylight saving time -------------------------------------------------------------------------------

    [Fact]
    public void Spring_forward_gap_skips_non_existent_starts_and_intervals_crossing_the_change()
    {
        // Europe/Berlin, Sunday 2026-03-29: 02:00 CET jumps to 03:00 CEST (UTC+1 -> UTC+2).
        var schedule = Schedule(duration: 30, buffer: 0, windows: [W("00:30", "05:00")], date: new DateOnly(2026, 3, 29));

        var slots = Calculate(schedule, increment: 15, timeZone: Berlin, now: LongBefore);
        var starts = LocalStarts(slots);

        Assert.DoesNotContain(starts, s => s.StartsWith("02:", StringComparison.Ordinal)); // 02:00–02:59 do not exist
        Assert.DoesNotContain("01:45", starts); // 01:45 CET + 30 min crosses the change
        Assert.Contains("01:30", starts);       // ends exactly at the change: allowed
        Assert.Contains("03:00", starts);
        Assert.All(slots, s => Assert.Equal(TimeSpan.FromMinutes(30), s.EndAtUtc - s.StartAtUtc));

        var beforeGap = slots.Single(s => s.StartLocal.ToString("HH:mm", CultureInfo.InvariantCulture) == "01:30");
        Assert.Equal(TimeSpan.FromHours(1), beforeGap.StartLocal.Offset);
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 3, 0, 0, TimeSpan.FromHours(2)), beforeGap.EndLocal); // real wall-clock end

        var afterGap = slots.Single(s => s.StartLocal.ToString("HH:mm", CultureInfo.InvariantCulture) == "03:00");
        Assert.Equal(TimeSpan.FromHours(2), afterGap.StartLocal.Offset);
        Assert.Equal(new DateTime(2026, 3, 29, 1, 0, 0, DateTimeKind.Utc), afterGap.StartAtUtc);
        Assert.Equal(beforeGap.EndAtUtc, afterGap.StartAtUtc); // adjacent across the gap, no hole and no overlap
    }

    [Fact]
    public void Fall_back_overlap_skips_ambiguous_starts()
    {
        // Europe/Berlin, Sunday 2026-10-25: 03:00 CEST goes back to 02:00 CET, so 02:00–02:59 happen twice.
        var schedule = Schedule(duration: 30, buffer: 0, windows: [W("01:00", "04:00")], date: new DateOnly(2026, 10, 25));

        var slots = Calculate(schedule, increment: 30, timeZone: Berlin, now: LongBefore);

        Assert.Equal(["01:00", "01:30", "03:00", "03:30"], LocalStarts(slots));
        Assert.Equal(TimeSpan.FromHours(2), slots[0].StartLocal.Offset);
        Assert.Equal(TimeSpan.FromHours(1), slots[^1].StartLocal.Offset);
        Assert.Equal(slots.Count, slots.Select(s => s.StartAtUtc).Distinct().Count());
    }

    [Fact]
    public void Fall_back_in_another_zone_with_a_different_transition_hour()
    {
        // America/New_York, Sunday 2026-11-01: 02:00 EDT goes back to 01:00 EST, so 01:00–01:59 happen twice.
        var schedule = Schedule(duration: 60, buffer: 0, windows: [W("00:00", "04:00")], date: new DateOnly(2026, 11, 1));

        var slots = Calculate(schedule, increment: 60, timeZone: NewYork, now: LongBefore);

        // 00:00 EDT + 60 min ends exactly at the first 01:00 (still EDT): allowed. 01:00 is ambiguous: skipped.
        Assert.Equal(["00:00", "02:00", "03:00"], LocalStarts(slots));
        Assert.Equal(new DateTime(2026, 11, 1, 4, 0, 0, DateTimeKind.Utc), slots[0].StartAtUtc);
        Assert.Equal(new DateTime(2026, 11, 1, 7, 0, 0, DateTimeKind.Utc), slots[1].StartAtUtc);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static IReadOnlyList<AvailableSlot> Calculate(
        DoctorDaySchedule schedule,
        int increment,
        TimeZoneInfo? timeZone = null,
        DateTimeOffset? now = null,
        int leadTime = 0,
        IReadOnlyCollection<OccupiedInterval>? occupied = null) =>
        AvailabilityCalculator.Calculate(
            schedule,
            new AvailabilityPolicy(timeZone ?? Cairo, increment, leadTime, MaximumDaysAhead: 30),
            occupied ?? [],
            now ?? LongBefore);

    private static DoctorDaySchedule Schedule(
        int duration,
        int buffer,
        LocalTimeWindow[] windows,
        LocalTimeWindow[]? closures = null,
        bool closedAllDay = false,
        DateOnly? date = null) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), date ?? Sunday, duration, buffer, windows, closedAllDay, closures ?? []);

    private static LocalTimeWindow W(string start, string end) =>
        new(TimeOnly.Parse(start, CultureInfo.InvariantCulture), TimeOnly.Parse(end, CultureInfo.InvariantCulture));

    /// <summary>Occupied interval given as Cairo-local wall-clock times on <see cref="Sunday"/> (UTC+2).</summary>
    private static OccupiedInterval Occupied(string start, string end) =>
        new(CairoSundayUtc(start), CairoSundayUtc(end));

    private static DateTime CairoSundayUtc(string localTime) =>
        Sunday.ToDateTime(TimeOnly.Parse(localTime, CultureInfo.InvariantCulture), DateTimeKind.Utc).AddHours(-2);

    private static List<string> LocalStarts(IEnumerable<AvailableSlot> slots) =>
        [.. slots.Select(s => s.StartLocal.ToString("HH:mm", CultureInfo.InvariantCulture))];

    private static string Hm(TimeSpan value) => value.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
}
