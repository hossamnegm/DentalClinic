namespace DentalClinic.Modules.Clinic.Contracts;

/// <summary>
/// EDHR-002A: existence and activity of one doctor, for IdentityAccess (validating a staff–doctor link) and Booking
/// (a doctor-role account may manage calendar blocks only while its linked doctor is ACTIVE). Implemented by Clinic,
/// which owns <c>clinic.doctors</c>; callers never read Clinic tables.
/// </summary>
/// <remarks>
/// A reader that must stay consistent with a concurrent doctor (de)activation until its own commit holds the doctor's
/// <see cref="ClinicScheduleLock"/> in SHARED mode first: activation changes take it exclusively.
/// </remarks>
public interface IClinicDoctorStatusReader
{
    Task<ClinicDoctorStatus> GetDoctorStatusAsync(Guid doctorId, CancellationToken cancellationToken);
}

public enum ClinicDoctorStatus
{
    NotFound = 0,
    Active = 1,
    Inactive = 2,
}
