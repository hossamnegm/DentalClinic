using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.IdentityAccess.Domain;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.IdentityAccess.Persistence;

/// <summary>
/// IdentityAccess-owned persistence: PostgreSQL schema <c>identity_access</c>, snake_case names (DEC-011).
/// Staff accounts, server-side sessions and the security audit trail. Nothing here references patients.
/// </summary>
internal sealed class IdentityAccessDbContext(DbContextOptions<IdentityAccessDbContext> options) : DbContext(options)
{
    public const string Schema = "identity_access";

    public DbSet<StaffAccount> StaffAccounts => Set<StaffAccount>();

    public DbSet<StaffSession> StaffSessions => Set<StaffSession>();

    public DbSet<SecurityAuditEvent> SecurityAuditEvents => Set<SecurityAuditEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<StaffAccount>(account =>
        {
            account.ToTable("staff_accounts", t =>
            {
                t.HasCheckConstraint("ck_staff_accounts_username_format", "username ~ '^[a-z0-9][a-z0-9._-]{2,63}$'");
                t.HasCheckConstraint("ck_staff_accounts_display_name", "char_length(btrim(display_name)) BETWEEN 1 AND 100");
                t.HasCheckConstraint("ck_staff_accounts_role", "role IN ('clinic_admin')");
                t.HasCheckConstraint("ck_staff_accounts_failed_login_count", "failed_login_count >= 0");
                // PasswordHasher V3 output is base64 of at least 61 bytes; never empty, never short plaintext.
                t.HasCheckConstraint("ck_staff_accounts_password_hash", "password_hash = '' OR char_length(password_hash) >= 80");
            });
            account.HasKey(a => a.Id);
            account.Property(a => a.Id).ValueGeneratedNever();
            account.Property(a => a.Username).HasMaxLength(StaffAccount.UsernameMaxLength).IsRequired();
            account.Property(a => a.DisplayName).HasMaxLength(StaffAccount.DisplayNameMaxLength).IsRequired();
            account.Property(a => a.PasswordHash).HasMaxLength(512).IsRequired();
            account.Property(a => a.Role).HasMaxLength(32).IsRequired();
            account.Property(a => a.SecurityStamp).HasMaxLength(64).IsRequired();
            account.Property(a => a.LockoutEndUtc).HasColumnType("timestamp with time zone");
            account.Property(a => a.LastLoginAtUtc).HasColumnType("timestamp with time zone");
            account.Property(a => a.CreatedAtUtc).HasColumnType("timestamp with time zone");
            account.Property(a => a.UpdatedAtUtc).HasColumnType("timestamp with time zone");
            account.HasIndex(a => a.Username).IsUnique();
        });

        modelBuilder.Entity<StaffSession>(session =>
        {
            session.ToTable("staff_sessions", t =>
            {
                t.HasCheckConstraint("ck_staff_sessions_token_hash_length", "octet_length(token_hash) = 32");
                t.HasCheckConstraint("ck_staff_sessions_expiry", "idle_expires_at_utc <= absolute_expires_at_utc AND absolute_expires_at_utc > created_at_utc");
            });
            session.HasKey(s => s.Id);
            session.Property(s => s.Id).ValueGeneratedNever();
            session.Property(s => s.TokenHash).IsRequired();
            session.Property(s => s.SecurityStamp).HasMaxLength(64).IsRequired();
            session.Property(s => s.RevokedReason).HasMaxLength(64);
            session.Property(s => s.CreatedAtUtc).HasColumnType("timestamp with time zone");
            session.Property(s => s.LastSeenAtUtc).HasColumnType("timestamp with time zone");
            session.Property(s => s.IdleExpiresAtUtc).HasColumnType("timestamp with time zone");
            session.Property(s => s.AbsoluteExpiresAtUtc).HasColumnType("timestamp with time zone");
            session.Property(s => s.RevokedAtUtc).HasColumnType("timestamp with time zone");
            session.HasIndex(s => s.TokenHash).IsUnique();
            session.HasIndex(s => new { s.StaffAccountId, s.RevokedAtUtc });
            session.HasOne<StaffAccount>().WithMany().HasForeignKey(s => s.StaffAccountId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SecurityAuditEvent>(audit =>
        {
            audit.ToTable("security_audit_events", t =>
                t.HasCheckConstraint("ck_security_audit_events_type", $"event_type IN ({string.Join(", ", AuditEvents.All.Select(e => $"'{e}'"))})"));
            audit.HasKey(e => e.Id);
            audit.Property(e => e.Id).ValueGeneratedNever();
            audit.Property(e => e.EventType).HasMaxLength(40).IsRequired();
            audit.Property(e => e.OccurredAtUtc).HasColumnType("timestamp with time zone");
            audit.HasIndex(e => new { e.StaffAccountId, e.OccurredAtUtc });
            audit.HasIndex(e => e.OccurredAtUtc);
        });

        modelBuilder.UseSnakeCaseNames();
    }
}
