using System.Security.Claims;
using System.Text.RegularExpressions;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Patients.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DentalClinic.Modules.Booking.Features.StaffBooking;

/// <summary>
/// Body of <c>POST /api/admin/appointments</c>. There is deliberately no staff id, status, source or patient id field:
/// those are server-derived (unknown JSON members are ignored).
/// </summary>
/// <param name="StartAtUtc">A UTC instant exactly as returned by <c>GET /api/availability</c>.</param>
public sealed record StaffBookingRequest(string? PatientName, string? Phone, Guid? DoctorId, Guid? ServiceId, DateTimeOffset? StartAtUtc);

/// <summary>
/// MVP-010 staff booking (proposed DEC-023), mapped on the host's protected <c>/api/admin</c> group: <c>clinic_admin</c>
/// policy, same-origin + antiforgery for every POST, <c>no-store</c>. Header <c>Idempotency-Key</c> required.
/// 201 + receipt on the first commit; 200 + <c>Idempotent-Replayed: true</c> for an exact retry. Validation errors name
/// the fields only and never echo the submitted name or phone.
/// </summary>
internal static partial class StaffBookingEndpoint
{
    private const long MaxBodyBytes = 4 * 1024;

    public static void Map(IEndpointRouteBuilder admin) =>
        admin.MapPost("/appointments", CreateAsync)
            .WithTags("Admin appointments")
            .WithName("CreateStaffAppointment")
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));

    internal static async Task<IResult> CreateAsync(
        StaffBookingRequest? request, HttpContext http, StaffBookingHandler handler, CancellationToken cancellationToken)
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

        if (errors.Count > 0)
        {
            return TypedResults.Problem(detail: "One or more fields are missing or malformed.", statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid staff booking request.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "booking.invalid_staff_booking_request", ["errors"] = errors });
        }

        var outcome = await handler.HandleAsync(
            new StaffBookingCommand(staffAccountId, key, request!.DoctorId!.Value, request.ServiceId!.Value, request.StartAtUtc!.Value.UtcDateTime, phone!, name!),
            cancellationToken);
        switch (outcome)
        {
            case StaffBookingOutcome.Booked booked:
                var receipt = await handler.ReceiptAsync(booked.AppointmentId, name!, cancellationToken);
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
