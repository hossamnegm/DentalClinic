using System.Security.Claims;
using System.Text.RegularExpressions;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Features.GetAvailability;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Booking.Features.AdminAppointments;

public sealed record AppointmentStatusRequest(string? Status, int? ExpectedVersion, string? Reason);

public sealed record AppointmentCancelRequest(int? ExpectedVersion, string? Reason);

public sealed record AppointmentRescheduleRequest(DateTime? StartAtUtc, int? ExpectedVersion, string? Reason);

/// <summary>Bookable starts for moving one appointment: its own interval is not counted as occupied.</summary>
public sealed record RescheduleOptionsResponse(
    string Reference,
    int Version,
    DateOnly Date,
    string TimeZone,
    BookingWindowDto BookingWindow,
    IReadOnlyList<AvailabilitySlotDto> Slots);

/// <summary>
/// Staff appointment commands (MVP-006, proposed DEC-019), mapped on the host's protected <c>/api/admin</c> group:
/// per-action permission (EDHR-002A), same-origin + antiforgery for every POST, <c>no-store</c>. All three POSTs need an
/// <c>Idempotency-Key</c> header and the <c>expectedVersion</c> the client last saw; the staff account comes from
/// the authenticated principal. Nothing here is reachable from the public <c>/api/appointments</c> routes.
/// </summary>
internal static partial class AppointmentCommandEndpoints
{
    private const long MaxBodyBytes = 4 * 1024;

    public static void Map(IEndpointRouteBuilder admin)
    {
        // The status route is shared: its route permission is appointments.progress and the handler additionally requires
        // the exact target-action permission (AppointmentActionPermissions) before anything is looked up.
        admin.MapPost("/appointments/{reference}/status", ChangeStatusAsync).WithTags("Admin appointments").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsProgress));
        admin.MapPost("/appointments/{reference}/cancel", CancelAsync).WithTags("Admin appointments").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsManage));
        admin.MapPost("/appointments/{reference}/reschedule", RescheduleAsync).WithTags("Admin appointments").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsManage));
        admin.MapGet("/appointments/{reference}/reschedule-options", RescheduleOptionsAsync).WithTags("Admin appointments")
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsManage));
    }

    internal static async Task<IResult> ChangeStatusAsync(
        string reference, AppointmentStatusRequest? request, HttpContext http, AppointmentLifecycleHandler handler, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var target = AppointmentTransitions.FromApi(request?.Status);
        if (target is null or AppointmentStatus.Confirmed or AppointmentStatus.Cancelled)
        {
            errors["status"] = ["status must be checked_in, in_progress, completed or no_show (cancel with POST …/cancel)."];
        }
        else
        {
            // Exact target permission BEFORE any lookup (so also before a replay): the answer never depends on the target.
            var access = StaffAccessResults.Current(http);
            var required = AppointmentActionPermissions.For(target.Value);
            if (!access.Has(required))
            {
                return await StaffAccessResults.ForbiddenAsync(http, audit, access, required, AccessAuditActions.StatusChange,
                    AccessAuditResources.Appointment, AppointmentTransitions.ToApi(target.Value), cancellationToken);
            }
        }

        return await RunAsync(AppointmentAction.StatusChanged, reference, request?.ExpectedVersion, request?.Reason, reasonRequired: false,
            target, null, errors, http, handler, audit, cancellationToken);
    }

    internal static Task<IResult> CancelAsync(
        string reference, AppointmentCancelRequest? request, HttpContext http, AppointmentLifecycleHandler handler, IAccessAudit audit,
        CancellationToken cancellationToken) =>
        RunAsync(AppointmentAction.Cancelled, reference, request?.ExpectedVersion, request?.Reason, reasonRequired: true,
            null, null, new Dictionary<string, string[]>(StringComparer.Ordinal), http, handler, audit, cancellationToken);

    internal static Task<IResult> RescheduleAsync(
        string reference, AppointmentRescheduleRequest? request, HttpContext http, AppointmentLifecycleHandler handler, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var start = request?.StartAtUtc;
        if (start is not { Kind: DateTimeKind.Utc } || start.Value.Second != 0 || start.Value.Millisecond != 0 || start.Value.Microsecond != 0)
        {
            errors["startAtUtc"] = ["startAtUtc must be a UTC instant on a whole minute, e.g. 2030-01-07T08:00:00Z."];
        }

        return RunAsync(AppointmentAction.Rescheduled, reference, request?.ExpectedVersion, request?.Reason, reasonRequired: true,
            null, start, errors, http, handler, audit, cancellationToken);
    }

    private static async Task<IResult> RunAsync(
        AppointmentAction action, string reference, int? expectedVersion, string? reason, bool reasonRequired,
        AppointmentStatus? target, DateTime? start, Dictionary<string, string[]> errors,
        HttpContext http, AppointmentLifecycleHandler handler, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var staffAccountId))
        {
            return Problem(StatusCodes.Status401Unauthorized, "auth.unauthenticated", "Sign-in required.", "Sign in to the admin portal to continue.");
        }

        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (key.Length == 0)
        {
            return BookingProblems.IdempotencyKeyRequired();
        }

        if (!IdempotencyKeyFormat().IsMatch(key))
        {
            errors["Idempotency-Key"] = ["16-100 characters: letters, digits, '-' or '_'."];
        }

        if (expectedVersion is not > 0)
        {
            errors["expectedVersion"] = ["expectedVersion (the version you last loaded) is required."];
        }

        var trimmed = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (reasonRequired && trimmed is null)
        {
            errors["reason"] = ["A reason is required."];
        }
        else if (trimmed is { Length: > AppointmentHistoryEntry.ReasonMaxLength })
        {
            errors["reason"] = [$"The reason must be at most {AppointmentHistoryEntry.ReasonMaxLength} characters."];
        }

        if (!AdminAppointmentsEndpoint.IsReference(reference))
        {
            return NotFound();
        }

        if (errors.Count > 0)
        {
            return TypedResults.Problem(detail: "One or more fields are invalid.", statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid appointment command.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "admin.invalid_appointment_command", ["errors"] = errors });
        }

        var access = StaffAccessResults.Current(http);
        var outcome = await handler.HandleAsync(
            new LifecycleCommand(action, reference, staffAccountId, key, expectedVersion!.Value, target, start, trimmed)
            {
                SessionId = access.SessionId,
                Route = StaffAccessResults.Route(http),
            },
            cancellationToken);
        switch (outcome)
        {
            case LifecycleOutcome.Forbidden forbidden:
                // Access was removed while the request was in flight (revalidated inside the transaction).
                return await StaffAccessResults.ForbiddenAsync(http, audit, access, forbidden.Permission, AppointmentLifecycleHandler.AuditAction(action),
                    AccessAuditResources.Appointment, null, cancellationToken);
            case LifecycleOutcome.Succeeded { Replayed: true } replay:
                http.Response.Headers["Idempotent-Replayed"] = "true";
                return TypedResults.Ok(replay.Result);
            case LifecycleOutcome.Succeeded created:
                return TypedResults.Ok(created.Result);
            case LifecycleOutcome.Failed failed:
                return For(failed.Failure);
            default:
                throw new InvalidOperationException("Unknown outcome.");
        }
    }

    internal static async Task<IResult> RescheduleOptionsAsync(
        string reference, string? date, BookingDbContext db, BookingPolicyStore policies, IClinicScheduleReader clinic,
        TimeProvider clock, HttpContext http, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (!AdminAppointmentsEndpoint.IsReference(reference)
            || await db.Appointments.AsNoTracking().SingleOrDefaultAsync(a => a.Reference == reference, cancellationToken) is not { } appointment)
        {
            return NotFound();
        }

        var nowOffset = clock.GetUtcNow();
        if (appointment.Status != AppointmentStatus.Confirmed || appointment.StartAtUtc <= nowOffset.UtcDateTime)
        {
            return For(LifecycleFailure.NotReschedulable);
        }

        if ((await policies.GetPolicyAsync(cancellationToken)).Policy is not { } policy)
        {
            return BookingProblems.AvailabilityNotConfigured();
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowOffset, policy.TimeZone).DateTime);
        var window = new BookingWindowDto(today, today.AddDays(policy.MaximumDaysAhead));
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out var day) || day < window.FirstDate || day > window.LastDate)
        {
            return TypedResults.Problem(detail: "date must be a clinic-local date inside the booking window.", statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid date.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "admin.invalid_appointment_query", ["bookingWindow"] = window });
        }

        var lookup = await clinic.GetDayScheduleAsync(appointment.DoctorId, appointment.ServiceId, day, cancellationToken);
        switch (lookup.Status)
        {
            case ScheduleLookupStatus.DoctorNotFound: return For(LifecycleFailure.DoctorNotFound);
            case ScheduleLookupStatus.ServiceNotFound: return For(LifecycleFailure.ServiceNotFound);
            case ScheduleLookupStatus.ServiceNotOfferedByDoctor: return For(LifecycleFailure.ServiceNotOffered);
        }

        var schedule = lookup.Schedule!;
        if (schedule.DurationMinutes != appointment.DurationMinutes || schedule.BufferMinutes != appointment.BufferMinutes)
        {
            return For(LifecycleFailure.ServiceDurationChanged);
        }

        var fromUtc = day.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var toUtc = day.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var occupied = await db.CalendarEntries.AsNoTracking()
            .Where(e => e.DoctorId == appointment.DoctorId && e.IsActive && e.Id != appointment.CalendarEntryId
                        && e.StartAtUtc < toUtc && e.EndAtUtc > fromUtc)
            .Select(e => new OccupiedInterval(e.StartAtUtc, e.EndAtUtc))
            .ToListAsync(cancellationToken);
        var slots = AvailabilityCalculator.Calculate(schedule, policy, occupied, nowOffset)
            .Where(s => s.StartAtUtc != appointment.StartAtUtc)
            .Select(s => new AvailabilitySlotDto(s.StartAtUtc, s.EndAtUtc, s.StartLocal, s.EndLocal))
            .ToList();
        var access = StaffAccessResults.Current(http);
        await audit.RecordCommittedAsync(StaffAccessResults.Entry(http, access, StaffPermissions.AppointmentsManage, AccessAuditActions.Read,
            AccessAuditResources.Appointment, appointment.Id, AccessAuditOutcomes.Allowed), cancellationToken);
        return TypedResults.Ok(new RescheduleOptionsResponse(appointment.Reference, appointment.Version, day, policy.TimeZone.Id, window, slots));
    }

    /// <summary>Stable (status, code) per failure; pinned by contract tests.</summary>
    internal static IResult For(LifecycleFailure failure) => failure switch
    {
        LifecycleFailure.AppointmentNotFound => NotFound(),
        LifecycleFailure.IdempotencyKeyConflict => BookingProblems.For(BookingFailure.IdempotencyKeyConflict),
        LifecycleFailure.VersionMismatch => Problem(StatusCodes.Status412PreconditionFailed, "booking.appointment_version_mismatch",
            "Appointment changed.", "Someone changed this appointment after you loaded it. Reload it and try again."),
        LifecycleFailure.InvalidTransition => Problem(StatusCodes.Status409Conflict, "booking.invalid_state_transition",
            "Change not allowed.", "The appointment's current status does not allow this change."),
        LifecycleFailure.NoShowGraceNotElapsed => Problem(StatusCodes.Status409Conflict, "booking.no_show_grace_not_elapsed",
            "Too early for No-show.", $"A No-show can be recorded only {NoShowPolicy.GracePeriodMinutes} minutes or more after the scheduled start."),
        LifecycleFailure.NotReschedulable => Problem(StatusCodes.Status409Conflict, "booking.appointment_not_reschedulable",
            "Cannot be rescheduled.", "Only confirmed appointments that have not started can be rescheduled."),
        LifecycleFailure.UnchangedStart => Problem(StatusCodes.Status409Conflict, "booking.reschedule_unchanged",
            "Same time.", "The new start equals the current start."),
        LifecycleFailure.ServiceDurationChanged => Problem(StatusCodes.Status409Conflict, "booking.service_duration_changed",
            "Service duration changed.", "The service's current duration or buffer differs from what was booked; it cannot be moved without changing the treatment length."),
        LifecycleFailure.SchedulingUnavailable => BookingProblems.AvailabilityNotConfigured(),
        LifecycleFailure.DoctorNotFound => BookingProblems.For(BookingFailure.DoctorNotFound),
        LifecycleFailure.ServiceNotFound => BookingProblems.For(BookingFailure.ServiceNotFound),
        LifecycleFailure.ServiceNotOffered => BookingProblems.For(BookingFailure.ServiceNotOffered),
        LifecycleFailure.DateInPast => BookingProblems.For(BookingFailure.DateInPast),
        LifecycleFailure.DateBeyondWindow => BookingProblems.For(BookingFailure.DateBeyondWindow),
        LifecycleFailure.SlotNotBookable => BookingProblems.For(BookingFailure.SlotNotBookable),
        LifecycleFailure.SlotUnavailable => BookingProblems.For(BookingFailure.SlotUnavailable),
        LifecycleFailure.TemporarilyUnavailable => BookingProblems.For(BookingFailure.TemporarilyUnavailable),
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };

    private static ProblemHttpResult NotFound() =>
        Problem(StatusCodes.Status404NotFound, "admin.appointment_not_found", "Appointment not found.", "No appointment has this reference.");

    private static ProblemHttpResult Problem(int status, string code, string title, string detail) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    [GeneratedRegex("^[A-Za-z0-9_-]{16,100}$")]
    private static partial Regex IdempotencyKeyFormat();
}
