using System.Globalization;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Booking.Features.GetAvailability;

/// <summary>Clinic-local first and last date that can currently be queried.</summary>
public sealed record BookingWindowDto(DateOnly FirstDate, DateOnly LastDate);

/// <param name="StartAtUtc">Start of the occupied interval (UTC, ISO 8601 with Z).</param>
/// <param name="EndAtUtc">Exclusive end of the occupied interval: service duration plus buffer.</param>
/// <param name="StartLocal">Same instant as clinic-local time with its UTC offset, for display.</param>
/// <param name="EndLocal">Same as <paramref name="EndAtUtc"/> in clinic-local time.</param>
public sealed record AvailabilitySlotDto(DateTime StartAtUtc, DateTime EndAtUtc, DateTimeOffset StartLocal, DateTimeOffset EndLocal);

public sealed record AvailabilityResponse(
    Guid DoctorId,
    Guid ServiceId,
    DateOnly Date,
    string TimeZone,
    BookingWindowDto BookingWindow,
    IReadOnlyList<AvailabilitySlotDto> Slots);

/// <summary>
/// <c>GET /api/availability?doctorId=&amp;serviceId=&amp;date=yyyy-MM-dd</c>: advisory, read-only list of bookable
/// start times for one doctor, service and clinic-local date. Anonymous. Nothing is reserved or persisted; the
/// future booking command must revalidate everything in its own transaction (docs/ARCHITECTURE.md rule 4).
/// </summary>
internal static class GetAvailabilityEndpoint
{
    public static void Map(IEndpointRouteBuilder api) =>
        api.MapGet("/availability", HandleAsync)
            .WithName("GetAvailability")
            .WithTags("Booking")
            .WithSummary("Bookable start times for a doctor, service and clinic-local date.")
            .Produces<AvailabilityResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .AllowAnonymous();

    internal static async Task<Results<Ok<AvailabilityResponse>, ProblemHttpResult>> HandleAsync(
        string? doctorId,
        string? serviceId,
        string? date,
        HttpContext http,
        IClinicScheduleReader clinic,
        BookingDbContext db,
        BookingPolicyStore policies,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        // Availability changes every minute and per booking: never cache it.
        http.Response.Headers.CacheControl = "no-store";

        if (ParseQuery(doctorId, serviceId, date) is not { } query)
        {
            return BookingProblems.InvalidQuery(ValidationErrors(doctorId, serviceId, date));
        }

        // Advisory preview: a fresh read of the persisted policy, no lock (the booking command revalidates under it).
        var policyResult = await policies.GetPolicyAsync(cancellationToken);
        if (policyResult.Policy is not { } policy)
        {
            return BookingProblems.AvailabilityNotConfigured();
        }

        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, policy.TimeZone).DateTime);
        var window = new BookingWindowDto(today, today.AddDays(policy.MaximumDaysAhead));
        if (query.Date < window.FirstDate)
        {
            return BookingProblems.DateInPast(window);
        }

        if (query.Date > window.LastDate)
        {
            return BookingProblems.DateBeyondBookingWindow(window);
        }

        var lookup = await clinic.GetDayScheduleAsync(query.DoctorId, query.ServiceId, query.Date, cancellationToken);
        switch (lookup.Status)
        {
            case ScheduleLookupStatus.DoctorNotFound:
                return BookingProblems.DoctorNotFound();
            case ScheduleLookupStatus.ServiceNotFound:
                return BookingProblems.ServiceNotFound();
            case ScheduleLookupStatus.ServiceNotOfferedByDoctor:
                return BookingProblems.ServiceNotOfferedByDoctor();
        }

        var schedule = lookup.Schedule!;

        // Any time zone is within ±14h of UTC, so [date-1, date+2) in UTC covers the whole local day.
        var fromUtc = query.Date.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var toUtc = query.Date.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var occupied = await db.CalendarEntries.AsNoTracking()
            .Where(e => e.DoctorId == query.DoctorId && e.IsActive && e.StartAtUtc < toUtc && e.EndAtUtc > fromUtc)
            .Select(e => new OccupiedInterval(e.StartAtUtc, e.EndAtUtc))
            .ToListAsync(cancellationToken);

        var slots = AvailabilityCalculator.Calculate(schedule, policy, occupied, now);

        return TypedResults.Ok(new AvailabilityResponse(
            query.DoctorId,
            query.ServiceId,
            query.Date,
            policy.TimeZone.Id,
            window,
            [.. slots.Select(s => new AvailabilitySlotDto(s.StartAtUtc, s.EndAtUtc, s.StartLocal, s.EndLocal))]));
    }

    private readonly record struct AvailabilityQuery(Guid DoctorId, Guid ServiceId, DateOnly Date);

    private static AvailabilityQuery? ParseQuery(string? doctorId, string? serviceId, string? date) =>
        TryParseId(doctorId, out var doctor) && TryParseId(serviceId, out var service) && TryParseDate(date, out var day)
            ? new AvailabilityQuery(doctor, service, day)
            : null;

    private static Dictionary<string, string[]> ValidationErrors(string? doctorId, string? serviceId, string? date)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!TryParseId(doctorId, out _))
        {
            errors["doctorId"] = ["doctorId is required and must be a non-empty UUID."];
        }

        if (!TryParseId(serviceId, out _))
        {
            errors["serviceId"] = ["serviceId is required and must be a non-empty UUID."];
        }

        if (!TryParseDate(date, out _))
        {
            errors["date"] = ["date is required in the format yyyy-MM-dd (clinic-local date)."];
        }

        return errors;
    }

    private static bool TryParseId(string? value, out Guid id) =>
        Guid.TryParseExact(value, "D", out id) && id != Guid.Empty;

    private static bool TryParseDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
