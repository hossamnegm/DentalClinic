using System.Security.Cryptography;

namespace DentalClinic.Modules.Booking.Domain;

/// <summary>
/// A booked appointment. Created by <c>POST /api/appointments</c> (patient, OTP proof) or, MVP-010, by
/// <c>POST /api/admin/appointments</c> (staff, no proof), in the same transaction as its calendar entry, its
/// idempotency/audit record and its outbox message. The booked duration and buffer are copied from the service at
/// booking time and never change afterwards. <see cref="Source"/>, <see cref="CreatedByStaffId"/> and
/// <see cref="VerificationProofId"/> are fixed at creation (CHECK + immutability trigger).
/// </summary>
internal sealed class Appointment
{
    private Appointment()
    {
    }

    public Appointment(
        Guid id,
        string reference,
        Guid patientId,
        Guid verificationProofId,
        Guid doctorId,
        Guid serviceId,
        Guid calendarEntryId,
        DateTime startAtUtc,
        DateTime endAtUtc,
        int durationMinutes,
        int bufferMinutes,
        string timeZoneId,
        DateTime createdAtUtc)
    {
        Source = AppointmentSource.Patient;
        Id = id;
        Reference = reference;
        PatientId = patientId;
        VerificationProofId = verificationProofId;
        DoctorId = doctorId;
        ServiceId = serviceId;
        CalendarEntryId = calendarEntryId;
        Status = AppointmentStatus.Confirmed;
        StartAtUtc = startAtUtc;
        EndAtUtc = endAtUtc;
        DurationMinutes = durationMinutes;
        BufferMinutes = bufferMinutes;
        TimeZoneId = timeZoneId;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    /// <summary>Public, non-guessable booking reference, e.g. <c>DC-7KQ2M-X9D4P</c> (50 random bits).</summary>
    public string Reference { get; private set; } = string.Empty;

    public Guid PatientId { get; private set; }

    /// <summary>
    /// The verification proof spent on this appointment (patient source only). Unique: a proof books at most one
    /// appointment. Null exactly for staff-created appointments: no proof is ever invented for them.
    /// </summary>
    public Guid? VerificationProofId { get; private set; }

    public AppointmentSource Source { get; private set; }

    /// <summary>The authenticated staff account that created it (staff source only).</summary>
    public Guid? CreatedByStaffId { get; private set; }

    public Guid DoctorId { get; private set; }

    public Guid ServiceId { get; private set; }

    public Guid CalendarEntryId { get; private set; }

    public AppointmentStatus Status { get; private set; }

    public DateTime StartAtUtc { get; private set; }

    /// <summary>Exclusive end of the occupied interval (duration + buffer).</summary>
    public DateTime EndAtUtc { get; private set; }

    public int DurationMinutes { get; private set; }

    public int BufferMinutes { get; private set; }

    /// <summary>IANA zone used to validate the booking (for audit and display).</summary>
    public string TimeZoneId { get; private set; } = string.Empty;

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }

    /// <summary>Optimistic concurrency version: 1 at booking, +1 on every staff change (expected by admin commands).</summary>
    public int Version { get; private set; } = 1;

    /// <summary>MVP-010: a confirmed appointment created by staff for a registered patient (no OTP proof).</summary>
    public static Appointment CreateByStaff(
        Guid id, string reference, Guid patientId, Guid staffAccountId, Guid doctorId, Guid serviceId, Guid calendarEntryId,
        DateTime startAtUtc, DateTime endAtUtc, int durationMinutes, int bufferMinutes, string timeZoneId, DateTime createdAtUtc) =>
        new()
        {
            Id = id,
            Reference = reference,
            PatientId = patientId,
            VerificationProofId = null,
            Source = AppointmentSource.Staff,
            CreatedByStaffId = staffAccountId,
            DoctorId = doctorId,
            ServiceId = serviceId,
            CalendarEntryId = calendarEntryId,
            Status = AppointmentStatus.Confirmed,
            StartAtUtc = startAtUtc,
            EndAtUtc = endAtUtc,
            DurationMinutes = durationMinutes,
            BufferMinutes = bufferMinutes,
            TimeZoneId = timeZoneId,
            CreatedAtUtc = createdAtUtc,
            UpdatedAtUtc = createdAtUtc,
        };

    /// <summary>Applies an allowed status change (see <see cref="AppointmentTransitions"/>); bumps the version.</summary>
    public void ChangeStatus(AppointmentStatus target, DateTime nowUtc)
    {
        if (!AppointmentTransitions.IsAllowed(Status, target))
        {
            throw new InvalidOperationException($"Transition {Status} -> {target} is not allowed.");
        }

        Status = target;
        Touch(nowUtc);
    }

    /// <summary>
    /// Moves a confirmed appointment; duration and buffer stay the booked snapshot. <paramref name="timeZoneId"/> is the
    /// clinic zone the new interval was validated in: <see cref="TimeZoneId"/> always describes the CURRENT interval
    /// (DEC-019), and the previous zone is kept in the history row.
    /// </summary>
    public void Reschedule(DateTime startAtUtc, DateTime endAtUtc, string timeZoneId, DateTime nowUtc)
    {
        if (Status != AppointmentStatus.Confirmed)
        {
            throw new InvalidOperationException("Only confirmed appointments can be rescheduled.");
        }

        StartAtUtc = startAtUtc;
        EndAtUtc = endAtUtc;
        TimeZoneId = timeZoneId;
        Touch(nowUtc);
    }

    private void Touch(DateTime nowUtc)
    {
        UpdatedAtUtc = nowUtc;
        Version++;
    }
}

/// <summary>Who created an appointment (MVP-010, DEC-023). Rows created before MVP-010 are all <see cref="Patient"/>.</summary>
internal enum AppointmentSource
{
    /// <summary>The patient booked online with a verified phone (OTP proof).</summary>
    Patient = 1,

    /// <summary>Clinic staff booked it from the admin portal (staff session; no OTP proof).</summary>
    Staff = 2,
}

/// <summary>Only <c>Confirmed</c> exists in this slice; the rest of the state machine arrives with check-in/cancel.</summary>
internal enum AppointmentStatus
{
    Confirmed = 1,
    CheckedIn = 2,
    InProgress = 3,
    Completed = 4,
    Cancelled = 5,
    // NoShow is deliberately absent: its timing rule is an owner decision (DEC-019).
}

/// <summary>
/// Proposed technical transition matrix (DEC-019, pending owner approval). Forward-only, no rewinds; Completed and
/// Cancelled are terminal. Cancellation is allowed only before treatment starts (Confirmed, CheckedIn).
/// </summary>
internal static class AppointmentTransitions
{
    private static readonly Dictionary<AppointmentStatus, AppointmentStatus[]> Allowed = new()
    {
        [AppointmentStatus.Confirmed] = [AppointmentStatus.CheckedIn, AppointmentStatus.Cancelled],
        [AppointmentStatus.CheckedIn] = [AppointmentStatus.InProgress, AppointmentStatus.Cancelled],
        [AppointmentStatus.InProgress] = [AppointmentStatus.Completed],
        [AppointmentStatus.Completed] = [],
        [AppointmentStatus.Cancelled] = [],
    };

    public static bool IsAllowed(AppointmentStatus from, AppointmentStatus to) => Allowed[from].Contains(to);

    public static IReadOnlyList<AppointmentStatus> From(AppointmentStatus from) => Allowed[from];

    public static bool IsTerminal(AppointmentStatus status) => Allowed[status].Length == 0;

    public static string ToApi(AppointmentStatus status) => status switch
    {
        AppointmentStatus.Confirmed => "confirmed",
        AppointmentStatus.CheckedIn => "checked_in",
        AppointmentStatus.InProgress => "in_progress",
        AppointmentStatus.Completed => "completed",
        AppointmentStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static AppointmentStatus? FromApi(string? value) => value switch
    {
        "confirmed" => AppointmentStatus.Confirmed,
        "checked_in" => AppointmentStatus.CheckedIn,
        "in_progress" => AppointmentStatus.InProgress,
        "completed" => AppointmentStatus.Completed,
        "cancelled" => AppointmentStatus.Cancelled,
        _ => null,
    };
}

/// <summary>Booking references: Crockford base32 (no I, L, O, U), 10 random characters.</summary>
internal static class BookingReference
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public const string DatabasePattern = "^DC-[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z]{5}$";

    public static string Create()
    {
        Span<char> chars = stackalloc char[10];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return $"DC-{chars[..5]}-{chars[5..]}";
    }
}

/// <summary>
/// Append-only creation audit and idempotency record of one staff-created appointment (MVP-010, DEC-023): who created
/// it (server-derived staff account), for which patient, whether that patient was created or reused, and the
/// (staff, Idempotency-Key) with a SHA-256 request fingerprint. No name or phone is stored. Written in the booking
/// transaction; the database rejects UPDATE/DELETE and checks it matches its staff-source appointment. Kept with the
/// appointment (no expiry), so an exact retry always replays instead of booking twice.
/// </summary>
internal sealed class StaffBookingRecord
{
    public const string PatientCreated = "created";
    public const string PatientReused = "reused";

    private StaffBookingRecord()
    {
    }

    public StaffBookingRecord(
        Guid id, Guid appointmentId, Guid staffAccountId, string idempotencyKey, byte[] requestFingerprint, Guid patientId,
        string patientRegistration, DateTime createdAtUtc)
    {
        Id = id;
        AppointmentId = appointmentId;
        StaffAccountId = staffAccountId;
        IdempotencyKey = idempotencyKey;
        RequestFingerprint = requestFingerprint;
        PatientId = patientId;
        PatientRegistration = patientRegistration;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid AppointmentId { get; private set; }

    public Guid StaffAccountId { get; private set; }

    public string IdempotencyKey { get; private set; } = string.Empty;

    /// <summary>SHA-256 of the canonical request (doctor, service, start, phone, name): no plaintext PII.</summary>
    public byte[] RequestFingerprint { get; private set; } = [];

    public Guid PatientId { get; private set; }

    /// <summary><see cref="PatientCreated"/> or <see cref="PatientReused"/> (existing patient, stored name kept).</summary>
    public string PatientRegistration { get; private set; } = string.Empty;

    public DateTime CreatedAtUtc { get; private set; }
}
