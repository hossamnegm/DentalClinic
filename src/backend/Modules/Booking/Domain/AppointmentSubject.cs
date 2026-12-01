namespace DentalClinic.Modules.Booking.Domain;

/// <summary>
/// EDHR-002B (M3): whom a visit is actually for, as recorded by staff. Append-only history; the highest sequence is
/// current. It is operational only: it never changes the appointment's booking record, reference, proof or status
/// history, never widens or narrows self-service, and never verifies an identity or links anything clinical. An
/// appointment without a row has an <b>unconfirmed</b> subject. The database refuses rows unless the appointment is
/// confirmed or checked in, and requires a reason when the subject differs from the booking record.
/// </summary>
internal sealed class AppointmentSubject
{
    public const int ReasonMaxLength = 500;

    private AppointmentSubject()
    {
    }

    public AppointmentSubject(Guid appointmentId, int sequence, Guid subjectPatientId, string? reason, Guid staffId, DateTime nowUtc)
    {
        AppointmentId = appointmentId;
        Sequence = sequence;
        SubjectPatientId = subjectPatientId;
        Reason = reason;
        AssignedByStaffId = staffId;
        AssignedAtUtc = nowUtc;
    }

    public Guid AppointmentId { get; private set; }

    public int Sequence { get; private set; }

    /// <summary>Logical reference to a Patients record (no cross-schema foreign key).</summary>
    public Guid SubjectPatientId { get; private set; }

    public string? Reason { get; private set; }

    public Guid AssignedByStaffId { get; private set; }

    public DateTime AssignedAtUtc { get; private set; }
}
