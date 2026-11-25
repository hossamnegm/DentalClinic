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
            });
            patient.HasKey(p => p.Id);
            patient.Property(p => p.Id).ValueGeneratedNever();
            patient.Property(p => p.FullName).HasMaxLength(Patient.FullNameMaxLength).IsRequired();
            patient.Property(p => p.PhoneE164).HasMaxLength(16).IsRequired();
            patient.Property(p => p.CreatedAtUtc).HasColumnType("timestamp with time zone");
            patient.Property(p => p.UpdatedAtUtc).HasColumnType("timestamp with time zone");
            patient.Property(p => p.RegisteredVia).HasConversion(RegistrationConverter).HasMaxLength(16).IsRequired();
            patient.HasIndex(p => p.PhoneE164).IsUnique(); // one patient per phone; race-safe upsert target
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
            proof.Property(p => p.CreatedAtUtc).HasColumnType("timestamp with time zone");
            proof.Property(p => p.ExpiresAtUtc).HasColumnType("timestamp with time zone");
            proof.HasIndex(p => p.TokenHash).IsUnique();
            proof.HasIndex(p => p.ChallengeId).IsUnique(); // a challenge yields at most one management proof
            proof.HasOne<Patient>().WithMany().HasForeignKey(p => p.PatientId).OnDelete(DeleteBehavior.Restrict);
            proof.HasOne<OtpChallenge>().WithMany().HasForeignKey(p => p.ChallengeId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.UseSnakeCaseNames();
    }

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
