using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Booking.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DentalClinic.Modules.Booking.Persistence;

/// <summary>
/// Booking-owned persistence: PostgreSQL schema <c>booking</c>, snake_case names (DEC-011).
/// Only the Booking module uses this context. Clinic data is read through <c>IClinicScheduleReader</c>.
/// </summary>
/// <remarks>
/// The non-overlap invariant (partial GiST exclusion constraint on active entries) is created by raw SQL in
/// migration <c>InitialBookingSchema</c>, because EF Core cannot model exclusion constraints.
/// </remarks>
internal sealed class BookingDbContext(DbContextOptions<BookingDbContext> options) : DbContext(options)
{
    public const string Schema = "booking";

    public DbSet<CalendarEntry> CalendarEntries => Set<CalendarEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<CalendarEntry>(entry =>
        {
            entry.ToTable("calendar_entries", t =>
            {
                t.HasCheckConstraint("ck_calendar_entries_end_after_start", "end_at_utc > start_at_utc");
                t.HasCheckConstraint("ck_calendar_entries_kind", "kind IN ('appointment', 'block')");
            });
            entry.HasKey(e => e.Id);
            entry.Property(e => e.Id).ValueGeneratedNever();
            entry.Property(e => e.DoctorId).IsRequired();
            entry.Property(e => e.Kind).HasConversion(KindConverter).HasMaxLength(32).IsRequired();
            entry.Property(e => e.StartAtUtc).HasColumnType("timestamp with time zone").IsRequired();
            entry.Property(e => e.EndAtUtc).HasColumnType("timestamp with time zone").IsRequired();
            entry.Property(e => e.IsActive).IsRequired();
            entry.Property(e => e.CreatedAtUtc).HasColumnType("timestamp with time zone").IsRequired();
            entry.Property(e => e.UpdatedAtUtc).HasColumnType("timestamp with time zone").IsRequired();

            // Availability reads one doctor's entries around one day.
            entry.HasIndex(e => new { e.DoctorId, e.StartAtUtc });
        });

        modelBuilder.UseSnakeCaseNames();
    }

    private static readonly ValueConverter<CalendarEntryKind, string> KindConverter =
        new(kind => KindToDatabase(kind), value => KindFromDatabase(value));

    private static string KindToDatabase(CalendarEntryKind kind) => kind switch
    {
        CalendarEntryKind.Appointment => "appointment",
        CalendarEntryKind.Block => "block",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown calendar entry kind."),
    };

    private static CalendarEntryKind KindFromDatabase(string value) => value switch
    {
        "appointment" => CalendarEntryKind.Appointment,
        "block" => CalendarEntryKind.Block,
        _ => throw new InvalidOperationException($"Unknown calendar entry kind '{value}'."),
    };
}
