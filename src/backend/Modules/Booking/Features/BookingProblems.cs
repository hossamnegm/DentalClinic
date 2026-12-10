using DentalClinic.Modules.Booking.Features.CreateAppointment;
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
    public const string InvalidAppointmentRequestCode = "booking.invalid_appointment_request";
    public const string IdempotencyKeyRequiredCode = "booking.idempotency_key_required";
    public const string IdempotencyKeyConflictCode = "booking.idempotency_key_conflict";
    public const string VerificationRequiredCode = "booking.verification_required";
    public const string VerificationAlreadyUsedCode = "booking.verification_already_used";
    public const string SlotNotBookableCode = "booking.slot_not_bookable";
    public const string SlotUnavailableCode = "booking.slot_unavailable";
    public const string BookingUnavailableCode = "booking.booking_unavailable";
    public const string TemporarilyUnavailableCode = "booking.temporarily_unavailable";
    public const string ImmediateSameDayOnlyCode = "booking.immediate_booking_same_day_only";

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

    /// <summary>EDHR-002B staff booking record choice. No names, record numbers or counts.</summary>
    public static ProblemHttpResult ForPatientRefusal(DentalClinic.Modules.Patients.Contracts.StaffPatientOutcome reason) => reason switch
    {
        DentalClinic.Modules.Patients.Contracts.StaffPatientOutcome.SelectionRequired =>
            Problem(StatusCodes.Status409Conflict, "patients.selection_required", "Choose a patient record.",
                "More than one record uses this phone number. Look up the phone and choose the record."),
        DentalClinic.Modules.Patients.Contracts.StaffPatientOutcome.PatientNotFound =>
            Problem(StatusCodes.Status404NotFound, "patients.not_found", "Patient record not found.", "The selected record does not exist."),
        DentalClinic.Modules.Patients.Contracts.StaffPatientOutcome.DuplicateAcknowledgementRequired =>
            Problem(StatusCodes.Status409Conflict, "patients.duplicate_acknowledgement_required", "Confirm the new record.",
                "Other records use this phone number. Confirm that a separate record is needed."),
        DentalClinic.Modules.Patients.Contracts.StaffPatientOutcome.PhoneSharingNotEnabled =>
            Problem(StatusCodes.Status409Conflict, "patients.phone_sharing_not_enabled", "Phone sharing is not enabled.",
                "This phone number already belongs to another record, and sharing a phone between records is not enabled."),
        DentalClinic.Modules.Patients.Contracts.StaffPatientOutcome.RecordQuarantined =>
            Problem(StatusCodes.Status409Conflict, "patients.record_quarantined", "Record is quarantined.",
                "No new phone access can be granted to a quarantined record."),
        // EDHR-002C: nothing new is filed under a merged record; staff book its canonical record instead.
        DentalClinic.Modules.Patients.Contracts.StaffPatientOutcome.RecordMerged =>
            Problem(StatusCodes.Status409Conflict, "patients.record_merged", "Record was merged.",
                "This record was merged into another record. Look up the phone or record number and choose the current record."),
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    public static ProblemHttpResult InvalidAppointmentRequest(IDictionary<string, string[]> errors) =>
        Problem(StatusCodes.Status400BadRequest, InvalidAppointmentRequestCode, "Invalid booking request.",
            "One or more fields are missing or malformed.", new() { ["errors"] = errors });

    public static ProblemHttpResult IdempotencyKeyRequired() =>
        Problem(StatusCodes.Status400BadRequest, IdempotencyKeyRequiredCode, "Idempotency-Key header required.",
            "Send a unique Idempotency-Key header (16-100 characters: letters, digits, '-' or '_') and reuse it only to retry the same request.");

    /// <summary>Maps a command failure to its (status, code) pair. Each pair is pinned by a contract test.</summary>
    public static ProblemHttpResult For(BookingFailure failure) => failure switch
    {
        BookingFailure.BookingUnavailable => Problem(StatusCodes.Status503ServiceUnavailable, BookingUnavailableCode,
            "Online booking is not available.", "Online booking is not enabled on this server."),
        BookingFailure.VerificationRequired => Problem(StatusCodes.Status401Unauthorized, VerificationRequiredCode,
            "Phone verification required.", "The verification is missing, invalid or expired. Verify the phone number again."),
        BookingFailure.IdempotencyKeyConflict => Problem(StatusCodes.Status409Conflict, IdempotencyKeyConflictCode,
            "Idempotency key already used.", "This Idempotency-Key was used for a different request. Use a new key for a new request."),
        BookingFailure.VerificationAlreadyUsed => Problem(StatusCodes.Status409Conflict, VerificationAlreadyUsedCode,
            "Verification already used.", "This phone verification was already used for a booking. Verify again to book another appointment."),
        BookingFailure.DoctorNotFound => DoctorNotFound(),
        BookingFailure.ServiceNotFound => ServiceNotFound(),
        BookingFailure.ServiceNotOffered => ServiceNotOfferedByDoctor(),
        BookingFailure.DateInPast => Problem(StatusCodes.Status422UnprocessableEntity, DateInPastCode,
            "Date is in the past.", "The requested start is on a clinic-local date before today."),
        BookingFailure.DateBeyondWindow => Problem(StatusCodes.Status422UnprocessableEntity, DateBeyondWindowCode,
            "Date is outside the booking window.", "The requested start is later than the last bookable date."),
        BookingFailure.SlotNotBookable => Problem(StatusCodes.Status422UnprocessableEntity, SlotNotBookableCode,
            "Time is not bookable.", "The requested start is not an available start time for this doctor and service. Choose a time from the current availability."),
        BookingFailure.SlotUnavailable => Problem(StatusCodes.Status409Conflict, SlotUnavailableCode,
            "Time no longer available.", "This time was just booked or blocked. Choose another time."),
        BookingFailure.TemporarilyUnavailable => Problem(StatusCodes.Status503ServiceUnavailable, TemporarilyUnavailableCode,
            "Please try again.", "The booking could not be completed because of a temporary conflict. Retry with the same Idempotency-Key."),
        BookingFailure.ImmediateBookingNotSameDay => Problem(StatusCodes.Status422UnprocessableEntity, ImmediateSameDayOnlyCode,
            "Immediate booking is same-day only.", "An immediate staff booking must start later today (clinic-local). Use a normal booking for other days."),
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Unmapped booking failure."),
    };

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
