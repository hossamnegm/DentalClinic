namespace DentalClinic.Modules.Clinic.Domain;

/// <summary>Eligibility: the doctor offers the service. Composite key (doctor_id, service_id).</summary>
internal sealed class DoctorService
{
    private DoctorService()
    {
        Doctor = null!;
        Service = null!;
    }

    public DoctorService(Guid doctorId, Guid serviceId)
    {
        DoctorId = doctorId;
        ServiceId = serviceId;
        Doctor = null!;
        Service = null!;
    }

    public Guid DoctorId { get; private set; }

    public Guid ServiceId { get; private set; }

    public Doctor Doctor { get; private set; }

    public Service Service { get; private set; }
}
