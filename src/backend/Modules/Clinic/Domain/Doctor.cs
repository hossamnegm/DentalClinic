namespace DentalClinic.Modules.Clinic.Domain;

/// <summary>
/// A doctor who can be booked. One doctor is active today; the model supports many (DEC-002).
/// Deactivation is non-destructive: the row and its associations are kept.
/// </summary>
internal sealed class Doctor
{
    public const int NameMaxLength = 200;

    private Doctor()
    {
        Name = null!;
    }

    public Doctor(string name)
    {
        Id = Guid.CreateVersion7();
        Name = ClinicGuard.RequiredName(name, NameMaxLength, nameof(name));
        IsActive = true;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; }

    public bool IsActive { get; private set; }

    public void Deactivate() => IsActive = false;

    public void Activate() => IsActive = true;
}
