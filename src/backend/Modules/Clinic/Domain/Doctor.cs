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

    public Doctor(string name, string? provisioningKey = null)
    {
        Id = Guid.CreateVersion7();
        Name = ClinicGuard.RequiredName(name, NameMaxLength, nameof(name));
        IsActive = true;
        ProvisioningKey = provisioningKey is null ? null : ClinicGuard.ProvisioningKey(provisioningKey);
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; }

    public bool IsActive { get; private set; }

    /// <summary>
    /// Stable reconciliation key of the owner-approved clinic profile (MVP-013), e.g. <c>doctor.ahmed-hashem</c>; null for
    /// rows created in the admin UI. Unique when set. Only the provisioning command sets it, never the admin API.
    /// </summary>
    public string? ProvisioningKey { get; private set; }

    /// <summary>Optimistic concurrency version for staff edits (MVP-007); +1 on every change.</summary>
    public int Version { get; private set; } = 1;

    public void Deactivate()
    {
        IsActive = false;
        Version++;
    }

    public void Activate()
    {
        IsActive = true;
        Version++;
    }

    /// <summary>Links an existing row to the approved profile (explicit operator adoption). Values are not changed.</summary>
    public void AdoptProvisioningKey(string key)
    {
        if (ProvisioningKey is not null)
        {
            throw new InvalidOperationException("This doctor is already linked to a provisioning key.");
        }

        ProvisioningKey = ClinicGuard.ProvisioningKey(key);
        Version++;
    }

    public void Rename(string name)
    {
        Name = ClinicGuard.RequiredName(name, NameMaxLength, nameof(name));
        Version++;
    }
}
