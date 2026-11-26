using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DentalClinic.Modules.Booking.Features.CreateAppointment;

/// <param name="VerificationToken">Bearer token from <c>POST /api/otp/verify</c>. In the body, never the URL.</param>
public sealed record CreateAppointmentRequest(Guid? DoctorId, Guid? ServiceId, DateTimeOffset? StartAtUtc, string? VerificationToken);

/// <summary>
/// Whether the public site may offer online booking at all, and (MVP-009) online management of an existing booking
/// (no PII, no configuration details).
/// </summary>
public sealed record BookingCapabilitiesResponse(bool OnlineBooking, bool ManageBooking);

/// <summary>
/// <c>POST /api/appointments</c> (header <c>Idempotency-Key</c> required) and <c>GET /api/booking/capabilities</c>.
/// </summary>
internal static partial class CreateAppointmentEndpoint
{
    public const string IdempotencyHeader = "Idempotency-Key";
    private const long MaxBodyBytes = 2048;

    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapPost("/appointments", HandleAsync)
            .WithName("CreateAppointment")
            .WithTags("Booking")
            .WithSummary("Books a verified patient into a slot. Idempotent per Idempotency-Key.")
            .RequireRateLimiting(BookingModule.BookingRateLimitPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .Produces<AppointmentReceipt>(StatusCodes.Status201Created)
            .Produces<AppointmentReceipt>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .AllowAnonymous();

        api.MapGet("/booking/capabilities", async (HttpContext http, BookingReadiness readiness, PatientSelfService.PatientBookingHandler manage, CancellationToken cancellationToken) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(new BookingCapabilitiesResponse(await readiness.IsEnabledAsync(cancellationToken), manage.IsEnabled));
            })
            .WithName("GetBookingCapabilities")
            .WithTags("Booking")
            .AllowAnonymous();
    }

    internal static async Task<Results<Created<AppointmentReceipt>, Ok<AppointmentReceipt>, ProblemHttpResult>> HandleAsync(
        CreateAppointmentRequest? request, HttpContext http, CreateAppointmentHandler handler, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";

        var key = http.Request.Headers[IdempotencyHeader].ToString();
        if (!KeyFormat().IsMatch(key))
        {
            return BookingProblems.IdempotencyKeyRequired();
        }

        var errors = Validate(request);
        if (errors.Count > 0)
        {
            return BookingProblems.InvalidAppointmentRequest(errors);
        }

        var command = new CreateAppointmentCommand(
            request!.DoctorId!.Value, request.ServiceId!.Value, request.StartAtUtc!.Value.UtcDateTime, request.VerificationToken!, key);

        return await handler.HandleAsync(command, cancellationToken) switch
        {
            CreateAppointmentOutcome.Created created => TypedResults.Created((string?)null, created.Receipt),
            CreateAppointmentOutcome.Replayed replayed => TypedResults.Ok(replayed.Receipt),
            CreateAppointmentOutcome.Failed failed => BookingProblems.For(failed.Failure),
            _ => throw new InvalidOperationException("Unknown booking outcome."),
        };
    }

    private static Dictionary<string, string[]> Validate(CreateAppointmentRequest? request)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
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

        if (string.IsNullOrWhiteSpace(request?.VerificationToken) || request.VerificationToken.Length > 100)
        {
            errors["verificationToken"] = ["verificationToken is required."];
        }

        return errors;
    }

    /// <summary>16–100 URL-safe characters, e.g. a UUID. Weak keys are rejected.</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]{16,100}$")]
    private static partial Regex KeyFormat();
}
