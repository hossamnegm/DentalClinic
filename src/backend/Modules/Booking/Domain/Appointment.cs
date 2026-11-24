using System.Security.Cryptography;

namespace DentalClinic.Modules.Booking.Domain;

/// <summary>
/// A booked appointment. Created only by <c>POST /api/appointments</c>, in the same transaction as its calendar
/// entry, its idempotency record and its outbox message. The booked duration and buffer are copied from the
/// service at booking time and never change afterwards.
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

    /// <summary>The verification proof spent on this appointment. Unique: a proof books at most one appointment.</summary>
    public Guid VerificationProofId { get; private set; }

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
}

/// <summary>Only <c>Confirmed</c> exists in this slice; the rest of the state machine arrives with check-in/cancel.</summary>
internal enum AppointmentStatus
{
    Confirmed = 1,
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
