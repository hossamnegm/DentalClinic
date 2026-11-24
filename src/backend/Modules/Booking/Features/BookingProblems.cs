using DentalClinic.Modules.Booking.Features.GetAvailability;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace DentalClinic.Modules.Booking.Features;

/// <summary>
/// RFC 9457 problem responses of the Booking module. Each carries a stable, non-localized <c>code</c> extension
/// (DEC-013); clients branch on <c>code</c>, never on <c>title</c> or <c>detail</c>. Tests pin status and code.
/// </summary>
internal static class BookingProblems
{
    public const string InvalidQueryCode = "booking.invalid_availability_query";
    public const string NotConfiguredCode = "booking.availability_not_configured";
    public const string DateInPastCode = "booking.date_in_past";
    public const string DateBeyondWindowCode = "booking.date_beyond_booking_window";
    public const string DoctorNotFoundCode = "booking.doctor_not_found";
    public const string ServiceNotFoundCode = "booking.service_not_found";
    public const string ServiceNotOfferedCode = "booking.service_not_offered_by_doctor";

    public static ProblemHttpResult InvalidQuery(IDictionary<string, string[]> errors) =>
        Problem(StatusCodes.Status400BadRequest, InvalidQueryCode, "Invalid availability query.",
            "One or more query parameters are missing or malformed.", new() { ["errors"] = errors });

    /// <summary>Fail closed: no time zone or policy, so no speculative slots. Details go to the server log only.</summary>
    public static ProblemHttpResult AvailabilityNotConfigured() =>
        Problem(StatusCodes.Status503ServiceUnavailable, NotConfiguredCode, "Availability is not configured.",
            "Online availability is not available until the clinic schedule settings are configured.");

    public static ProblemHttpResult DateInPast(BookingWindowDto window) =>
        Problem(StatusCodes.Status422UnprocessableEntity, DateInPastCode, "Date is in the past.",
            "The requested clinic-local date is before today.", WindowExtensions(window));

    public static ProblemHttpResult DateBeyondBookingWindow(BookingWindowDto window) =>
        Problem(StatusCodes.Status422UnprocessableEntity, DateBeyondWindowCode, "Date is outside the booking window.",
            "The requested clinic-local date is later than the last bookable date.", WindowExtensions(window));

    public static ProblemHttpResult DoctorNotFound() =>
        Problem(StatusCodes.Status404NotFound, DoctorNotFoundCode, "Doctor not found.",
            "The doctor does not exist or is not available for booking.");

    public static ProblemHttpResult ServiceNotFound() =>
        Problem(StatusCodes.Status404NotFound, ServiceNotFoundCode, "Service not found.",
            "The service does not exist or is not available for booking.");

    public static ProblemHttpResult ServiceNotOfferedByDoctor() =>
        Problem(StatusCodes.Status422UnprocessableEntity, ServiceNotOfferedCode, "Service not offered by this doctor.",
            "The selected doctor does not offer the selected service.");

    private static Dictionary<string, object?> WindowExtensions(BookingWindowDto window) => new()
    {
        ["bookingWindow"] = window,
    };

    private static ProblemHttpResult Problem(int status, string code, string title, string detail, Dictionary<string, object?>? extensions = null)
    {
        var all = new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code };
        foreach (var (key, value) in extensions ?? [])
        {
            all[key] = value;
        }

        return TypedResults.Problem(detail: detail, statusCode: status, title: title, extensions: all);
    }
}
