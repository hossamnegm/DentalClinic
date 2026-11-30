using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.IdentityAccess.Contracts;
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

    public DbSet<StaffRoleAssignment> StaffRoleAssignments => Set<StaffRoleAssignment>();

    public DbSet<StaffDoctorLink> StaffDoctorLinks => Set<StaffDoctorLink>();

    public DbSet<AccessAuditRecord> AccessAudit => Set<AccessAuditRecord>();

    /// <summary>Advisory-lock key serializing every change that can add or remove an <c>accounts.manage</c> holder.</summary>
    public const string AccountsManageLockKey = "identity_access.accounts_manage";

    internal static string InList(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"'{v}'"));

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

        // EDHR-002A (M1 StaffPermissions).
        modelBuilder.Entity<StaffRoleAssignment>(assignment =>
        {
            assignment.ToTable("staff_role_assignments", t =>
            {
                t.HasCheckConstraint("ck_staff_role_assignments_role", $"role IN ({InList(StaffRoles.All)})");
                t.HasCheckConstraint("ck_staff_role_assignments_granted_by", $"granted_by IN ('{StaffRoleAssignment.ByMigration}', '{StaffRoleAssignment.ByHostOperator}')");
                t.HasCheckConstraint("ck_staff_role_assignments_revocation",
                    $"(revoked_at_utc IS NULL AND revoked_by IS NULL) OR (revoked_at_utc >= granted_at_utc AND revoked_by = '{StaffRoleAssignment.ByHostOperator}')");
            });
            assignment.HasKey(a => a.Id);
            assignment.Property(a => a.Id).ValueGeneratedNever();
            assignment.Property(a => a.Role).HasMaxLength(32).IsRequired();
            assignment.Property(a => a.GrantedBy).HasMaxLength(32).IsRequired();
            assignment.Property(a => a.RevokedBy).HasMaxLength(32);
            assignment.Property(a => a.GrantedAtUtc).HasColumnType("timestamp with time zone");
            assignment.Property(a => a.RevokedAtUtc).HasColumnType("timestamp with time zone");
            assignment.HasIndex(a => new { a.StaffAccountId, a.Role }).IsUnique().HasFilter("revoked_at_utc IS NULL")
                .HasDatabaseName("ux_staff_role_assignments_active");
            assignment.HasIndex(a => a.Role).HasFilter("revoked_at_utc IS NULL").HasDatabaseName("ix_staff_role_assignments_active_role");
            assignment.HasOne<StaffAccount>().WithMany().HasForeignKey(a => a.StaffAccountId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<StaffDoctorLink>(link =>
        {
            link.ToTable("staff_doctor_links", t =>
            {
                t.HasCheckConstraint("ck_staff_doctor_links_doctor", "doctor_id <> '00000000-0000-0000-0000-000000000000'");
                t.HasCheckConstraint("ck_staff_doctor_links_unlinked", "unlinked_at_utc IS NULL OR unlinked_at_utc >= linked_at_utc");
            });
            link.HasKey(l => l.Id);
            link.Property(l => l.Id).ValueGeneratedNever();
            link.Property(l => l.LinkedAtUtc).HasColumnType("timestamp with time zone");
            link.Property(l => l.UnlinkedAtUtc).HasColumnType("timestamp with time zone");
            link.HasIndex(l => l.StaffAccountId).IsUnique().HasFilter("unlinked_at_utc IS NULL").HasDatabaseName("ux_staff_doctor_links_active_account");
            link.HasIndex(l => l.DoctorId).IsUnique().HasFilter("unlinked_at_utc IS NULL").HasDatabaseName("ux_staff_doctor_links_active_doctor");
            link.HasOne<StaffAccount>().WithMany().HasForeignKey(l => l.StaffAccountId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AccessAuditRecord>(audit =>
        {
            audit.ToTable("access_audit", t =>
            {
                t.HasCheckConstraint("ck_access_audit_actor", $"(actor_kind = '{AccessAuditRecord.StaffActor}' AND staff_account_id IS NOT NULL) OR actor_kind = '{AccessAuditRecord.HostOperatorActor}'");
                t.HasCheckConstraint("ck_access_audit_action", $"action IN ({InList(AccessAuditActions.All)})");
                t.HasCheckConstraint("ck_access_audit_outcome", $"outcome IN ('{AccessAuditOutcomes.Allowed}', '{AccessAuditOutcomes.Denied}')");
                t.HasCheckConstraint("ck_access_audit_permission", "permission IS NULL OR permission ~ '^[a-z][a-z.]{2,63}$'");
                t.HasCheckConstraint("ck_access_audit_resource_type", "resource_type IS NULL OR resource_type ~ '^[a-z_]{2,32}$'");
                t.HasCheckConstraint("ck_access_audit_route", "route IS NULL OR route ~ '^(GET|POST|PUT|DELETE|PATCH|CLI) [A-Za-z0-9/{}_.:-]{1,150}$'");
                t.HasCheckConstraint("ck_access_audit_detail", "detail IS NULL OR detail ~ '^[a-z0-9_.:-]{1,64}$'");
            });
            audit.HasKey(e => e.Id);
            audit.Property(e => e.Id).ValueGeneratedNever();
            audit.Property(e => e.OccurredAtUtc).HasColumnType("timestamp with time zone");
            audit.Property(e => e.ActorKind).HasMaxLength(16).IsRequired();
            audit.Property(e => e.Permission).HasMaxLength(64);
            audit.Property(e => e.Action).HasMaxLength(32).IsRequired();
            audit.Property(e => e.ResourceType).HasMaxLength(32);
            audit.Property(e => e.Outcome).HasMaxLength(16).IsRequired();
            audit.Property(e => e.Route).HasMaxLength(160);
            audit.Property(e => e.Detail).HasMaxLength(64);
            audit.HasIndex(e => e.OccurredAtUtc);
            audit.HasIndex(e => new { e.StaffAccountId, e.OccurredAtUtc });
            audit.HasIndex(e => new { e.ResourceType, e.ResourceId });
        });

        modelBuilder.UseSnakeCaseNames();
    }
}
