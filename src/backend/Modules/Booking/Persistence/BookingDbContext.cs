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

    public DbSet<AppointmentHistoryEntry> AppointmentHistory => Set<AppointmentHistoryEntry>();

    public DbSet<AdminOperationRecord> AdminOperations => Set<AdminOperationRecord>();

    public DbSet<PatientOperationRecord> PatientOperations => Set<PatientOperationRecord>();

    public DbSet<StaffBookingRecord> StaffBookings => Set<StaffBookingRecord>();

    public DbSet<AppointmentSubject> AppointmentSubjects => Set<AppointmentSubject>();

    public DbSet<CalendarBlock> CalendarBlocks => Set<CalendarBlock>();

    public DbSet<CalendarBlockHistoryEntry> CalendarBlockHistory => Set<CalendarBlockHistoryEntry>();

    public DbSet<BookingPolicySettings> BookingPolicy => Set<BookingPolicySettings>();

    public DbSet<BookingPolicyHistoryEntry> BookingPolicyHistory => Set<BookingPolicyHistoryEntry>();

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
                t.HasCheckConstraint("ck_appointments_status", "status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled', 'no_show')");
                t.HasCheckConstraint("ck_appointments_version", "version >= 1");
                t.HasCheckConstraint("ck_appointments_end_after_start", "end_at_utc > start_at_utc");
                t.HasCheckConstraint("ck_appointments_duration", "duration_minutes > 0 AND buffer_minutes >= 0");
                t.HasCheckConstraint("ck_appointments_reference_format", $"reference ~ '{BookingReference.DatabasePattern}'");
                // MVP-010: a patient booking carries its OTP proof and no staff id; a staff booking the reverse. Never both.
                t.HasCheckConstraint("ck_appointments_source",
                    "(source = 'patient' AND verification_proof_id IS NOT NULL AND created_by_staff_id IS NULL) OR " +
                    "(source = 'staff' AND verification_proof_id IS NULL AND created_by_staff_id IS NOT NULL)");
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
            appointment.Property(a => a.Version).HasDefaultValue(1).IsRequired();
            // Default only for rows written by code that predates MVP-010; the CHECK still demands a real proof for them.
            appointment.Property(a => a.Source).HasConversion(SourceConverter).HasMaxLength(16)
                .HasDefaultValue(AppointmentSource.Patient).HasSentinel((AppointmentSource)0).IsRequired();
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

        modelBuilder.Entity<AppointmentHistoryEntry>(history =>
        {
            history.ToTable("appointment_history", t =>
            {
                t.HasCheckConstraint("ck_appointment_history_action", "action IN ('status_changed', 'cancelled', 'rescheduled')");
                t.HasCheckConstraint("ck_appointment_history_from_status", "from_status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled', 'no_show')");
                t.HasCheckConstraint("ck_appointment_history_to_status", "to_status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled', 'no_show')");
                t.HasCheckConstraint("ck_appointment_history_reason", $"reason IS NULL OR char_length(reason) BETWEEN 1 AND {AppointmentHistoryEntry.ReasonMaxLength}");
                t.HasCheckConstraint("ck_appointment_history_intervals", "from_end_at_utc > from_start_at_utc AND to_end_at_utc > to_start_at_utc");
                t.HasCheckConstraint("ck_appointment_history_version", "version_after >= 2");
                // MVP-009: exactly one actor id; a patient can only cancel (never a fabricated staff id).
                t.HasCheckConstraint("ck_appointment_history_actor",
                    "(actor = 'staff' AND staff_account_id IS NOT NULL AND patient_actor_id IS NULL) OR " +
                    "(actor = 'patient' AND staff_account_id IS NULL AND patient_actor_id IS NOT NULL AND action = 'cancelled')");
            });
            history.HasKey(h => h.Id);
            history.Property(h => h.Id).ValueGeneratedNever();
            history.Property(h => h.Action).HasConversion(ActionConverter).HasMaxLength(32).IsRequired();
            history.Property(h => h.FromStatus).HasConversion(StatusConverter).HasMaxLength(32).IsRequired();
            history.Property(h => h.ToStatus).HasConversion(StatusConverter).HasMaxLength(32).IsRequired();
            history.Property(h => h.Reason).HasMaxLength(AppointmentHistoryEntry.ReasonMaxLength);
            history.Property(h => h.Actor).HasConversion(ActorConverter).HasMaxLength(16).IsRequired();
            history.Property(h => h.FromTimeZoneId).HasMaxLength(64).IsRequired();
            history.Property(h => h.ToTimeZoneId).HasMaxLength(64).IsRequired();
            history.Property(h => h.FromStartAtUtc).HasColumnType("timestamp with time zone");
            history.Property(h => h.FromEndAtUtc).HasColumnType("timestamp with time zone");
            history.Property(h => h.ToStartAtUtc).HasColumnType("timestamp with time zone");
            history.Property(h => h.ToEndAtUtc).HasColumnType("timestamp with time zone");
            history.Property(h => h.OccurredAtUtc).HasColumnType("timestamp with time zone");
            history.HasIndex(h => h.OperationId).IsUnique(); // one history row per staff operation
            history.HasIndex(h => new { h.AppointmentId, h.VersionAfter }).IsUnique(); // one change per version
            history.HasOne<Appointment>().WithMany().HasForeignKey(h => h.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AdminOperationRecord>(operation =>
        {
            operation.ToTable("admin_operations", t =>
            {
                t.HasCheckConstraint("ck_admin_operations_key_format", "key ~ '^[A-Za-z0-9_-]{16,100}$'");
                t.HasCheckConstraint("ck_admin_operations_fingerprint_length", "octet_length(request_fingerprint) = 32");
                t.HasCheckConstraint("ck_admin_operations_operation", "operation IN ('status_changed', 'cancelled', 'rescheduled')");
                t.HasCheckConstraint("ck_admin_operations_expiry", "expires_at_utc > created_at_utc");
            });
            operation.HasKey(o => o.Id);
            operation.Property(o => o.Id).ValueGeneratedNever();
            operation.Property(o => o.Key).HasMaxLength(100).IsRequired();
            operation.Property(o => o.Operation).HasConversion(ActionConverter).HasMaxLength(32).IsRequired();
            operation.Property(o => o.RequestFingerprint).IsRequired();
            operation.Property(o => o.ResponseBody).HasColumnType("jsonb").IsRequired();
            operation.Property(o => o.CreatedAtUtc).HasColumnType("timestamp with time zone");
            operation.Property(o => o.ExpiresAtUtc).HasColumnType("timestamp with time zone");
            operation.HasIndex(o => new { o.StaffAccountId, o.Key }).IsUnique();
            operation.HasIndex(o => o.ExpiresAtUtc);
            operation.HasOne<Appointment>().WithMany().HasForeignKey(o => o.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        });

        // MVP-009 patient self-service cancellations (DEC-022).
        modelBuilder.Entity<PatientOperationRecord>(operation =>
        {
            operation.ToTable("patient_operations", t =>
            {
                t.HasCheckConstraint("ck_patient_operations_key_format", "key ~ '^[A-Za-z0-9_-]{16,100}$'");
                t.HasCheckConstraint("ck_patient_operations_fingerprint_length", "octet_length(request_fingerprint) = 32");
                t.HasCheckConstraint("ck_patient_operations_expiry", "expires_at_utc > created_at_utc");
            });
            operation.HasKey(o => o.Id);
            operation.Property(o => o.Id).ValueGeneratedNever();
            operation.Property(o => o.Key).HasMaxLength(100).IsRequired();
            operation.Property(o => o.RequestFingerprint).IsRequired();
            operation.Property(o => o.ResponseBody).HasColumnType("jsonb").IsRequired();
            operation.Property(o => o.CreatedAtUtc).HasColumnType("timestamp with time zone");
            operation.Property(o => o.ExpiresAtUtc).HasColumnType("timestamp with time zone");
            operation.HasIndex(o => new { o.PatientId, o.Key }).IsUnique();
            operation.HasIndex(o => o.AppointmentId).IsUnique(); // one patient cancellation per appointment
            operation.HasIndex(o => o.ExpiresAtUtc);
            operation.HasOne<Appointment>().WithMany().HasForeignKey(o => o.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        });

        // MVP-010 staff-created appointments: append-only creation audit + idempotency (DEC-023).
        modelBuilder.Entity<StaffBookingRecord>(record =>
        {
            record.ToTable("staff_bookings", t =>
            {
                t.HasCheckConstraint("ck_staff_bookings_key_format", "idempotency_key ~ '^[A-Za-z0-9_-]{16,100}$'");
                t.HasCheckConstraint("ck_staff_bookings_fingerprint_length", "octet_length(request_fingerprint) = 32");
                t.HasCheckConstraint("ck_staff_bookings_patient_registration", "patient_registration IN ('created', 'reused')");
                t.HasCheckConstraint("ck_staff_bookings_booking_mode", "booking_mode IN ('regular', 'immediate')");
                t.HasCheckConstraint("ck_staff_bookings_immediate_reason",
                    "(booking_mode = 'regular' AND immediate_reason IS NULL) OR " +
                    "(booking_mode = 'immediate' AND immediate_reason IS NOT NULL AND length(btrim(immediate_reason)) BETWEEN 1 AND 500)");
            });
            record.HasKey(r => r.Id);
            record.Property(r => r.Id).ValueGeneratedNever();
            record.Property(r => r.IdempotencyKey).HasMaxLength(100).IsRequired();
            record.Property(r => r.RequestFingerprint).IsRequired();
            record.Property(r => r.PatientRegistration).HasMaxLength(16).IsRequired();
            record.Property(r => r.CreatedAtUtc).HasColumnType("timestamp with time zone");
            record.Property(r => r.BookingMode).HasMaxLength(16).HasDefaultValue(StaffBookingRecord.RegularMode).IsRequired();
            record.Property(r => r.ImmediateReason).HasMaxLength(StaffBookingRecord.ImmediateReasonMaxLength);
            record.HasIndex(r => r.AppointmentId).IsUnique(); // one creation record per appointment
            record.HasIndex(r => new { r.StaffAccountId, r.IdempotencyKey }).IsUnique();
            record.HasOne<Appointment>().WithMany().HasForeignKey(r => r.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        });

        // MVP-008 manual blocks (DEC-021). The interval is the linked calendar entry's; no cross-schema foreign keys.
        modelBuilder.Entity<CalendarBlock>(b =>
        {
            b.ToTable("calendar_blocks", t =>
            {
                t.HasCheckConstraint("ck_calendar_blocks_reason", $"char_length(reason) BETWEEN 1 AND {CalendarBlock.ReasonMaxLength}");
                t.HasCheckConstraint("ck_calendar_blocks_key_format", "idempotency_key ~ '^[A-Za-z0-9_-]{16,100}$'");
                t.HasCheckConstraint("ck_calendar_blocks_fingerprint_length", "octet_length(request_fingerprint) = 32");
                t.HasCheckConstraint("ck_calendar_blocks_release", "(released_at_utc IS NULL AND released_by_staff_id IS NULL AND version = 1) OR (released_at_utc IS NOT NULL AND released_by_staff_id IS NOT NULL AND version = 2)");
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Reason).HasMaxLength(CalendarBlock.ReasonMaxLength).IsRequired();
            b.Property(x => x.TimeZoneId).HasMaxLength(64).IsRequired();
            b.Property(x => x.IdempotencyKey).HasMaxLength(100).IsRequired();
            b.Property(x => x.RequestFingerprint).IsRequired();
            b.Property(x => x.CreatedAtUtc).HasColumnType("timestamp with time zone");
            b.Property(x => x.ReleasedAtUtc).HasColumnType("timestamp with time zone");
            b.Property(x => x.Version).IsConcurrencyToken();
            b.Ignore(x => x.IsReleased);
            b.HasIndex(x => x.CalendarEntryId).IsUnique();
            b.HasIndex(x => new { x.CreatedByStaffId, x.IdempotencyKey }).IsUnique();
            b.HasIndex(x => x.DoctorId);
            b.HasOne<CalendarEntry>().WithMany().HasForeignKey(x => x.CalendarEntryId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CalendarBlockHistoryEntry>(h =>
        {
            h.ToTable("calendar_block_history", t =>
            {
                t.HasCheckConstraint("ck_calendar_block_history_action", "action IN ('created', 'released')");
                t.HasCheckConstraint("ck_calendar_block_history_version", "version_after IN (1, 2)");
            });
            h.HasKey(x => x.Id);
            h.Property(x => x.Id).ValueGeneratedNever();
            h.Property(x => x.Action).HasMaxLength(16).IsRequired();
            h.Property(x => x.OccurredAtUtc).HasColumnType("timestamp with time zone");
            h.HasIndex(x => new { x.BlockId, x.Action }).IsUnique(); // one created + at most one released: no double-release audit
            h.HasOne<CalendarBlock>().WithMany().HasForeignKey(x => x.BlockId).OnDelete(DeleteBehavior.Restrict);
        });

        // MVP-012 (DEC-024): the single authoritative booking policy + its append-only edit audit. Bounds are
        // BookingPolicyLimits; triggers (migration BookingSettings) enforce version +1 per edit, audit-with-edit and
        // append-only history.
        modelBuilder.Entity<BookingPolicySettings>(p =>
        {
            p.ToTable("booking_policy", t =>
            {
                t.HasCheckConstraint("ck_booking_policy_singleton", $"id = {BookingPolicySettings.SingletonId}");
                t.HasCheckConstraint("ck_booking_policy_time_zone_id", "time_zone_id ~ '^[A-Za-z][A-Za-z0-9_+-]*(/[A-Za-z0-9_+-]+)*$'");
                t.HasCheckConstraint("ck_booking_policy_slot_increment",
                    $"slot_increment_minutes BETWEEN {BookingPolicyLimits.MinSlotIncrementMinutes} AND {BookingPolicyLimits.MaxSlotIncrementMinutes}");
                t.HasCheckConstraint("ck_booking_policy_lead_time",
                    $"minimum_lead_time_minutes BETWEEN {BookingPolicyLimits.MinLeadTimeMinutes} AND {BookingPolicyLimits.MaxLeadTimeMinutes}");
                t.HasCheckConstraint("ck_booking_policy_days_ahead",
                    $"maximum_days_ahead BETWEEN {BookingPolicyLimits.MinDaysAhead} AND {BookingPolicyLimits.MaxDaysAhead}");
                t.HasCheckConstraint("ck_booking_policy_version", "version >= 1");
                // Only the migration baseline (version 1) has no staff actor.
                t.HasCheckConstraint("ck_booking_policy_actor", "updated_by_staff_id IS NOT NULL OR version = 1");
            });
            p.HasKey(x => x.Id);
            p.Property(x => x.Id).ValueGeneratedNever();
            p.Property(x => x.TimeZoneId).HasMaxLength(64).IsRequired();
            p.Property(x => x.UpdatedAtUtc).HasColumnType("timestamp with time zone");
        });

        modelBuilder.Entity<BookingPolicyHistoryEntry>(h =>
        {
            h.ToTable("booking_policy_history", t =>
            {
                t.HasCheckConstraint("ck_booking_policy_history_versions", "from_version >= 1 AND to_version = from_version + 1");
                t.HasCheckConstraint("ck_booking_policy_history_changed",
                    "from_slot_increment_minutes <> to_slot_increment_minutes OR from_minimum_lead_time_minutes <> to_minimum_lead_time_minutes " +
                    "OR from_maximum_days_ahead <> to_maximum_days_ahead");
                t.HasCheckConstraint("ck_booking_policy_history_slot_increment",
                    $"to_slot_increment_minutes BETWEEN {BookingPolicyLimits.MinSlotIncrementMinutes} AND {BookingPolicyLimits.MaxSlotIncrementMinutes}");
                t.HasCheckConstraint("ck_booking_policy_history_lead_time",
                    $"to_minimum_lead_time_minutes BETWEEN {BookingPolicyLimits.MinLeadTimeMinutes} AND {BookingPolicyLimits.MaxLeadTimeMinutes}");
                t.HasCheckConstraint("ck_booking_policy_history_days_ahead",
                    $"to_maximum_days_ahead BETWEEN {BookingPolicyLimits.MinDaysAhead} AND {BookingPolicyLimits.MaxDaysAhead}");
            });
            h.HasKey(x => x.Id);
            h.Property(x => x.Id).ValueGeneratedNever();
            h.Property(x => x.TimeZoneId).HasMaxLength(64).IsRequired();
            h.Property(x => x.ChangedAtUtc).HasColumnType("timestamp with time zone");
            h.HasIndex(x => x.ToVersion).IsUnique(); // exactly one audit entry per committed version
        });

        // EDHR-002B (M3 AppointmentSubjects). Append-only and status/reason rules are database triggers.
        modelBuilder.Entity<AppointmentSubject>(subject =>
        {
            subject.ToTable("appointment_subjects", t =>
            {
                t.HasCheckConstraint("ck_appointment_subjects_sequence", "sequence >= 1");
                t.HasCheckConstraint("ck_appointment_subjects_reason",
                    $"reason IS NULL OR char_length(btrim(reason)) BETWEEN 1 AND {AppointmentSubject.ReasonMaxLength}");
            });
            subject.HasKey(s => new { s.AppointmentId, s.Sequence });
            subject.Property(s => s.Reason).HasMaxLength(AppointmentSubject.ReasonMaxLength);
            subject.Property(s => s.AssignedAtUtc).HasColumnType("timestamp with time zone");
            subject.HasOne<Appointment>().WithMany().HasForeignKey(s => s.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.UseSnakeCaseNames();
    }

    private static readonly ValueConverter<CalendarEntryKind, string> KindConverter =
        new(kind => KindToDatabase(kind), value => KindFromDatabase(value));

    private static readonly ValueConverter<AppointmentStatus, string> StatusConverter = new(
        status => StatusToDatabase(status),
        value => StatusFromDatabase(value));

    private static string StatusToDatabase(AppointmentStatus status) => AppointmentTransitions.ToApi(status);

    private static AppointmentStatus StatusFromDatabase(string value) =>
        AppointmentTransitions.FromApi(value) ?? throw new InvalidOperationException($"Unknown appointment status '{value}'.");

    private static readonly ValueConverter<AppointmentAction, string> ActionConverter = new(
        action => ActionToDatabase(action),
        value => ActionFromDatabase(value));

    internal static string ActionToDatabase(AppointmentAction action) => action switch
    {
        AppointmentAction.StatusChanged => "status_changed",
        AppointmentAction.Cancelled => "cancelled",
        AppointmentAction.Rescheduled => "rescheduled",
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    private static AppointmentAction ActionFromDatabase(string value) => value switch
    {
        "status_changed" => AppointmentAction.StatusChanged,
        "cancelled" => AppointmentAction.Cancelled,
        "rescheduled" => AppointmentAction.Rescheduled,
        _ => throw new InvalidOperationException($"Unknown appointment action '{value}'."),
    };

    private static readonly ValueConverter<AppointmentSource, string> SourceConverter = new(
        source => SourceToDatabase(source),
        value => SourceFromDatabase(value));

    internal static string SourceToDatabase(AppointmentSource source) => source switch
    {
        AppointmentSource.Patient => "patient",
        AppointmentSource.Staff => "staff",
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };

    private static AppointmentSource SourceFromDatabase(string value) => value switch
    {
        "patient" => AppointmentSource.Patient,
        "staff" => AppointmentSource.Staff,
        _ => throw new InvalidOperationException($"Unknown appointment source '{value}'."),
    };

    private static readonly ValueConverter<HistoryActor, string> ActorConverter = new(
        actor => ActorToDatabase(actor),
        value => ActorFromDatabase(value));

    private static HistoryActor ActorFromDatabase(string value) => value switch
    {
        "staff" => HistoryActor.Staff,
        "patient" => HistoryActor.Patient,
        _ => throw new InvalidOperationException($"Unknown history actor '{value}'."),
    };

    internal static string ActorToDatabase(HistoryActor actor) => actor switch
    {
        HistoryActor.Staff => "staff",
        HistoryActor.Patient => "patient",
        _ => throw new ArgumentOutOfRangeException(nameof(actor)),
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
