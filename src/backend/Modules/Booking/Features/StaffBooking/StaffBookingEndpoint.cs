using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Features.GetAvailability;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DentalClinic.Modules.Booking.Features.StaffBooking;

/// <summary>
/// Body of <c>POST /api/admin/appointments</c>. There is deliberately no staff id, status or source field: those are
/// server-derived (unknown JSON members are ignored).
/// <para>EDHR-002B, all optional: <paramref name="PatientId"/> books under an explicitly chosen record
/// (<c>patients.read</c>); <paramref name="CreateNewPatient"/> creates a new record
/// (<paramref name="AcknowledgeDuplicate"/> when others hold the phone); <paramref name="AllowPhoneSelfService"/> with
/// <paramref name="GrantReason"/> lets the entered phone manage that record's bookings online
/// (<c>patients.channel.manage</c>). Choosing a record never grants anything by itself.</para>
/// </summary>
/// <param name="StartAtUtc">A UTC instant exactly as returned by <c>GET /api/availability</c> (or, immediate mode, by
/// <c>GET /api/admin/appointments/immediate-slots</c>).</param>
/// <param name="ImmediateBooking">MVP-014: <c>true</c> books today inside the minimum lead time (never in the past, never
/// outside hours, grid, closures or occupancy) and then REQUIRES <paramref name="Reason"/>. Absent or false: a normal
/// staff booking, exactly as before, which accepts no reason.</param>
/// <param name="Reason">Administrative reason for an immediate booking: 1–500 characters, no medical details.</param>
public sealed record StaffBookingRequest(
    string? PatientName, string? Phone, Guid? DoctorId, Guid? ServiceId, DateTimeOffset? StartAtUtc, System.Text.Json.JsonElement? ImmediateBooking = null, string? Reason = null,
    Guid? PatientId = null, bool? CreateNewPatient = null, bool? AcknowledgeDuplicate = null, bool? AllowPhoneSelfService = null, string? GrantReason = null);

/// <summary>
/// <c>GET /api/admin/appointments/immediate-slots</c> (MVP-014, admin only): today's (clinic-local) starts that satisfy
/// every booking rule except the minimum lead time and start strictly after <paramref name="ServerNowUtc"/>. Advisory:
/// the immediate booking command revalidates under its locks.
/// </summary>
public sealed record ImmediateSlotsResponse(
    Guid DoctorId, Guid ServiceId, DateOnly Date, string TimeZone, DateTime ServerNowUtc, IReadOnlyList<AvailabilitySlotDto> Slots);

/// <summary>
/// MVP-010 staff booking (proposed DEC-023), mapped on the host's protected <c>/api/admin</c> group: <c>clinic_admin</c>
/// policy, same-origin + antiforgery for every POST, <c>no-store</c>. Header <c>Idempotency-Key</c> required.
/// 201 + receipt on the first commit; 200 + <c>Idempotent-Replayed: true</c> for an exact retry. Validation errors name
/// the fields only and never echo the submitted name or phone.
/// </summary>
internal static partial class StaffBookingEndpoint
{
    private const long MaxBodyBytes = 4 * 1024;

    public static void Map(IEndpointRouteBuilder admin)
    {
        admin.MapPost("/appointments", CreateAsync)
            .WithTags("Admin appointments")
            .WithName("CreateStaffAppointment")
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsManage));
        // A literal segment: route matching prefers it over GET /appointments/{reference}.
        admin.MapGet("/appointments/immediate-slots", ImmediateSlotsAsync)
            .WithTags("Admin appointments")
            .WithName("GetImmediateStaffSlots")
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsManage));
    }

    internal static async Task<IResult> CreateAsync(
        StaffBookingRequest? request, HttpContext http, StaffBookingHandler handler, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var staffAccountId) || staffAccountId == Guid.Empty)
        {
            return TypedResults.Problem(detail: "Sign in to the admin portal to continue.", statusCode: StatusCodes.Status401Unauthorized,
                title: "Sign-in required.", extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "auth.unauthenticated" });
        }

        var key = http.Request.Headers[CreateAppointmentEndpoint.IdempotencyHeader].ToString();
        if (!KeyFormat().IsMatch(key))
        {
            return BookingProblems.IdempotencyKeyRequired();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var name = request?.PatientName?.Trim();
        if (name is null || name.Length < PatientIdentityRules.FullNameMinLength || name.Length > PatientIdentityRules.FullNameMaxLength || name.Any(char.IsControl))
        {
            errors["patientName"] = [$"patientName is required: {PatientIdentityRules.FullNameMinLength}-{PatientIdentityRules.FullNameMaxLength} characters without control characters."];
        }

        var phone = NormalizePhone(request?.Phone);
        if (phone is null)
        {
            errors["phone"] = ["phone is required in international E.164 format, for example +<country code><number> (Latin digits)."];
        }

        if (request?.DoctorId is not { } doctor || doctor == Guid.Empty)
        {
            errors["doctorId"] = ["doctorId is required."];
        }

        if (request?.ServiceId is not { } service || service == Guid.Empty)
        {
            errors["serviceId"] = ["serviceId is required."];
        }

        if (request?.StartAtUtc is not { } start || start.Offset != TimeSpan.Zero)
        {
            errors["startAtUtc"] = ["startAtUtc is required as a UTC instant (ISO 8601 with Z), as returned by GET /api/availability."];
        }

        // MVP-014: the immediate mode is explicit and needs a reason; a reason without the mode is refused, so a stray
        // field can never change what is booked or recorded.
        // Read as raw JSON so a non-boolean value is a stable 400 for this field in every environment.
        var mode = request?.ImmediateBooking?.ValueKind;
        var immediate = mode == System.Text.Json.JsonValueKind.True;
        if (mode is not (null or System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False or System.Text.Json.JsonValueKind.Null))
        {
            errors["immediateBooking"] = ["immediateBooking must be true or false."];
        }

        var reason = request?.Reason?.Trim();
        if (immediate && (string.IsNullOrEmpty(reason) || reason.Length > StaffBookingRecord.ImmediateReasonMaxLength
                          || reason.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t')))
        {
            errors["reason"] = [$"reason is required for an immediate booking: 1-{StaffBookingRecord.ImmediateReasonMaxLength} characters, administrative only (no medical details)."];
        }
        else if (!immediate && request?.Reason is not null)
        {
            errors["reason"] = ["reason is accepted only together with immediateBooking: true."];
        }

        var createNew = request?.CreateNewPatient == true;
        var allowSelfService = request?.AllowPhoneSelfService == true;
        var grantReason = request?.GrantReason?.Trim();
        if (request?.PatientId == Guid.Empty)
        {
            errors["patientId"] = ["patientId must be a non-empty UUID."];
        }
        else if (request?.PatientId is not null && createNew)
        {
            errors["createNewPatient"] = ["Choose an existing record or create a new one, not both."];
        }

        if (allowSelfService && !PatientIdentityRules.IsValidReason(grantReason))
        {
            errors["grantReason"] = [$"grantReason is required to allow online self-service: 1-{PatientIdentityRules.ReasonMaxLength} characters, administrative only."];
        }
        else if (!allowSelfService && request?.GrantReason is not null)
        {
            errors["grantReason"] = ["grantReason is accepted only together with allowPhoneSelfService: true."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.Problem(detail: "One or more fields are missing or malformed.", statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid staff booking request.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "booking.invalid_staff_booking_request", ["errors"] = errors });
        }

        var access = StaffAccessResults.Current(http);
        var outcome = await handler.HandleAsync(
            new StaffBookingCommand(staffAccountId, key, request!.DoctorId!.Value, request.ServiceId!.Value, request.StartAtUtc!.Value.UtcDateTime, phone!, name!,
                immediate ? reason : null)
            {
                SessionId = access.SessionId,
                Route = StaffAccessResults.Route(http),
                SelectedPatientId = request.PatientId,
                CreateNewPatient = createNew,
                AcknowledgeDuplicate = request.AcknowledgeDuplicate == true,
                AllowPhoneSelfService = allowSelfService,
                GrantReason = allowSelfService ? grantReason : null,
            },
            cancellationToken);
        switch (outcome)
        {
            case StaffBookingOutcome.Forbidden forbidden:
                // A missing permission, or access removed while the request was in flight (revalidated in the transaction).
                return await StaffAccessResults.ForbiddenAsync(http, audit, access, forbidden.Permission, AccessAuditActions.Create,
                    AccessAuditResources.Appointment, null, cancellationToken);
            case StaffBookingOutcome.PatientRefused refused:
                return BookingProblems.ForPatientRefusal(refused.Reason);
            case StaffBookingOutcome.Booked booked:
                var receipt = await handler.ReceiptAsync(booked.AppointmentId, name!, phone!, cancellationToken);
                if (booked.Replayed)
                {
                    http.Response.Headers["Idempotent-Replayed"] = "true";
                    return TypedResults.Ok(receipt);
                }

                return TypedResults.Created((string?)null, receipt);
            case StaffBookingOutcome.Failed failed:
                return BookingProblems.For(failed.Failure);
            case StaffBookingOutcome.NotConfigured:
                return BookingProblems.AvailabilityNotConfigured();
            default:
                throw new InvalidOperationException("Unknown staff booking outcome.");
        }
    }

    /// <summary>
    /// Staff-only preview for the immediate mode. Same inputs and fail-closed rules as <c>GET /api/availability</c>, but
    /// the date is always the clinic-local TODAY and the starts come from <see cref="ImmediateBookingRule"/>. The public
    /// endpoint and the capabilities endpoint are not touched by this.
    /// </summary>
    internal static async Task<IResult> ImmediateSlotsAsync(
        string? doctorId, string? serviceId, IClinicScheduleReader clinic, BookingDbContext db, BookingPolicyStore policies,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!Guid.TryParseExact(doctorId, "D", out var doctor) || doctor == Guid.Empty)
        {
            errors["doctorId"] = ["doctorId is required and must be a non-empty UUID."];
        }

        if (!Guid.TryParseExact(serviceId, "D", out var service) || service == Guid.Empty)
        {
            errors["serviceId"] = ["serviceId is required and must be a non-empty UUID."];
        }

        if (errors.Count > 0)
        {
            return BookingProblems.InvalidQuery(errors);
        }

        if ((await policies.GetPolicyAsync(cancellationToken)).Policy is not { } policy)
        {
            return BookingProblems.AvailabilityNotConfigured();
        }

        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, policy.TimeZone).DateTime);
        var lookup = await clinic.GetDayScheduleAsync(doctor, service, today, cancellationToken);
        switch (lookup.Status)
        {
            case ScheduleLookupStatus.DoctorNotFound: return BookingProblems.DoctorNotFound();
            case ScheduleLookupStatus.ServiceNotFound: return BookingProblems.ServiceNotFound();
            case ScheduleLookupStatus.ServiceNotOfferedByDoctor: return BookingProblems.ServiceNotOfferedByDoctor();
        }

        var fromUtc = today.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var toUtc = today.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var occupied = await db.CalendarEntries.AsNoTracking()
            .Where(e => e.DoctorId == doctor && e.IsActive && e.StartAtUtc < toUtc && e.EndAtUtc > fromUtc)
            .Select(e => new OccupiedInterval(e.StartAtUtc, e.EndAtUtc))
            .ToListAsync(cancellationToken);
        var slots = ImmediateBookingRule.Calculate(lookup.Schedule!, policy, occupied, now);
        return TypedResults.Ok(new ImmediateSlotsResponse(
            doctor, service, today, policy.TimeZone.Id, now.UtcDateTime,
            [.. slots.Select(s => new AvailabilitySlotDto(s.StartAtUtc, s.EndAtUtc, s.StartLocal, s.EndLocal))]));
    }

    /// <summary>Drops the spaces, dashes, dots and brackets people type; null unless the rest is strict E.164 (Latin digits).</summary>
    internal static string? NormalizePhone(string? input)
    {
        if (input is null || input.Length > 32)
        {
            return null;
        }

        var compact = PhoneSeparators().Replace(input.Trim(), string.Empty);
        return E164().IsMatch(compact) ? compact : null;
    }

    [GeneratedRegex(@"[\s\-().]")]
    private static partial Regex PhoneSeparators();

    [GeneratedRegex(PatientIdentityRules.E164Pattern)]
    private static partial Regex E164();

    [GeneratedRegex("^[A-Za-z0-9_-]{16,100}$")]
    private static partial Regex KeyFormat();
}
