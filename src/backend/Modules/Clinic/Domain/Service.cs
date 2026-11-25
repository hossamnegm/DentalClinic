namespace DentalClinic.Modules.Clinic.Domain;

/// <summary>
/// A bookable clinic service. Duration and buffer are configuration values, not invented defaults.
/// Price is optional and has no currency yet (currency/pricing policy is unresolved, PRD).
/// </summary>
internal sealed class Service
{
    public const int NameMaxLength = 200;

    private Service()
    {
        Name = null!;
    }

    public Service(string name, int durationMinutes, int bufferMinutes, decimal? price = null)
    {
        if (durationMinutes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(durationMinutes), durationMinutes, "Duration must be greater than zero.");
        }

        if (bufferMinutes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferMinutes), bufferMinutes, "Buffer cannot be negative.");
        }

        if (price < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(price), price, "Price cannot be negative.");
        }

        Id = Guid.CreateVersion7();
        Name = ClinicGuard.RequiredName(name, NameMaxLength, nameof(name));
        DurationMinutes = durationMinutes;
        BufferMinutes = bufferMinutes;
        Price = price;
        IsActive = true;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; }

    public int DurationMinutes { get; private set; }

    /// <summary>Minutes kept free after the service; part of the occupied interval (docs/BOOKING_WORKFLOW.md).</summary>
    public int BufferMinutes { get; private set; }

    public decimal? Price { get; private set; }

    public bool IsActive { get; private set; }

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

    /// <summary>
    /// Edits the catalog entry. Existing appointments keep their booked duration/buffer snapshot (Booking); a changed
    /// duration or buffer only applies to new bookings and makes affected appointments non-reschedulable (DEC-019).
    /// </summary>
    public void Update(string name, int durationMinutes, int bufferMinutes, decimal? price)
    {
        var checkedName = ClinicGuard.RequiredName(name, NameMaxLength, nameof(name));
        _ = new Service(checkedName, durationMinutes, bufferMinutes, price); // same validation as creation
        Name = checkedName;
        DurationMinutes = durationMinutes;
        BufferMinutes = bufferMinutes;
        Price = price;
        Version++;
    }
}
