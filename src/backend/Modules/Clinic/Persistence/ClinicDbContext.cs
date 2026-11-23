using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Clinic.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DentalClinic.Modules.Clinic.Persistence;

/// <summary>
/// Clinic-owned persistence: PostgreSQL schema <c>clinic</c>, snake_case names (DEC-011).
/// Only the Clinic module uses this context; other modules get Clinic data through Clinic contracts.
/// </summary>
/// <remarks>
/// The working-hours overlap invariant (exclusion constraint) and its range type are created by raw SQL in
/// the migration, because EF Core cannot model exclusion constraints. See migration <c>InitialClinicSchema</c>.
/// </remarks>
internal sealed class ClinicDbContext(DbContextOptions<ClinicDbContext> options) : DbContext(options)
{
    public const string Schema = "clinic";

    public DbSet<Doctor> Doctors => Set<Doctor>();

    public DbSet<Service> Services => Set<Service>();

    public DbSet<DoctorService> DoctorServices => Set<DoctorService>();

    public DbSet<DoctorWorkingHours> DoctorWorkingHours => Set<DoctorWorkingHours>();

    public DbSet<DoctorScheduleException> DoctorScheduleExceptions => Set<DoctorScheduleException>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<Doctor>(doctor =>
        {
            doctor.ToTable("doctors", t =>
                t.HasCheckConstraint("ck_doctors_name_not_blank", "length(btrim(name)) > 0"));
            doctor.HasKey(d => d.Id);
            doctor.Property(d => d.Id).ValueGeneratedNever();
            doctor.Property(d => d.Name).HasMaxLength(Doctor.NameMaxLength).IsRequired();
            doctor.Property(d => d.IsActive).IsRequired();
        });

        modelBuilder.Entity<Service>(service =>
        {
            service.ToTable("services", t =>
            {
                t.HasCheckConstraint("ck_services_name_not_blank", "length(btrim(name)) > 0");
                t.HasCheckConstraint("ck_services_duration_minutes_positive", "duration_minutes > 0");
                t.HasCheckConstraint("ck_services_buffer_minutes_non_negative", "buffer_minutes >= 0");
                t.HasCheckConstraint("ck_services_price_non_negative", "price IS NULL OR price >= 0");
            });
            service.HasKey(s => s.Id);
            service.Property(s => s.Id).ValueGeneratedNever();
            service.Property(s => s.Name).HasMaxLength(Service.NameMaxLength).IsRequired();
            service.Property(s => s.DurationMinutes).IsRequired();
            service.Property(s => s.BufferMinutes).IsRequired();
            service.Property(s => s.Price).HasPrecision(12, 2);
            service.Property(s => s.IsActive).IsRequired();
        });

        modelBuilder.Entity<DoctorService>(link =>
        {
            link.ToTable("doctor_services");
            link.HasKey(ds => new { ds.DoctorId, ds.ServiceId });
            // Deleting a doctor/service that is still referenced is refused: use deactivation instead.
            link.HasOne(ds => ds.Doctor).WithMany().HasForeignKey(ds => ds.DoctorId).OnDelete(DeleteBehavior.Restrict);
            link.HasOne(ds => ds.Service).WithMany().HasForeignKey(ds => ds.ServiceId).OnDelete(DeleteBehavior.Restrict);
            link.HasIndex(ds => ds.ServiceId);
        });

        modelBuilder.Entity<DoctorWorkingHours>(hours =>
        {
            hours.ToTable("doctor_working_hours", t =>
            {
                t.HasCheckConstraint("ck_doctor_working_hours_weekday_range", "weekday BETWEEN 0 AND 6");
                t.HasCheckConstraint("ck_doctor_working_hours_start_before_end", "start_local_time < end_local_time");
            });
            hours.HasKey(h => h.Id);
            hours.Property(h => h.Id).ValueGeneratedNever();
            hours.Property(h => h.Weekday).HasConversion<short>().IsRequired();
            hours.Property(h => h.StartLocalTime).IsRequired();
            hours.Property(h => h.EndLocalTime).IsRequired();
            hours.HasOne<Doctor>().WithMany().HasForeignKey(h => h.DoctorId).OnDelete(DeleteBehavior.Restrict);
            hours.HasIndex(h => new { h.DoctorId, h.Weekday });
        });

        modelBuilder.Entity<DoctorScheduleException>(exception =>
        {
            exception.ToTable("doctor_schedule_exceptions", t =>
            {
                t.HasCheckConstraint("ck_doctor_schedule_exceptions_kind", "kind IN ('closed')");
                t.HasCheckConstraint(
                    "ck_doctor_schedule_exceptions_period",
                    "(start_local_time IS NULL AND end_local_time IS NULL) OR " +
                    "(start_local_time IS NOT NULL AND end_local_time IS NOT NULL AND start_local_time < end_local_time)");
            });
            exception.HasKey(e => e.Id);
            exception.Property(e => e.Id).ValueGeneratedNever();
            exception.Property(e => e.LocalDate).IsRequired();
            exception.Property(e => e.Kind).HasConversion(KindConverter).HasMaxLength(32).IsRequired();
            exception.Property(e => e.Reason).HasMaxLength(DoctorScheduleException.ReasonMaxLength);
            exception.HasOne<Doctor>().WithMany().HasForeignKey(e => e.DoctorId).OnDelete(DeleteBehavior.Restrict);
            exception.HasIndex(e => new { e.DoctorId, e.LocalDate });
        });

        modelBuilder.UseSnakeCaseNames();
    }

    private static readonly ValueConverter<ScheduleExceptionKind, string> KindConverter =
        new(kind => KindToDatabase(kind), value => KindFromDatabase(value));

    private static string KindToDatabase(ScheduleExceptionKind kind) => kind switch
    {
        ScheduleExceptionKind.Closed => "closed",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown schedule exception kind."),
    };

    private static ScheduleExceptionKind KindFromDatabase(string value) => value switch
    {
        "closed" => ScheduleExceptionKind.Closed,
        _ => throw new InvalidOperationException($"Unknown schedule exception kind '{value}'."),
    };
}
