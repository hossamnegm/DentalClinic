namespace DentalClinic.Modules.Booking.Contracts;

/// <summary>
/// EDHR-002C (FR-PAT-06): booking facts of a bounded set of patient records, in ONE query (never one call per row).
/// Nonclinical and operational only: counts and times, no service, doctor or note. Records are matched by the immutable
/// <c>appointments.patient_id</c> they were filed under; a merge moves no appointment, so callers pass every record of a
/// cluster when they want the cluster's facts.
/// </summary>
public interface IPatientAppointmentSummaryReader
{
    /// <summary>Max ids per call (a directory page is at most 50).</summary>
    const int MaxPatientsPerCall = 50;

    /// <summary>One summary per requested id (zeros and nulls when the record has no appointment).</summary>
    Task<IReadOnlyList<PatientAppointmentSummary>> GetAsync(IReadOnlyCollection<Guid> patientIds, DateTime nowUtc, CancellationToken cancellationToken);
}

/// <param name="Appointments">Every appointment filed under the record, any status.</param>
/// <param name="Upcoming">Confirmed or checked in, starting after now.</param>
/// <param name="LastVisitStartUtc">Start of the latest completed appointment.</param>
/// <param name="NextAppointmentStartUtc">Start of the earliest future confirmed appointment.</param>
/// <param name="LatestCreatedAtUtc">When the newest appointment of the record was created (merge reversal review).</param>
public sealed record PatientAppointmentSummary(
    Guid PatientId, int Appointments, int Upcoming, DateTime? LastVisitStartUtc, DateTime? NextAppointmentStartUtc, DateTime? LatestCreatedAtUtc);
