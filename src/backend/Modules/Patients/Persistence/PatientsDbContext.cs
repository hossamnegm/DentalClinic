using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Patients.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DentalClinic.Modules.Patients.Persistence;

/// <summary>
/// Patients-owned persistence: PostgreSQL schema <c>patients</c>, snake_case names (DEC-011).
/// Only the Patients module uses this context. Other modules use <c>DentalClinic.Modules.Patients.Contracts</c>.
/// </summary>
internal sealed class PatientsDbContext(DbContextOptions<PatientsDbContext> options) : DbContext(options)
{
    public const string Schema = "patients";

    /// <summary>Same rule as the API: "+" then 8–15 digits, first digit not zero.</summary>
    public const string E164Check = "~ '^\\+[1-9][0-9]{7,14}$'";

    public DbSet<Patient> Patients => Set<Patient>();

    public DbSet<OtpChallenge> OtpChallenges => Set<OtpChallenge>();

    public DbSet<VerificationProof> VerificationProofs => Set<VerificationProof>();

    public DbSet<ManagementProof> ManagementProofs => Set<ManagementProof>();

    public DbSet<ContactPoint> ContactPoints => Set<ContactPoint>();

    public DbSet<ChannelGrant> ChannelGrants => Set<ChannelGrant>();

    public DbSet<ReviewCase> ReviewCases => Set<ReviewCase>();

    public DbSet<NameRevision> NameRevisions => Set<NameRevision>();

    public DbSet<IdentityMarker> IdentityMarkers => Set<IdentityMarker>();

    public DbSet<ChannelChange> ChannelChanges => Set<ChannelChange>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<Patient>(patient =>
        {
            patient.ToTable("patients", t =>
            {
                t.HasCheckConstraint("ck_patients_phone_e164", "phone_e164 " + E164Check);
                t.HasCheckConstraint("ck_patients_full_name_length",
                    $"char_length(btrim(full_name)) BETWEEN {Patient.FullNameMinLength} AND {Patient.FullNameMaxLength}");
                // MVP-010: a staff-entered patient names its staff account; an OTP-created one names none.
                t.HasCheckConstraint("ck_patients_registration",
                    "(registered_via = 'otp' AND registered_by_staff_id IS NULL) OR (registered_via = 'staff' AND registered_by_staff_id IS NOT NULL)");
                // EDHR-002B: no "verified" status exists before EDHR-002C, and every record is its own canonical record.
                t.HasCheckConstraint("ck_patients_identity_status", $"identity_status IN ({InList(IdentityStatuses.Unverified, IdentityStatuses.Provisional, IdentityStatuses.Quarantined)})");
                t.HasCheckConstraint("ck_patients_canonical_self", "canonical_patient_id = id");
                t.HasCheckConstraint("ck_patients_version", "version >= 1");
                t.HasCheckConstraint("ck_patients_record_number", "record_number ~ '^P-[0-9]{7,}$'");
            });
            patient.HasKey(p => p.Id);
            patient.Property(p => p.Id).ValueGeneratedNever();
            patient.Property(p => p.FullName).HasMaxLength(Patient.FullNameMaxLength).IsRequired();
            patient.Property(p => p.PhoneE164).HasMaxLength(16);
            // Assigned by a database trigger on every insert; never written by the application.
            patient.Property(p => p.RecordNumber).HasMaxLength(32).IsRequired().ValueGeneratedOnAdd()
                .Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
            patient.Property(p => p.IdentityStatus).HasMaxLength(16).IsRequired();
            patient.Property(p => p.Version).IsConcurrencyToken();
            patient.HasIndex(p => p.RecordNumber).IsUnique();
            patient.HasOne<Patient>().WithMany().HasForeignKey(p => p.CanonicalPatientId).OnDelete(DeleteBehavior.Restrict);
            patient.Property(p => p.CreatedAtUtc).HasColumnType("timestamp with time zone");
            patient.Property(p => p.UpdatedAtUtc).HasColumnType("timestamp with time zone");
            patient.Property(p => p.RegisteredVia).HasConversion(RegistrationConverter).HasMaxLength(16).IsRequired();
            patient.HasIndex(p => p.PhoneE164).IsUnique(); // legacy anchor: at most one record per phone
        });

        modelBuilder.Entity<OtpChallenge>(challenge =>
        {
            challenge.ToTable("otp_challenges", t =>
            {
                t.HasCheckConstraint("ck_otp_challenges_phone_e164", "phone_e164 " + E164Check);
                t.HasCheckConstraint("ck_otp_challenges_expiry", "expires_at_utc > created_at_utc");
                t.HasCheckConstraint("ck_otp_challenges_attempts", "attempt_count >= 0 AND attempt_count <= max_attempts AND max_attempts > 0");
                t.HasCheckConstraint("ck_otp_challenges_mac_lengths", "octet_length(code_mac) = 32 AND octet_length(code_salt) = 16");
                t.HasCheckConstraint("ck_otp_challenges_key_id", "key_id ~ '^[A-Za-z0-9_-]{1,32}$'");
            });
            challenge.HasKey(c => c.Id);
            challenge.Property(c => c.Id).ValueGeneratedNever();
            challenge.Property(c => c.PhoneE164).HasMaxLength(16).IsRequired();
            challenge.Property(c => c.CodeSalt).IsRequired();
            challenge.Property(c => c.CodeMac).IsRequired();
            challenge.Property(c => c.KeyId).HasMaxLength(32).IsRequired();
            challenge.Property(c => c.CreatedAtUtc).HasColumnType("timestamp with time zone");
            challenge.Property(c => c.ExpiresAtUtc).HasColumnType("timestamp with time zone");
            challenge.Property(c => c.ConsumedAtUtc).HasColumnType("timestamp with time zone");
            challenge.HasIndex(c => new { c.PhoneE164, c.CreatedAtUtc }); // cooldown / hourly send limit
        });

        modelBuilder.Entity<VerificationProof>(proof =>
        {
            proof.ToTable("verification_proofs", t =>
            {
                t.HasCheckConstraint("ck_verification_proofs_expiry", "expires_at_utc > created_at_utc");
                t.HasCheckConstraint("ck_verification_proofs_token_hash_length", "octet_length(token_hash) = 32");
            });
            proof.HasKey(p => p.Id);
            proof.Property(p => p.Id).ValueGeneratedNever();
            proof.Property(p => p.TokenHash).IsRequired();
            proof.Property(p => p.CreatedAtUtc).HasColumnType("timestamp with time zone");
            proof.Property(p => p.ExpiresAtUtc).HasColumnType("timestamp with time zone");
            proof.HasIndex(p => p.TokenHash).IsUnique();
            proof.HasIndex(p => p.ChallengeId).IsUnique(); // one proof per challenge
            proof.HasOne<Patient>().WithMany().HasForeignKey(p => p.PatientId).OnDelete(DeleteBehavior.Restrict);
            proof.HasOne<OtpChallenge>().WithMany().HasForeignKey(p => p.ChallengeId).OnDelete(DeleteBehavior.Restrict);
        });

        // MVP-009 (DEC-022): booking-management proofs, separate from booking-creation proofs.
        modelBuilder.Entity<ManagementProof>(proof =>
        {
            proof.ToTable("management_proofs", t =>
            {
                t.HasCheckConstraint("ck_management_proofs_expiry", "expires_at_utc > created_at_utc");
                t.HasCheckConstraint("ck_management_proofs_hash_lengths", "octet_length(token_hash) = 32 AND octet_length(reference_hash) = 32");
            });
            proof.HasKey(p => p.Id);
            proof.Property(p => p.Id).ValueGeneratedNever();
            proof.Property(p => p.TokenHash).IsRequired();
            proof.Property(p => p.ReferenceHash).IsRequired();
            // The database default ('legacy') marks inserts of an earlier build.
            proof.Property(p => p.Authority).HasMaxLength(16).IsRequired();
            proof.Property(p => p.CreatedAtUtc).HasColumnType("timestamp with time zone");
            proof.Property(p => p.ExpiresAtUtc).HasColumnType("timestamp with time zone");
            proof.HasIndex(p => p.TokenHash).IsUnique();
            proof.HasIndex(p => p.ChallengeId).IsUnique(); // a challenge yields at most one management proof
            proof.HasOne<Patient>().WithMany().HasForeignKey(p => p.PatientId).OnDelete(DeleteBehavior.Restrict);
            proof.HasOne<OtpChallenge>().WithMany().HasForeignKey(p => p.ChallengeId).OnDelete(DeleteBehavior.Restrict);
        });

        // EDHR-002B (M2 PatientIdentityFoundation). Immutability, one-way and single-grant rules are database triggers.
        modelBuilder.Entity<ContactPoint>(contact =>
        {
            contact.ToTable("contact_points", t =>
            {
                t.HasCheckConstraint("ck_contact_points_kind", "kind = 'phone'");
                t.HasCheckConstraint("ck_contact_points_value", "value " + E164Check);
                t.HasCheckConstraint("ck_contact_points_belongs_to", $"belongs_to IN ({InList(ContactOwners.Self, ContactOwners.Guardian, ContactOwners.Other, ContactOwners.Unknown)})");
                t.HasCheckConstraint("ck_contact_points_ended", "ended_at_utc IS NULL OR NOT is_primary");
            });
            contact.HasKey(c => c.Id);
            contact.Property(c => c.Id).ValueGeneratedNever();
            contact.Property(c => c.Kind).HasMaxLength(16).IsRequired();
            contact.Property(c => c.Value).HasMaxLength(16).IsRequired();
            contact.Property(c => c.BelongsTo).HasMaxLength(16).IsRequired();
            contact.Property(c => c.CreatedAtUtc).HasColumnType("timestamp with time zone");
            contact.Property(c => c.EndedAtUtc).HasColumnType("timestamp with time zone");
            contact.HasIndex(c => c.PatientId).HasDatabaseName("ix_contact_points_patient_id");
            contact.HasIndex(c => new { c.PatientId, c.Kind }).IsUnique().HasFilter("is_primary AND ended_at_utc IS NULL")
                .HasDatabaseName("ux_contact_points_primary");
            contact.HasIndex(c => c.Value).HasFilter("ended_at_utc IS NULL").HasDatabaseName("ix_contact_points_active_value");
            contact.HasOne<Patient>().WithMany().HasForeignKey(c => c.PatientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ChannelGrant>(grant =>
        {
            grant.ToTable("channel_grants", t =>
            {
                t.HasCheckConstraint("ck_channel_grants_phone_e164", "phone_e164 " + E164Check);
                t.HasCheckConstraint("ck_channel_grants_source", $"source IN ({InList(GrantSources.LegacyBackfill, GrantSources.Compatibility, GrantSources.Otp, GrantSources.Staff)})");
                t.HasCheckConstraint("ck_channel_grants_staff",
                    "(source = 'staff' AND granted_by_staff_id IS NOT NULL AND grant_reason IS NOT NULL) OR (source <> 'staff' AND granted_by_staff_id IS NULL AND grant_reason IS NULL)");
                t.HasCheckConstraint("ck_channel_grants_revocation",
                    "(revoked_at_utc IS NULL AND revoked_by_staff_id IS NULL AND revoke_reason IS NULL) OR (revoked_at_utc >= granted_at_utc AND revoked_by_staff_id IS NOT NULL AND revoke_reason IS NOT NULL)");
            });
            grant.HasKey(g => g.Id);
            grant.Property(g => g.Id).ValueGeneratedNever();
            grant.Property(g => g.PhoneE164).HasMaxLength(16).IsRequired();
            grant.Property(g => g.Source).HasMaxLength(24).IsRequired();
            grant.Property(g => g.GrantReason).HasMaxLength(500);
            grant.Property(g => g.RevokeReason).HasMaxLength(500);
            grant.Property(g => g.GrantedAtUtc).HasColumnType("timestamp with time zone");
            grant.Property(g => g.RevokedAtUtc).HasColumnType("timestamp with time zone");
            grant.HasIndex(g => new { g.PhoneE164, g.PatientId }).IsUnique().HasFilter("revoked_at_utc IS NULL")
                .HasDatabaseName("ux_channel_grants_active");
            grant.HasIndex(g => g.PatientId).HasDatabaseName("ix_channel_grants_patient_id");
            grant.HasOne<Patient>().WithMany().HasForeignKey(g => g.PatientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ReviewCase>(review =>
        {
            review.ToTable("review_cases", t =>
            {
                t.HasCheckConstraint("ck_review_cases_kind", $"kind IN ({InList(ReviewKinds.All)})");
                t.HasCheckConstraint("ck_review_cases_status", "status IN ('open', 'resolved')");
                t.HasCheckConstraint("ck_review_cases_signal", "signal ~ '^[a-z_]{2,40}$'");
                t.HasCheckConstraint("ck_review_cases_counts", "occurrences >= 1 AND version >= 1");
                t.HasCheckConstraint("ck_review_cases_resolution",
                    "(status = 'open' AND resolved_at_utc IS NULL AND resolved_by_staff_id IS NULL AND resolution IS NULL) OR " +
                    "(status = 'resolved' AND resolved_at_utc IS NOT NULL AND resolved_by_staff_id IS NOT NULL AND resolution IS NOT NULL)");
            });
            review.HasKey(r => r.Id);
            review.Property(r => r.Id).ValueGeneratedNever();
            review.Property(r => r.Kind).HasMaxLength(32).IsRequired();
            review.Property(r => r.Signal).HasMaxLength(40).IsRequired();
            review.Property(r => r.DedupeKey).HasMaxLength(160).IsRequired();
            review.Property(r => r.Status).HasMaxLength(16).IsRequired();
            review.Property(r => r.PhoneE164).HasMaxLength(16);
            review.Property(r => r.DeclaredName).HasMaxLength(Patient.FullNameMaxLength);
            review.Property(r => r.Note).HasMaxLength(500);
            review.Property(r => r.Resolution).HasMaxLength(32);
            review.Property(r => r.ResolutionReason).HasMaxLength(500);
            review.Property(r => r.Version).IsConcurrencyToken();
            review.Property(r => r.OpenedAtUtc).HasColumnType("timestamp with time zone");
            review.Property(r => r.LastSeenAtUtc).HasColumnType("timestamp with time zone");
            review.Property(r => r.ResolvedAtUtc).HasColumnType("timestamp with time zone");
            review.HasIndex(r => r.DedupeKey).IsUnique().HasFilter("status = 'open'").HasDatabaseName("ux_review_cases_open_dedupe");
            review.HasIndex(r => new { r.Status, r.OpenedAtUtc, r.Id });
            review.HasIndex(r => r.PatientId).HasDatabaseName("ix_review_cases_patient_id");
            review.HasOne<Patient>().WithMany().HasForeignKey(r => r.PatientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<NameRevision>(revision =>
        {
            revision.ToTable("patient_name_revisions", t =>
                t.HasCheckConstraint("ck_patient_name_revisions_values", "version >= 2 AND char_length(btrim(reason)) >= 1 AND old_name <> new_name"));
            revision.HasKey(r => new { r.PatientId, r.Version });
            revision.Property(r => r.OldName).HasMaxLength(Patient.FullNameMaxLength).IsRequired();
            revision.Property(r => r.NewName).HasMaxLength(Patient.FullNameMaxLength).IsRequired();
            revision.Property(r => r.Reason).HasMaxLength(500).IsRequired();
            revision.Property(r => r.CorrectedAtUtc).HasColumnType("timestamp with time zone");
            revision.HasOne<Patient>().WithMany().HasForeignKey(r => r.PatientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ChannelChange>(change =>
        {
            change.ToTable("channel_changes", t =>
            {
                t.HasCheckConstraint("ck_channel_changes_action", $"action IN ({InList(ChannelChangeActions.PhoneChange, ChannelChangeActions.Revoke, ChannelChangeActions.PhoneReassigned)})");
                t.HasCheckConstraint("ck_channel_changes_reason", "char_length(btrim(reason)) >= 1");
            });
            change.HasKey(c => c.Id);
            change.Property(c => c.Id).ValueGeneratedNever();
            change.Property(c => c.Action).HasMaxLength(24).IsRequired();
            change.Property(c => c.OldPhoneE164).HasMaxLength(16);
            change.Property(c => c.NewPhoneE164).HasMaxLength(16);
            change.Property(c => c.Reason).HasMaxLength(500).IsRequired();
            change.Property(c => c.KeptOldGrantReason).HasMaxLength(500);
            change.Property(c => c.ChangedAtUtc).HasColumnType("timestamp with time zone");
            change.HasIndex(c => c.PatientId).HasDatabaseName("ix_channel_changes_patient_id");
            change.HasOne<Patient>().WithMany().HasForeignKey(c => c.PatientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IdentityMarker>(marker =>
        {
            marker.ToTable("identity_markers", t =>
                t.HasCheckConstraint("ck_identity_markers_marker", $"marker IN ({InList(IdentityMarkerNames.All)})"));
            marker.HasKey(m => m.Marker);
            marker.Property(m => m.Marker).HasMaxLength(40);
            marker.Property(m => m.RecordedAtUtc).HasColumnType("timestamp with time zone");
        });

        modelBuilder.UseSnakeCaseNames();
    }

    private static string InList(params string[] values) => string.Join(", ", values.Select(v => $"'{v}'"));

    internal static string RegistrationToDatabase(PatientRegistrationSource source) => source switch
    {
        PatientRegistrationSource.Otp => "otp",
        PatientRegistrationSource.Staff => "staff",
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };

    private static PatientRegistrationSource RegistrationFromDatabase(string value) => value switch
    {
        "otp" => PatientRegistrationSource.Otp,
        "staff" => PatientRegistrationSource.Staff,
        _ => throw new InvalidOperationException($"Unknown patient registration source '{value}'."),
    };

    private static readonly ValueConverter<PatientRegistrationSource, string> RegistrationConverter =
        new(source => RegistrationToDatabase(source), value => RegistrationFromDatabase(value));
}
