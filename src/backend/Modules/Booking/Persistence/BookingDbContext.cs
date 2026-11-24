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
/// MVP-004 adds appointments, idempotency records and the transactional outbox (migration
/// <c>AddAppointmentsIdempotencyOutbox</c>); all are written by one transaction in <c>CreateAppointmentHandler</c>.
/// </remarks>
internal sealed class BookingDbContext(DbContextOptions<BookingDbContext> options) : DbContext(options)
{
    public const string Schema = "booking";

    public DbSet<CalendarEntry> CalendarEntries => Set<CalendarEntry>();

    public DbSet<Appointment> Appointments => Set<Appointment>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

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

        modelBuilder.Entity<Appointment>(appointment =>
        {
            appointment.ToTable("appointments", t =>
            {
                t.HasCheckConstraint("ck_appointments_status", "status IN ('confirmed')");
                t.HasCheckConstraint("ck_appointments_end_after_start", "end_at_utc > start_at_utc");
                t.HasCheckConstraint("ck_appointments_duration", "duration_minutes > 0 AND buffer_minutes >= 0");
                t.HasCheckConstraint("ck_appointments_reference_format", $"reference ~ '{BookingReference.DatabasePattern}'");
            });
            appointment.HasKey(a => a.Id);
            appointment.Property(a => a.Id).ValueGeneratedNever();
            appointment.Property(a => a.Reference).HasMaxLength(16).IsRequired();
            appointment.Property(a => a.Status).HasConversion(StatusConverter).HasMaxLength(32).IsRequired();
            appointment.Property(a => a.StartAtUtc).HasColumnType("timestamp with time zone");
            appointment.Property(a => a.EndAtUtc).HasColumnType("timestamp with time zone");
            appointment.Property(a => a.TimeZoneId).HasMaxLength(64).IsRequired();
            appointment.Property(a => a.CreatedAtUtc).HasColumnType("timestamp with time zone");
            appointment.Property(a => a.UpdatedAtUtc).HasColumnType("timestamp with time zone");
            appointment.HasIndex(a => a.Reference).IsUnique();
            appointment.HasIndex(a => a.VerificationProofId).IsUnique(); // a verification proof books at most once
            appointment.HasIndex(a => a.CalendarEntryId).IsUnique();
            appointment.HasIndex(a => new { a.DoctorId, a.StartAtUtc });
            appointment.HasIndex(a => new { a.PatientId, a.CreatedAtUtc });
            appointment.HasOne<CalendarEntry>().WithMany().HasForeignKey(a => a.CalendarEntryId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IdempotencyRecord>(record =>
        {
            record.ToTable("idempotency_records", t =>
            {
                t.HasCheckConstraint("ck_idempotency_records_key_format", "key ~ '^[A-Za-z0-9_-]{16,100}$'");
                t.HasCheckConstraint("ck_idempotency_records_fingerprint_length", "octet_length(request_fingerprint) = 32");
                t.HasCheckConstraint("ck_idempotency_records_expiry", "expires_at_utc > created_at_utc");
            });
            record.HasKey(r => r.Id);
            record.Property(r => r.Id).ValueGeneratedNever();
            record.Property(r => r.Key).HasMaxLength(100).IsRequired();
            record.Property(r => r.RequestFingerprint).IsRequired();
            record.Property(r => r.ResponseBody).HasColumnType("jsonb").IsRequired();
            record.Property(r => r.CreatedAtUtc).HasColumnType("timestamp with time zone");
            record.Property(r => r.ExpiresAtUtc).HasColumnType("timestamp with time zone");
            record.HasIndex(r => r.Key).IsUnique();
            record.HasIndex(r => r.AppointmentId).IsUnique();
            record.HasIndex(r => r.ExpiresAtUtc);
            record.HasOne<Appointment>().WithMany().HasForeignKey(r => r.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OutboxMessage>(message =>
        {
            message.ToTable("outbox_messages", t =>
            {
                t.HasCheckConstraint("ck_outbox_messages_status", "status IN ('pending', 'processing', 'sent', 'failed')");
                t.HasCheckConstraint("ck_outbox_messages_attempts", "attempts >= 0");
            });
            message.HasKey(m => m.Id);
            message.Property(m => m.Id).ValueGeneratedNever();
            message.Property(m => m.Type).HasMaxLength(100).IsRequired();
            message.Property(m => m.DeduplicationKey).HasMaxLength(200).IsRequired();
            message.Property(m => m.Payload).HasColumnType("jsonb").IsRequired();
            message.Property(m => m.Status).HasConversion(OutboxStatusConverter).HasMaxLength(16).IsRequired();
            message.Property(m => m.LockedBy).HasMaxLength(100);
            message.Property(m => m.LastError).HasMaxLength(500);
            message.Property(m => m.OccurredAtUtc).HasColumnType("timestamp with time zone");
            message.Property(m => m.NextAttemptAtUtc).HasColumnType("timestamp with time zone");
            message.Property(m => m.LockedUntilUtc).HasColumnType("timestamp with time zone");
            message.Property(m => m.ProcessedAtUtc).HasColumnType("timestamp with time zone");
            message.HasIndex(m => m.DeduplicationKey).IsUnique();
            message.HasIndex(m => new { m.Status, m.NextAttemptAtUtc });
        });

        modelBuilder.UseSnakeCaseNames();
    }

    private static readonly ValueConverter<CalendarEntryKind, string> KindConverter =
        new(kind => KindToDatabase(kind), value => KindFromDatabase(value));

    private static readonly ValueConverter<AppointmentStatus, string> StatusConverter = new(
        status => StatusToDatabase(status),
        value => StatusFromDatabase(value));

    private static string StatusToDatabase(AppointmentStatus status) => status switch
    {
        AppointmentStatus.Confirmed => "confirmed",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    private static AppointmentStatus StatusFromDatabase(string value) => value switch
    {
        "confirmed" => AppointmentStatus.Confirmed,
        _ => throw new InvalidOperationException($"Unknown appointment status '{value}'."),
    };

    private static readonly ValueConverter<OutboxStatus, string> OutboxStatusConverter = new(
        status => OutboxStatusToDatabase(status),
        value => OutboxStatusFromDatabase(value));

    internal static string OutboxStatusToDatabase(OutboxStatus status) => status switch
    {
        OutboxStatus.Pending => "pending",
        OutboxStatus.Processing => "processing",
        OutboxStatus.Sent => "sent",
        OutboxStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    private static OutboxStatus OutboxStatusFromDatabase(string value) => value switch
    {
        "pending" => OutboxStatus.Pending,
        "processing" => OutboxStatus.Processing,
        "sent" => OutboxStatus.Sent,
        "failed" => OutboxStatus.Failed,
        _ => throw new InvalidOperationException($"Unknown outbox status '{value}'."),
    };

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
