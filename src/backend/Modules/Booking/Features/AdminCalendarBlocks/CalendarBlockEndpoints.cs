using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Booking.Features.AdminCalendarBlocks;

/// <param name="Start">Clinic-local start <c>yyyy-MM-ddTHH:mm</c> in the configured clinic zone.</param>
/// <param name="End">Clinic-local exclusive end, same format; may be on a later date (cross-midnight).</param>
public sealed record CreateCalendarBlockRequest(Guid? DoctorId, string? Start, string? End, string? Reason);

public sealed record ReleaseCalendarBlockRequest(int? ExpectedVersion);

/// <summary>
/// A manual block as staff see it. <c>CalendarStartLocal</c>/<c>CalendarEndLocal</c> and <c>CalendarDate</c> are in the
/// CURRENTLY configured clinic zone (<c>TimeZone</c>), like the appointment calendar. Admin-only: the reason and staff
/// ids never leave the protected <c>/api/admin</c> group.
/// </summary>
public sealed record CalendarBlockDto(
    Guid Id,
    AdminNamedRef Doctor,
    string Status,
    DateTime StartAtUtc,
    DateTime EndAtUtc,
    string TimeZone,
    DateOnly CalendarDate,
    DateTimeOffset CalendarStartLocal,
    DateTimeOffset CalendarEndLocal,
    string Reason,
    Guid CreatedByStaffId,
    DateTime CreatedAtUtc,
    DateTime? ReleasedAtUtc,
    Guid? ReleasedByStaffId,
    int Version,
    bool CanRelease);

public sealed record CalendarBlockPage(DateOnly From, DateOnly To, string TimeZone, IReadOnlyList<CalendarBlockDto> Items, bool Truncated);

/// <summary>
/// Staff manual calendar blocks (MVP-008, proposed DEC-021), mapped on the host's protected <c>/api/admin</c> group
/// (per-endpoint permission and doctor scope, EDHR-002A; same-origin + antiforgery on POST, <c>no-store</c>):
/// <list type="bullet">
/// <item><c>GET /calendar/blocks?from=&amp;to=&amp;doctorId=&amp;includeReleased=</c>: blocks overlapping the clinic-local
///   inclusive date range (default today … today+6, at most 31 days), at most <see cref="MaxItems"/>.</item>
/// <item><c>POST /calendar/blocks</c> (Idempotency-Key): create a future block.</item>
/// <item><c>POST /calendar/blocks/{id}/release</c> (<c>expectedVersion</c>): soft release; idempotent.</item>
/// </list>
/// Distinct from Clinic closures: nothing here reads or writes Clinic configuration besides doctor labels.
/// </summary>
internal static partial class CalendarBlockEndpoints
{
    private const long MaxBodyBytes = 4 * 1024;
    public const int MaxItems = 500;

    /// <summary>Technical bound only (not clinic policy): one block spans at most this many days.</summary>
    public const int MaxBlockDays = 31;

    private static readonly DateOnly MinDate = new(2000, 1, 1);
    private static readonly DateOnly MaxDate = new(2100, 12, 31);

    public static void Map(IEndpointRouteBuilder admin)
    {
        // EDHR-002A: reading needs appointments.read only; writing needs calendar.blocks.manage AND the doctor scope
        // (CalendarBlockScope), revalidated inside the mutation transaction.
        admin.MapGet("/calendar/blocks", ListAsync).WithTags("Admin calendar blocks")
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsRead));
        admin.MapPost("/calendar/blocks", CreateAsync).WithTags("Admin calendar blocks").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.CalendarBlocksManage));
        admin.MapPost("/calendar/blocks/{id}/release", ReleaseAsync).WithTags("Admin calendar blocks").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.CalendarBlocksManage));
    }

    internal static async Task<IResult> ListAsync(
        string? from, string? to, string? doctorId, string? includeReleased, BookingDbContext db, BookingPolicyStore timeZones,
        IClinicDirectory clinic, TimeProvider clock, HttpContext http, IClinicDoctorStatusReader doctors, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        if (await timeZones.GetTimeZoneAsync(cancellationToken) is not { } timeZone)
        {
            return TimeZoneNotConfigured();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), timeZone).DateTime);
        var fromDate = ParseDate(from, "from", errors) ?? today;
        var toDate = ParseDate(to, "to", errors) ?? (errors.ContainsKey("from") ? fromDate : DateOnly.FromDayNumber(Math.Min(fromDate.DayNumber + 6, MaxDate.DayNumber)));
        if (errors.Count == 0 && (toDate < fromDate || toDate.DayNumber - fromDate.DayNumber >= AdminAppointmentsEndpoint.MaxRangeDays))
        {
            errors["to"] = [$"'to' must be on or after 'from' and the range at most {AdminAppointmentsEndpoint.MaxRangeDays} days."];
        }

        Guid? doctor = null;
        if (doctorId is not null)
        {
            if (Guid.TryParseExact(doctorId, "D", out var parsed) && parsed != Guid.Empty)
            {
                doctor = parsed;
            }
            else
            {
                errors["doctorId"] = ["doctorId must be a UUID."];
            }
        }

        var withReleased = false;
        if (includeReleased is not null && !bool.TryParse(includeReleased, out withReleased))
        {
            errors["includeReleased"] = ["includeReleased must be true or false."];
        }

        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        var fromUtc = AdminAppointmentsEndpoint.StartOfLocalDayUtc(fromDate, timeZone);
        var toUtc = AdminAppointmentsEndpoint.StartOfLocalDayUtc(toDate.AddDays(1), timeZone);
        var query = db.CalendarBlocks.AsNoTracking()
            .Join(db.CalendarEntries.AsNoTracking(), b => b.CalendarEntryId, e => e.Id, (b, e) => new { b, e })
            .Where(x => x.e.StartAtUtc < toUtc && x.e.EndAtUtc > fromUtc);
        if (doctor is { } d)
        {
            query = query.Where(x => x.b.DoctorId == d);
        }

        if (!withReleased)
        {
            query = query.Where(x => x.b.ReleasedAtUtc == null);
        }

        var rows = await query.OrderBy(x => x.e.StartAtUtc).ThenBy(x => x.b.Id).Take(MaxItems + 1)
            .Select(x => new Row(x.b, x.e.StartAtUtc, x.e.EndAtUtc)).ToListAsync(cancellationToken);
        var page = rows.Take(MaxItems).ToList();
        var access = StaffAccessResults.Current(http);
        var scope = await CalendarBlockScope.ResolveAsync(access, doctors, cancellationToken);
        var items = await ProjectAsync(page, timeZone, clinic, clock.GetUtcNow().UtcDateTime, scope, cancellationToken);
        await audit.RecordCommittedAsync(StaffAccessResults.Entry(http, access, StaffPermissions.AppointmentsRead, AccessAuditActions.List,
            AccessAuditResources.CalendarBlock, null, AccessAuditOutcomes.Allowed), cancellationToken);
        return TypedResults.Ok(new CalendarBlockPage(fromDate, toDate, timeZone.Id, items, rows.Count > MaxItems));
    }

    internal static async Task<IResult> CreateAsync(
        CreateCalendarBlockRequest? request, HttpContext http, CalendarBlockHandler handler, BookingDbContext db,
        BookingPolicyStore timeZones, IClinicDirectory clinic, TimeProvider clock, IClinicDoctorStatusReader doctors, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        if (StaffId(http) is not { } staffId)
        {
            return Unauthenticated();
        }

        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (key.Length == 0)
        {
            return BookingProblems.IdempotencyKeyRequired();
        }

        if (await timeZones.GetTimeZoneAsync(cancellationToken) is not { } timeZone)
        {
            return TimeZoneNotConfigured();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!IdempotencyKeyFormat().IsMatch(key))
        {
            errors["Idempotency-Key"] = ["16-100 characters: letters, digits, '-' or '_'."];
        }

        if (request?.DoctorId is not { } doctorId || doctorId == Guid.Empty)
        {
            errors["doctorId"] = ["doctorId is required."];
            doctorId = Guid.Empty;
        }

        var start = ToUtc(request?.Start, "start", timeZone, errors);
        var end = ToUtc(request?.End, "end", timeZone, errors);
        if (start is { } s && end is { } e)
        {
            if (e <= s)
            {
                errors["end"] = ["end must be after start."];
            }
            else if (e - s > TimeSpan.FromDays(MaxBlockDays))
            {
                errors["end"] = [$"A block can span at most {MaxBlockDays} days."];
            }
        }

        var reason = request?.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            errors["reason"] = ["An internal reason is required."];
        }
        else if (reason.Length > CalendarBlock.ReasonMaxLength || reason.Any(char.IsControl))
        {
            errors["reason"] = [$"The reason must be a single line of at most {CalendarBlock.ReasonMaxLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        // Scope BEFORE the doctor lookup: out of scope and unknown doctors are answered identically.
        var access = StaffAccessResults.Current(http);
        var scope = await CalendarBlockScope.ResolveAsync(access, doctors, cancellationToken);
        if (!scope.Allows(doctorId))
        {
            await DeniedAsync(http, audit, access, AccessAuditActions.Create, null, cancellationToken);
            return BookingProblems.DoctorNotFound();
        }

        var labels = await clinic.GetLabelsAsync([doctorId], [], cancellationToken);
        if (!labels.DoctorNames.ContainsKey(doctorId))
        {
            return BookingProblems.DoctorNotFound();
        }

        var outcome = await handler.CreateAsync(
            new CreateBlockCommand(staffId, key, doctorId, start!.Value, end!.Value, reason!, timeZone.Id)
            {
                SessionId = access.SessionId,
                Route = StaffAccessResults.Route(http),
            },
            cancellationToken);
        return await RespondAsync(outcome, AccessAuditActions.Create, http, db, timeZone, clinic, clock, doctors, audit, cancellationToken);
    }

    private static Task DeniedAsync(
        HttpContext http, IAccessAudit audit, StaffAccessSnapshot access, string action, Guid? blockId, CancellationToken cancellationToken) =>
        StaffAccessResults.DeniedOutOfScopeAsync(http, audit, access, StaffPermissions.CalendarBlocksManage, action,
            AccessAuditResources.CalendarBlock, blockId, cancellationToken);

    internal static async Task<IResult> ReleaseAsync(
        string id, ReleaseCalendarBlockRequest? request, HttpContext http, CalendarBlockHandler handler, BookingDbContext db,
        BookingPolicyStore timeZones, IClinicDirectory clinic, TimeProvider clock, IClinicDoctorStatusReader doctors, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        if (StaffId(http) is not { } staffId)
        {
            return Unauthenticated();
        }

        if (!Guid.TryParseExact(id, "D", out var blockId))
        {
            return For(BlockFailure.BlockNotFound);
        }

        if (request?.ExpectedVersion is not > 0)
        {
            return Invalid(new Dictionary<string, string[]>(StringComparer.Ordinal) { ["expectedVersion"] = ["expectedVersion (the version you last loaded) is required."] });
        }

        if (await timeZones.GetTimeZoneAsync(cancellationToken) is not { } timeZone)
        {
            return TimeZoneNotConfigured();
        }

        var access = StaffAccessResults.Current(http);
        var outcome = await handler.ReleaseAsync(
            new ReleaseBlockCommand(staffId, blockId, request.ExpectedVersion.Value)
            {
                SessionId = access.SessionId,
                Route = StaffAccessResults.Route(http),
            },
            cancellationToken);
        return await RespondAsync(outcome, AccessAuditActions.Release, http, db, timeZone, clinic, clock, doctors, audit, cancellationToken);
    }

    private static async Task<IResult> RespondAsync(
        BlockOutcome outcome, string action, HttpContext http, BookingDbContext db, TimeZoneInfo timeZone, IClinicDirectory clinic,
        TimeProvider clock, IClinicDoctorStatusReader doctors, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var access = StaffAccessResults.Current(http);
        switch (outcome)
        {
            case BlockOutcome.Failed failed:
                return For(failed.Failure);
            case BlockOutcome.Forbidden:
                // Access was removed while the request was in flight (revalidated inside the transaction).
                return await StaffAccessResults.ForbiddenAsync(http, audit, access, StaffPermissions.CalendarBlocksManage, action,
                    AccessAuditResources.CalendarBlock, null, cancellationToken);
            case BlockOutcome.OutOfScope outOfScope:
                await DeniedAsync(http, audit, access, action, outOfScope.BlockId, cancellationToken);
                return action == AccessAuditActions.Create ? BookingProblems.DoctorNotFound() : For(BlockFailure.BlockNotFound);
        }

        var succeeded = (BlockOutcome.Succeeded)outcome;
        var row = await db.CalendarBlocks.AsNoTracking()
            .Join(db.CalendarEntries.AsNoTracking(), b => b.CalendarEntryId, e => e.Id, (b, e) => new { b, e })
            .Where(x => x.b.Id == succeeded.BlockId)
            .Select(x => new Row(x.b, x.e.StartAtUtc, x.e.EndAtUtc))
            .SingleAsync(cancellationToken);
        var callerScope = await CalendarBlockScope.ResolveAsync(access, doctors, cancellationToken);
        var dto = (await ProjectAsync([row], timeZone, clinic, clock.GetUtcNow().UtcDateTime, callerScope, cancellationToken))[0];
        if (succeeded.Replayed)
        {
            http.Response.Headers["Idempotent-Replayed"] = "true";
        }

        return action == AccessAuditActions.Create
            ? TypedResults.Created($"/api/admin/calendar/blocks/{dto.Id}", dto)
            : TypedResults.Ok(dto);
    }

    private sealed record Row(CalendarBlock Block, DateTime StartAtUtc, DateTime EndAtUtc);

    private static async Task<List<CalendarBlockDto>> ProjectAsync(
        List<Row> rows, TimeZoneInfo timeZone, IClinicDirectory clinic, DateTime nowUtc, CalendarBlockScope.Scope scope,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var labels = await clinic.GetLabelsAsync([.. rows.Select(r => r.Block.DoctorId).Distinct()], [], cancellationToken);
        return [.. rows.Select(r =>
        {
            var start = TimeZoneInfo.ConvertTime(new DateTimeOffset(r.StartAtUtc, TimeSpan.Zero), timeZone);
            var end = TimeZoneInfo.ConvertTime(new DateTimeOffset(r.EndAtUtc, TimeSpan.Zero), timeZone);
            var b = r.Block;
            return new CalendarBlockDto(
                b.Id,
                new AdminNamedRef(b.DoctorId, labels.DoctorNames.GetValueOrDefault(b.DoctorId)),
                b.IsReleased ? "released" : "active",
                r.StartAtUtc,
                r.EndAtUtc,
                timeZone.Id,
                DateOnly.FromDateTime(start.DateTime),
                start,
                end,
                b.Reason,
                b.CreatedByStaffId,
                b.CreatedAtUtc,
                b.ReleasedAtUtc,
                b.ReleasedByStaffId,
                b.Version,
                !b.IsReleased && r.EndAtUtc > nowUtc && scope.Allows(b.DoctorId));
        })];
    }

    /// <summary>
    /// Clinic-local <c>yyyy-MM-ddTHH:mm</c> → UTC in the configured zone. Fails closed on times a DST change skips
    /// (do not exist) or repeats (ambiguous): staff must pick an unambiguous time.
    /// </summary>
    internal static DateTime? ToUtc(string? value, string field, TimeZoneInfo timeZone, Dictionary<string, string[]> errors)
    {
        if (!DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            || DateOnly.FromDateTime(local) < MinDate || DateOnly.FromDateTime(local) > MaxDate)
        {
            errors[field] = [$"{field} must be a clinic-local time yyyy-MM-ddTHH:mm between {MinDate:yyyy-MM-dd} and {MaxDate:yyyy-MM-dd}."];
            return null;
        }

        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(local))
        {
            errors[field] = [$"{field} does not exist in the clinic time zone (daylight-saving change)."];
            return null;
        }

        if (timeZone.IsAmbiguousTime(local))
        {
            errors[field] = [$"{field} occurs twice in the clinic time zone (daylight-saving change); choose another time."];
            return null;
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, timeZone);
    }

    /// <summary>Stable (status, code) per failure; pinned by tests.</summary>
    internal static IResult For(BlockFailure failure) => failure switch
    {
        BlockFailure.IdempotencyKeyConflict => BookingProblems.For(CreateAppointment.BookingFailure.IdempotencyKeyConflict),
        BlockFailure.StartInPast => Problem(StatusCodes.Status422UnprocessableEntity, "booking.block_start_in_past",
            "Block must be in the future.", "A manual block must start after the current time."),
        BlockFailure.BlockNotFound => Problem(StatusCodes.Status404NotFound, "booking.block_not_found", "Block not found.", "No calendar block has this id."),
        BlockFailure.VersionMismatch => Problem(StatusCodes.Status412PreconditionFailed, "booking.block_version_mismatch",
            "Block changed.", "Someone changed this block after you loaded it. Reload and try again."),
        BlockFailure.NotReleasable => Problem(StatusCodes.Status409Conflict, "booking.block_not_releasable",
            "Block already ended.", "A block that has ended is read-only history."),
        BlockFailure.SlotUnavailable => BookingProblems.For(CreateAppointment.BookingFailure.SlotUnavailable),
        BlockFailure.TemporarilyUnavailable => BookingProblems.For(CreateAppointment.BookingFailure.TemporarilyUnavailable),
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };

    private static Guid? StaffId(HttpContext http) =>
        Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private static DateOnly? ParseDate(string? value, string name, Dictionary<string, string[]> errors)
    {
        if (value is null)
        {
            return null;
        }

        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date >= MinDate && date <= MaxDate)
        {
            return date;
        }

        errors[name] = [$"{name} must be a clinic-local date yyyy-MM-dd between {MinDate:yyyy-MM-dd} and {MaxDate:yyyy-MM-dd}."];
        return null;
    }

    private static ProblemHttpResult Invalid(Dictionary<string, string[]> errors) =>
        TypedResults.Problem(detail: "One or more fields are invalid.", statusCode: StatusCodes.Status400BadRequest, title: "Invalid calendar block request.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "booking.invalid_block_request", ["errors"] = errors });

    private static ProblemHttpResult Unauthenticated() =>
        Problem(StatusCodes.Status401Unauthorized, "auth.unauthenticated", "Sign-in required.", "Sign in to the admin portal to continue.");

    private static ProblemHttpResult TimeZoneNotConfigured() =>
        Problem(StatusCodes.Status503ServiceUnavailable, "admin.clinic_timezone_not_configured", "Clinic time zone not configured.",
            "The clinic time zone comes from the booking policy (booking.booking_policy); apply the Booking migrations.");

    private static ProblemHttpResult Problem(int status, string code, string title, string detail) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    [GeneratedRegex("^[A-Za-z0-9_-]{16,100}$")]
    private static partial Regex IdempotencyKeyFormat();
}
