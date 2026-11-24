using DentalClinic.Modules.Clinic.Contracts;

namespace DentalClinic.Modules.Booking.Availability;

/// <summary>An occupied UTC interval [Start, End) of the doctor's calendar (appointment or block).</summary>
internal readonly record struct OccupiedInterval(DateTime StartUtc, DateTime EndUtc);

/// <summary>
/// A bookable candidate. [<see cref="StartAtUtc"/>, <see cref="EndAtUtc"/>) is the whole occupied interval:
/// service duration plus buffer. The local values carry the clinic offset in force at that instant.
/// </summary>
internal sealed record AvailableSlot(DateTime StartAtUtc, DateTime EndAtUtc, DateTimeOffset StartLocal, DateTimeOffset EndLocal);

/// <summary>
/// Pure availability computation for one doctor, one service and one clinic-local date. No I/O, no clock:
/// everything is passed in, so the rules are unit-testable (including DST) and deterministic.
/// </summary>
/// <remarks>
/// Rules, in order:
/// <list type="number">
/// <item>A full-day closure leaves no slots.</item>
/// <item>Permitted segments = each weekly working window minus every partial closure of that date
///   (all half-open, clinic-local wall clock).</item>
/// <item>Candidate starts begin at each segment's start and advance by the configured increment. The whole
///   occupied interval (duration + buffer) must end within the <b>same</b> segment.</item>
/// <item>DST: a candidate is skipped when its local start does not exist (spring-forward gap) or occurs twice
///   (fall-back overlap), or when a UTC offset change happens inside its occupied interval. This never offers
///   an instant whose wall-clock meaning is unclear.</item>
/// <item>Starts earlier than <c>now + minimum lead time</c> are excluded (past instants are always excluded).</item>
/// <item>A candidate overlapping any active occupied interval is excluded. Intervals are half-open, so a slot
///   may start exactly when an occupation ends.</item>
/// </list>
/// Slots are returned sorted by start, without duplicates. Nothing is persisted.
/// </remarks>
internal static class AvailabilityCalculator
{
    public static IReadOnlyList<AvailableSlot> Calculate(
        DoctorDaySchedule schedule,
        AvailabilityPolicy policy,
        IReadOnlyCollection<OccupiedInterval> occupied,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(occupied);

        if (schedule.ClosedAllDay || schedule.DurationMinutes <= 0 || schedule.BufferMinutes < 0)
        {
            return [];
        }

        var timeZone = policy.TimeZone;
        var occupiedSpan = TimeSpan.FromMinutes(schedule.DurationMinutes + schedule.BufferMinutes);
        var increment = TimeSpan.FromMinutes(policy.SlotIncrementMinutes);
        var earliestStartUtc = now.UtcDateTime.AddMinutes(policy.MinimumLeadTimeMinutes);
        var dayStart = schedule.LocalDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        var slots = new SortedDictionary<DateTime, AvailableSlot>();
        foreach (var (segmentStart, segmentEnd) in PermittedSegments(schedule.WorkingWindows, schedule.Closures))
        {
            for (var offsetInDay = segmentStart; offsetInDay + occupiedSpan <= segmentEnd; offsetInDay += increment)
            {
                var localStart = dayStart + offsetInDay;
                if (timeZone.IsInvalidTime(localStart) || timeZone.IsAmbiguousTime(localStart))
                {
                    continue; // DST gap or overlap: the wall-clock start is not a single real instant.
                }

                var utcOffset = timeZone.GetUtcOffset(localStart);
                var startUtc = DateTime.SpecifyKind(localStart - utcOffset, DateTimeKind.Utc);
                var endUtc = startUtc + occupiedSpan;
                if (timeZone.GetUtcOffset(endUtc.AddTicks(-1)) != utcOffset)
                {
                    continue; // An offset change inside the interval would make its wall-clock length differ.
                }

                if (startUtc < earliestStartUtc || Overlaps(startUtc, endUtc, occupied))
                {
                    continue;
                }

                // The end is converted from UTC so that an interval ending exactly at a transition shows the
                // real wall-clock end (e.g. 03:00+02:00 rather than the non-existent 02:00+01:00).
                slots.TryAdd(startUtc, new AvailableSlot(
                    startUtc,
                    endUtc,
                    new DateTimeOffset(localStart, utcOffset),
                    TimeZoneInfo.ConvertTime(new DateTimeOffset(endUtc, TimeSpan.Zero), timeZone)));
            }
        }

        return [.. slots.Values];
    }

    /// <summary>
    /// Working windows minus closures, as offsets from local midnight. Result is sorted and non-empty segments only.
    /// </summary>
    internal static IReadOnlyList<(TimeSpan Start, TimeSpan End)> PermittedSegments(
        IReadOnlyList<LocalTimeWindow> workingWindows, IReadOnlyList<LocalTimeWindow> closures)
    {
        var result = new List<(TimeSpan Start, TimeSpan End)>();
        var orderedClosures = closures
            .Where(c => c.Start < c.End)
            .Select(c => (Start: c.Start.ToTimeSpan(), End: c.End.ToTimeSpan()))
            .OrderBy(c => c.Start)
            .ToList();

        foreach (var window in workingWindows.Where(w => w.Start < w.End).OrderBy(w => w.Start))
        {
            var cursor = window.Start.ToTimeSpan();
            var windowEnd = window.End.ToTimeSpan();
            foreach (var closure in orderedClosures)
            {
                if (closure.End <= cursor || closure.Start >= windowEnd)
                {
                    continue;
                }

                if (closure.Start > cursor)
                {
                    result.Add((cursor, closure.Start));
                }

                cursor = closure.End > cursor ? closure.End : cursor;
                if (cursor >= windowEnd)
                {
                    break;
                }
            }

            if (cursor < windowEnd)
            {
                result.Add((cursor, windowEnd));
            }
        }

        return [.. result.OrderBy(s => s.Start)];
    }

    private static bool Overlaps(DateTime startUtc, DateTime endUtc, IReadOnlyCollection<OccupiedInterval> occupied)
    {
        foreach (var interval in occupied)
        {
            if (startUtc < interval.EndUtc && interval.StartUtc < endUtc)
            {
                return true;
            }
        }

        return false;
    }
}
