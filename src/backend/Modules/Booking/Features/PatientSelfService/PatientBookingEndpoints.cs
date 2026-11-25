using System.Text.RegularExpressions;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DentalClinic.Modules.Booking.Features.PatientSelfService;

/// <param name="ManagementToken">From <c>POST /api/otp/verify-management</c>, for this reference. Body only, never the URL.</param>
public sealed record ManageBookingLookupRequest(string? Reference, string? ManagementToken);

public sealed record ManageBookingCancelRequest(string? Reference, string? ManagementToken, int? ExpectedVersion);

/// <summary>
/// MVP-009 patient self-service (DEC-022): <c>POST /api/manage-booking/lookup</c> and <c>POST /api/manage-booking/cancel</c>
/// (header <c>Idempotency-Key</c>). Anonymous at route level, but nothing is returned or changed without a valid
/// management proof for the same reference and booking owner; staff cookies play no role here. Rate limited per client,
/// small JSON bodies, <c>Cache-Control: no-store</c>. No list endpoint exists: one reference, one booking.
/// </summary>
internal static partial class PatientBookingEndpoints
{
    private const long MaxBodyBytes = 1024;

    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/manage-booking")
            .WithTags("Patient self-service")
            .RequireRateLimiting(BookingModule.BookingRateLimitPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .AllowAnonymous();

        group.MapPost("/lookup", LookupAsync)
            .WithName("LookupManagedBooking")
            .Produces<ManagedBookingDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/cancel", CancelAsync)
            .WithName("CancelManagedBooking")
            .Produces<PatientCancellationResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    internal static async Task<IResult> LookupAsync(
        ManageBookingLookupRequest? request, HttpContext http, PatientBookingHandler handler, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var reference = Validate(request?.Reference, request?.ManagementToken, errors);
        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        return await handler.LookupAsync(reference!, request!.ManagementToken!, cancellationToken) switch
        {
            PatientOutcome<ManagedBookingDto>.Succeeded found => TypedResults.Ok(found.Value),
            PatientOutcome<ManagedBookingDto>.Failed failed => For(failed.Failure),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }

    internal static async Task<IResult> CancelAsync(
        ManageBookingCancelRequest? request, HttpContext http, PatientBookingHandler handler, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var key = http.Request.Headers[CreateAppointmentEndpoint.IdempotencyHeader].ToString();
        if (!KeyFormat().IsMatch(key))
        {
            return BookingProblems.IdempotencyKeyRequired();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var reference = Validate(request?.Reference, request?.ManagementToken, errors);
        if (request?.ExpectedVersion is not > 0)
        {
            errors["expectedVersion"] = ["expectedVersion (the version shown by the lookup) is required."];
        }

        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        var outcome = await handler.CancelAsync(
            new PatientCancelCommand(reference!, request!.ManagementToken!, key, request.ExpectedVersion!.Value), cancellationToken);
        switch (outcome)
        {
            case PatientOutcome<PatientCancellationResult>.Succeeded { Replayed: true } replay:
                http.Response.Headers["Idempotent-Replayed"] = "true";
                return TypedResults.Ok(replay.Value);
            case PatientOutcome<PatientCancellationResult>.Succeeded done:
                return TypedResults.Ok(done.Value);
            case PatientOutcome<PatientCancellationResult>.Failed failed:
                return For(failed.Failure);
            default:
                throw new InvalidOperationException("Unknown outcome.");
        }
    }

    /// <summary>Returns the normalized reference (trimmed, upper case) when its format is valid.</summary>
    private static string? Validate(string? reference, string? token, Dictionary<string, string[]> errors)
    {
        var normalized = reference?.Trim().ToUpperInvariant();
        if (normalized is null || !AdminAppointmentsEndpoint.IsReference(normalized))
        {
            errors["reference"] = ["reference must look like DC-XXXXX-XXXXX, as printed on the booking confirmation."];
        }

        if (string.IsNullOrEmpty(token) || token.Length > 100)
        {
            errors["managementToken"] = ["managementToken is required."];
        }

        return normalized;
    }

    private static ProblemHttpResult Invalid(Dictionary<string, string[]> errors) =>
        TypedResults.Problem(detail: "One or more fields are missing or malformed.", statusCode: StatusCodes.Status400BadRequest,
            title: "Invalid request.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "booking.invalid_manage_request", ["errors"] = errors });

    /// <summary>Stable (status, code) per failure; pinned by contract tests.</summary>
    internal static IResult For(PatientFailure failure) => failure switch
    {
        PatientFailure.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable, "booking.self_service_unavailable",
            "Booking management is not available.", "Managing a booking online is not available right now."),
        PatientFailure.VerificationRequired => Problem(StatusCodes.Status401Unauthorized, "booking.manage_verification_required",
            "Phone verification required.", "The verification is missing, invalid, expired or for another booking reference. Verify the phone number again."),
        PatientFailure.NotFound => Problem(StatusCodes.Status404NotFound, "booking.manage_booking_not_found",
            "Booking not found.", "No booking with this reference belongs to the verified phone number."),
        PatientFailure.IdempotencyKeyConflict => BookingProblems.For(BookingFailure.IdempotencyKeyConflict),
        PatientFailure.VersionMismatch => Problem(StatusCodes.Status412PreconditionFailed, "booking.appointment_version_mismatch",
            "Appointment changed.", "This appointment changed after you loaded it. Load it again before deciding."),
        PatientFailure.AlreadyCancelled => Problem(StatusCodes.Status409Conflict, "booking.appointment_already_cancelled",
            "Already cancelled.", "This appointment is already cancelled."),
        PatientFailure.NotCancellable => Problem(StatusCodes.Status409Conflict, "booking.patient_cancellation_not_allowed",
            "Cannot be cancelled online.", "This appointment's current status does not allow cancelling it online. Contact the clinic."),
        PatientFailure.NoticePeriodPassed => TypedResults.Problem(
            detail: $"Online cancellation is possible only until {PatientCancellationPolicy.MinimumNoticeHours} hours before the appointment. Contact the clinic.",
            statusCode: StatusCodes.Status422UnprocessableEntity, title: "Too late to cancel online.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = "booking.cancellation_notice_passed",
                ["minimumNoticeHours"] = PatientCancellationPolicy.MinimumNoticeHours,
            }),
        PatientFailure.TemporarilyUnavailable => BookingProblems.For(BookingFailure.TemporarilyUnavailable),
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };

    private static ProblemHttpResult Problem(int status, string code, string title, string detail) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    [GeneratedRegex("^[A-Za-z0-9_-]{16,100}$")]
    private static partial Regex KeyFormat();
}
