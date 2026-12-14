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

    // EDHR-002C (M4 PatientDirectoryFoundation).
    public const int MaxEmailLength = 254;
    public const int MaxAddressLength = 300;

    public DbSet<PatientRevision> PatientRevisions => Set<PatientRevision>();

    public DbSet<PatientRelationship> PatientRelationships => Set<PatientRelationship>();

    public DbSet<PatientMerge> PatientMerges => Set<PatientMerge>();

    public DbSet<PatientMergeMember> PatientMergeMembers => Set<PatientMergeMember>();

    public DbSet<PatientRegistrationKey> PatientRegistrationKeys => Set<PatientRegistrationKey>();

    // EDHR-002C-V (M4b PatientIdentityVerification).
    public DbSet<PatientIdentityVerification> IdentityVerifications => Set<PatientIdentityVerification>();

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
                // EDHR-002C-V: "verified" = confirmed in person (DEC-034); only with its current event, exact DOB and sex.
                t.HasCheckConstraint("ck_patients_identity_status", $"identity_status IN ({InList(IdentityStatuses.Unverified, IdentityStatuses.Provisional, IdentityStatuses.Quarantined, IdentityStatuses.Verified)})");
                t.HasCheckConstraint("ck_patients_sex", $"sex IS NULL OR sex IN ({InList(Sexes.All)})");
                t.HasCheckConstraint("ck_patients_verification",
                    "(identity_status = 'verified') = (current_verification_id IS NOT NULL)");
                t.HasCheckConstraint("ck_patients_verified_fields",
                    "identity_status <> 'verified' OR (date_of_birth IS NOT NULL AND dob_precision = 'exact' AND sex IS NOT NULL)");
                // EDHR-002C: a record is its own canonical record unless it is merged.
                t.HasCheckConstraint("ck_patients_canonical", "(record_status = 'merged') = (canonical_patient_id <> id)");
                t.HasCheckConstraint("ck_patients_record_status", $"record_status IN ({InList(RecordStatuses.Active, RecordStatuses.Archived, RecordStatuses.Merged)})");
                t.HasCheckConstraint("ck_patients_version", "version >= 1");
                t.HasCheckConstraint("ck_patients_record_number", "record_number ~ '^P-[0-9]{7,}$'");
                t.HasCheckConstraint("ck_patients_dob",
                    $"(date_of_birth IS NULL AND dob_precision IS NULL) OR (date_of_birth >= DATE '1900-01-01' AND dob_precision IS NOT NULL AND dob_precision IN ({InList(DobPrecisions.Exact, DobPrecisions.Estimated)}))");
                t.HasCheckConstraint("ck_patients_email", $"email IS NULL OR (char_length(email) BETWEEN 3 AND {MaxEmailLength} AND email ~ '^[^@\\s]+@[^@\\s]+$')");
                t.HasCheckConstraint("ck_patients_address", $"address IS NULL OR char_length(btrim(address)) BETWEEN 1 AND {MaxAddressLength}");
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
            patient.Property(p => p.DobPrecision).HasMaxLength(16);
            patient.Property(p => p.Email).HasMaxLength(MaxEmailLength);
            patient.Property(p => p.Address).HasMaxLength(MaxAddressLength);
            patient.Property(p => p.Sex).HasMaxLength(8);
            // Composite key: the current event always belongs to THIS record (OD-VER-T6).
            patient.HasOne<PatientIdentityVerification>().WithMany()
                .HasForeignKey(p => new { p.CurrentVerificationId, p.Id })
                .HasPrincipalKey(v => new { v.Id, v.PatientId })
                .HasConstraintName("fk_patients_current_verification")
                .OnDelete(DeleteBehavior.Restrict);
            patient.Ignore(p => p.IsVerified);
            // The database default marks rows inserted by an earlier build as active.
            patient.Property(p => p.RecordStatus).HasMaxLength(16).IsRequired().HasDefaultValue(RecordStatuses.Active);
            patient.HasIndex(p => p.DateOfBirth).HasDatabaseName("ix_patients_date_of_birth");
            patient.HasIndex(p => new { p.CreatedAtUtc, p.Id }).HasDatabaseName("ix_patients_created_at_utc_id");
            patient.HasIndex(p => new { p.UpdatedAtUtc, p.Id }).HasDatabaseName("ix_patients_updated_at_utc_id");
            // search_name (a stored generated column) and its pg_trgm index are created in raw SQL by
            // PatientDirectoryFoundation; the application only reads them in raw SQL.
        });

        modelBuilder.Entity<PatientRevision>(revision =>
        {
            revision.ToTable("patient_revisions", t =>
            {
                t.HasCheckConstraint("ck_patient_revisions_action", $"action IN ({InList(RevisionActions.All)})");
                t.HasCheckConstraint("ck_patient_revisions_reason", "reason IS NULL OR char_length(btrim(reason)) >= 1");
                t.HasCheckConstraint("ck_patient_revisions_version", "version >= 1");
                t.HasCheckConstraint("ck_patient_revisions_snapshot", "jsonb_typeof(snapshot) = 'object'");
            });
            revision.HasKey(r => new { r.PatientId, r.Version });
            revision.Property(r => r.Action).HasMaxLength(32).IsRequired();
            revision.Property(r => r.Snapshot).HasColumnType("jsonb").IsRequired();
            revision.Property(r => r.Reason).HasMaxLength(500);
            revision.Property(r => r.ChangedAtUtc).HasColumnType("timestamp with time zone");
            revision.HasOne<Patient>().WithMany().HasForeignKey(r => r.PatientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PatientRelationship>(relationship =>
        {
            relationship.ToTable("patient_relationships", t =>
            {
                t.HasCheckConstraint("ck_patient_relationships_kind", $"kind IN ({InList(RelationshipKinds.All)})");
                t.HasCheckConstraint("ck_patient_relationships_party",
                    "(related_patient_id IS NOT NULL AND related_name IS NULL AND related_phone_e164 IS NULL) OR " +
                    $"(related_patient_id IS NULL AND related_name IS NOT NULL AND related_phone_e164 IS NOT NULL AND char_length(btrim(related_name)) BETWEEN {Patient.FullNameMinLength} AND {Patient.FullNameMaxLength} AND related_phone_e164 {E164Check})");
                t.HasCheckConstraint("ck_patient_relationships_not_self", "related_patient_id IS NULL OR related_patient_id <> patient_id");
                t.HasCheckConstraint("ck_patient_relationships_ended",
                    "(ended_at_utc IS NULL AND ended_by_staff_id IS NULL AND end_reason IS NULL) OR " +
                    "(ended_at_utc >= created_at_utc AND ended_by_staff_id IS NOT NULL AND end_reason IS NOT NULL AND NOT is_primary)");
            });
            relationship.HasKey(r => r.Id);
            relationship.Property(r => r.Id).ValueGeneratedNever();
            relationship.Property(r => r.Kind).HasMaxLength(16).IsRequired();
            relationship.Property(r => r.RelatedName).HasMaxLength(Patient.FullNameMaxLength);
            relationship.Property(r => r.RelatedPhoneE164).HasMaxLength(16);
            relationship.Property(r => r.EndReason).HasMaxLength(500);
            relationship.Property(r => r.CreatedAtUtc).HasColumnType("timestamp with time zone");
            relationship.Property(r => r.EndedAtUtc).HasColumnType("timestamp with time zone");
            relationship.HasIndex(r => r.PatientId).HasDatabaseName("ix_patient_relationships_patient_id");
            relationship.HasIndex(r => r.RelatedPatientId).HasDatabaseName("ix_patient_relationships_related_patient_id");
            relationship.HasIndex(r => new { r.PatientId, r.RelatedPatientId, r.Kind }).IsUnique()
                .HasFilter("ended_at_utc IS NULL AND related_patient_id IS NOT NULL").HasDatabaseName("ux_patient_relationships_active_record");
            relationship.HasIndex(r => new { r.PatientId, r.RelatedPhoneE164, r.RelatedName, r.Kind }).IsUnique()
                .HasFilter("ended_at_utc IS NULL AND related_phone_e164 IS NOT NULL").HasDatabaseName("ux_patient_relationships_active_person");
            relationship.HasIndex(r => new { r.PatientId, r.Kind }).IsUnique()
                .HasFilter("is_primary AND ended_at_utc IS NULL").HasDatabaseName("ux_patient_relationships_primary");
            relationship.HasOne<Patient>().WithMany().HasForeignKey(r => r.PatientId).OnDelete(DeleteBehavior.Restrict);
            relationship.HasOne<Patient>().WithMany().HasForeignKey(r => r.RelatedPatientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PatientMerge>(merge =>
        {
            merge.ToTable("patient_merges", t =>
            {
                t.HasCheckConstraint("ck_patient_merges_distinct", "source_patient_id <> target_patient_id");
                t.HasCheckConstraint("ck_patient_merges_source_status", $"source_status_before IN ({InList(RecordStatuses.Active, RecordStatuses.Archived)})");
                t.HasCheckConstraint("ck_patient_merges_reason", "char_length(btrim(reason)) >= 1");
                t.HasCheckConstraint("ck_patient_merges_reversal",
                    "(reversed_at_utc IS NULL AND reversed_by_staff_id IS NULL AND reversal_reason IS NULL) OR " +
                    "(reversed_at_utc >= merged_at_utc AND reversed_by_staff_id IS NOT NULL AND reversal_reason IS NOT NULL AND char_length(btrim(reversal_reason)) >= 1)");
            });
            merge.HasKey(m => m.Id);
            merge.Property(m => m.Id).ValueGeneratedNever();
            merge.Property(m => m.SourceStatusBefore).HasMaxLength(16).IsRequired();
            merge.Property(m => m.Reason).HasMaxLength(500).IsRequired();
            merge.Property(m => m.ReversalReason).HasMaxLength(500);
            merge.Property(m => m.MergedAtUtc).HasColumnType("timestamp with time zone");
            merge.Property(m => m.ReversedAtUtc).HasColumnType("timestamp with time zone");
            // A record is the source of at most one unreversed merge.
            merge.HasIndex(m => m.SourcePatientId).IsUnique().HasFilter("reversed_at_utc IS NULL").HasDatabaseName("ux_patient_merges_active_source");
            merge.HasIndex(m => new { m.TargetPatientId, m.MergedAtUtc }).HasDatabaseName("ix_patient_merges_target");
            merge.HasOne<Patient>().WithMany().HasForeignKey(m => m.SourcePatientId).OnDelete(DeleteBehavior.Restrict);
            merge.HasOne<Patient>().WithMany().HasForeignKey(m => m.TargetPatientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PatientMergeMember>(member =>
        {
            member.ToTable("patient_merge_members");
            member.HasKey(m => new { m.MergeId, m.PatientId });
            member.HasIndex(m => m.PatientId).HasDatabaseName("ix_patient_merge_members_patient_id");
            member.HasOne<PatientMerge>().WithMany().HasForeignKey(m => m.MergeId).OnDelete(DeleteBehavior.Restrict);
            member.HasOne<Patient>().WithMany().HasForeignKey(m => m.PatientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PatientRegistrationKey>(key =>
        {
            key.ToTable("patient_registration_keys", t =>
            {
                t.HasCheckConstraint("ck_patient_registration_keys_key", "char_length(key) BETWEEN 8 AND 128");
                t.HasCheckConstraint("ck_patient_registration_keys_fingerprint", "octet_length(fingerprint) = 32");
            });
            key.HasKey(k => new { k.StaffAccountId, k.Key });
            key.Property(k => k.Key).HasMaxLength(128);
            key.Property(k => k.Fingerprint).IsRequired();
            key.Property(k => k.CreatedAtUtc).HasColumnType("timestamp with time zone");
            key.HasOne<Patient>().WithMany().HasForeignKey(k => k.PatientId).OnDelete(DeleteBehavior.Restrict);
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

        modelBuilder.Entity<PatientIdentityVerification>(evidence =>
        {
            evidence.ToTable("patient_identity_verifications", t =>
            {
                t.HasCheckConstraint("ck_identity_verifications_action", $"action IN ({InList(VerificationActions.All)})");
                t.HasCheckConstraint("ck_identity_verifications_version", "patient_version >= 2");
                // Confirmations carry the one method, the in-person statement and complete confirmed values; others none.
                t.HasCheckConstraint("ck_identity_verifications_values",
                    "(action IN ('verified', 'corrected') AND method = 'in_person_patient_confirmation' AND in_person_confirmed"
                    + " AND char_length(btrim(full_name)) BETWEEN 2 AND 100 AND date_of_birth >= DATE '1900-01-01'"
                    + $" AND dob_precision = 'exact' AND sex IN ({InList(Sexes.All)}))"
                    + " OR (action IN ('revoked', 'rejected') AND method IS NULL AND in_person_confirmed IS NULL"
                    + " AND full_name IS NULL AND date_of_birth IS NULL AND dob_precision IS NULL AND sex IS NULL)");
                t.HasCheckConstraint("ck_identity_verifications_reason",
                    "(action = 'verified' AND reason_code IS NULL AND reason IS NULL)"
                    + " OR (action = 'corrected' AND reason_code IS NULL AND char_length(btrim(reason)) >= 1)"
                    + $" OR (action = 'revoked' AND (reason_code IS NULL OR reason_code = '{ConfirmationReasonCodes.Quarantined}') AND char_length(btrim(reason)) >= 1)"
                    + $" OR (action = 'rejected' AND reason_code IN ({InList(ConfirmationReasonCodes.Rejection)}) AND reason IS NULL"
                    + $" AND (reason_code <> '{ConfirmationReasonCodes.Other}' OR char_length(btrim(note)) >= 1))");
                t.HasCheckConstraint("ck_identity_verifications_note", $"note IS NULL OR char_length(btrim(note)) BETWEEN 1 AND {PatientIdentityVerification.MaxNoteLength}");
                t.HasCheckConstraint("ck_identity_verifications_idempotency",
                    "(idempotency_key IS NULL AND request_fingerprint IS NULL)"
                    + " OR (char_length(idempotency_key) BETWEEN 8 AND 128 AND octet_length(request_fingerprint) = 32)");
                t.HasCheckConstraint("ck_identity_verifications_review_case",
                    $"(action = '{VerificationActions.Rejected}') = (review_case_id IS NOT NULL)");
            });
            evidence.HasKey(v => v.Id);
            evidence.Property(v => v.Id).ValueGeneratedNever();
            evidence.HasAlternateKey(v => new { v.Id, v.PatientId }).HasName("ak_patient_identity_verifications_id_patient_id");
            evidence.Property(v => v.Action).HasMaxLength(16).IsRequired();
            evidence.Property(v => v.Method).HasMaxLength(40);
            evidence.Property(v => v.Note).HasMaxLength(PatientIdentityVerification.MaxNoteLength);
            evidence.Property(v => v.FullName).HasMaxLength(Patient.FullNameMaxLength);
            evidence.Property(v => v.DobPrecision).HasMaxLength(16);
            evidence.Property(v => v.Sex).HasMaxLength(8);
            evidence.Property(v => v.ReasonCode).HasMaxLength(32);
            evidence.Property(v => v.Reason).HasMaxLength(PatientIdentityVerification.MaxReasonLength);
            evidence.Property(v => v.IdempotencyKey).HasMaxLength(128);
            evidence.Property(v => v.CreatedAtUtc).HasColumnType("timestamp with time zone");
            // One event per record version: a version's evidence is never duplicated or reused.
            evidence.HasIndex(v => new { v.PatientId, v.PatientVersion }).IsUnique().HasDatabaseName("ux_identity_verifications_patient_version");
            evidence.HasIndex(v => new { v.ActorStaffId, v.IdempotencyKey }).IsUnique().HasFilter("idempotency_key IS NOT NULL")
                .HasDatabaseName("ux_identity_verifications_actor_key");
            evidence.HasIndex(v => new { v.PatientId, v.CreatedAtUtc, v.Id }).IsDescending(false, true, true)
                .HasDatabaseName("ix_identity_verifications_history");
            evidence.HasOne<Patient>().WithMany().HasForeignKey(v => v.PatientId).OnDelete(DeleteBehavior.Restrict);
            // Deferred in the migration: the evidence (step 4) names a new case that is only written at step 7.
            evidence.HasOne<ReviewCase>().WithMany().HasForeignKey(v => v.ReviewCaseId).OnDelete(DeleteBehavior.Restrict);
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
