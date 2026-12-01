using System.Globalization;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Booking.Features.AdminReports;

/// <summary>
/// Exact appointment counts for an inclusive clinic-local date range (MVP-015, DEC-027). A current snapshot: every
/// appointment whose CURRENT scheduled start falls in the range, counted once by its CURRENT status. Not "created in the
/// range" and not lifecycle events. <c>Total</c> = the sum of the six status counts. No patient, reference or reason data.
/// </summary>
public sealed record AppointmentReportResponse(
    DateOnly From,
    DateOnly To,
    string TimeZone,
    int Total,
    int Confirmed,
    int CheckedIn,
    int InProgress,
    int Completed,
    int Cancelled,
    int NoShow);

/// <summary>
/// <c>GET /api/admin/reports/appointments?from=yyyy-MM-dd&amp;to=yyyy-MM-dd</c> on the protected <c>/api/admin</c> group
/// (<c>clinic_admin</c>, <c>no-store</c>). Read-only: ONE aggregate statement over <c>booking.appointments</c> (bounded
/// by the <c>start_at_utc</c> index, grouped by status), no pagination, no history/outbox/Clinic/Patients access, no
/// locks.
/// <list type="bullet">
/// <item>Dates are inclusive, in the clinic time zone of the persisted booking policy. The UTC interval is half-open:
///   local start of <c>from</c> (inclusive) to local start of <c>to + 1</c> (exclusive), each converted with that
///   date's own offset (DST-safe: never "24 h per day").</item>
/// <item>Defaults: <c>from</c> = clinic-local today; <c>to</c> = <c>from</c>.</item>
/// <item>Errors: <c>400 admin.invalid_report_query</c> (field errors: format, representable bounds, from &gt; to,
///   more than <see cref="MaxRangeDays"/> days); <c>503 admin.clinic_timezone_not_configured</c> (no valid policy).</item>
/// </list>
/// </summary>
internal static class AppointmentReportEndpoint
{
    /// <summary>Technical limit on the inclusive range (a year, leap years included). Not a business rule.</summary>
    public const int MaxRangeDays = 366;

    public static void Map(IEndpointRouteBuilder admin) =>
        admin.MapGet("/reports/appointments", GetAsync).WithTags("Admin reports").WithName("GetAppointmentReport")
            .WithMetadata(DentalClinic.Modules.IdentityAccess.Contracts.StaffEndpointAccess.Require(DentalClinic.Modules.IdentityAccess.Contracts.StaffPermissions.ReportsRead));

    internal static async Task<Results<Ok<AppointmentReportResponse>, ProblemHttpResult>> GetAsync(
        string? from, string? to, BookingDbContext db, BookingPolicyStore policies, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (await policies.GetTimeZoneAsync(cancellationToken) is not { } timeZone)
        {
            return AdminAppointmentsEndpoint.TimeZoneNotConfigured();
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), timeZone).DateTime);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        // Validate first, compute second: no date arithmetic on an unchecked value.
        var fromDate = Parse(from, "from", errors) ?? today;
        var toDate = Parse(to, "to", errors) ?? fromDate;
        if (!errors.ContainsKey("from") && !InSupportedRange(fromDate))
        {
            errors["from"] = [BoundsMessage("from")];
        }

        if (!errors.ContainsKey("to") && !InSupportedRange(toDate))
        {
            errors["to"] = [BoundsMessage("to")];
        }

        if (errors.Count == 0)
        {
            if (toDate < fromDate)
            {
                errors["to"] = ["'to' must be on or after 'from'."];
            }
            else if (toDate.DayNumber - fromDate.DayNumber + 1 > MaxRangeDays)
            {
                errors["to"] = [$"The range may cover at most {MaxRangeDays} days (inclusive)."];
            }
        }

        if (errors.Count > 0)
        {
            return TypedResults.Problem(detail: "One or more query parameters are invalid.", statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid report query.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "admin.invalid_report_query", ["errors"] = errors });
        }

        var fromUtc = AdminAppointmentsEndpoint.StartOfLocalDayUtc(fromDate, timeZone);
        var toUtc = AdminAppointmentsEndpoint.StartOfLocalDayUtc(toDate.AddDays(1), timeZone); // toDate <= MaxSupportedDate: no overflow
        var rows = await CountByStatus(db, fromUtc, toUtc).ToListAsync(cancellationToken);
        int Count(AppointmentStatus status) => rows.Where(r => r.Status == status).Sum(r => r.Count);
        return TypedResults.Ok(new AppointmentReportResponse(
            fromDate, toDate, timeZone.Id,
            rows.Sum(r => r.Count),
            Count(AppointmentStatus.Confirmed),
            Count(AppointmentStatus.CheckedIn),
            Count(AppointmentStatus.InProgress),
            Count(AppointmentStatus.Completed),
            Count(AppointmentStatus.Cancelled),
            Count(AppointmentStatus.NoShow)));
    }

    internal sealed record StatusCount(AppointmentStatus Status, int Count);

    /// <summary>
    /// The single statement: <c>SELECT status, count(*) FROM booking.appointments WHERE start_at_utc &gt;= @from AND
    /// start_at_utc &lt; @to GROUP BY status</c>; at most one row per status comes back. Exposed for a translation test.
    /// </summary>
    internal static IQueryable<StatusCount> CountByStatus(BookingDbContext db, DateTime fromUtc, DateTime toUtc) =>
        db.Appointments.AsNoTracking()
            .Where(a => a.StartAtUtc >= fromUtc && a.StartAtUtc < toUtc)
            .GroupBy(a => a.Status)
            .Select(g => new StatusCount(g.Key, g.Count()));

    private static bool InSupportedRange(DateOnly date) =>
        date >= AdminAppointmentsEndpoint.MinSupportedDate && date <= AdminAppointmentsEndpoint.MaxSupportedDate;

    private static string BoundsMessage(string name) =>
        $"'{name}' must be between {AdminAppointmentsEndpoint.MinSupportedDate:yyyy-MM-dd} and {AdminAppointmentsEndpoint.MaxSupportedDate:yyyy-MM-dd}.";

    private static DateOnly? Parse(string? value, string name, Dictionary<string, string[]> errors)
    {
        if (value is null)
        {
            return null;
        }

        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        errors[name] = [$"'{name}' must be a clinic-local date (yyyy-MM-dd)."];
        return null;
    }
}
