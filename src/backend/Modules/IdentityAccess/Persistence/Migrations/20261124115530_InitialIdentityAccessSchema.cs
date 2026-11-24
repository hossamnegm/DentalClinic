using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.IdentityAccess.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialIdentityAccessSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "identity_access");

            migrationBuilder.CreateTable(
                name: "security_audit_events",
                schema: "identity_access",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    session_id = table.Column<Guid>(type: "uuid", nullable: true),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_security_audit_events", x => x.id);
                    table.CheckConstraint("ck_security_audit_events_type", "event_type IN ('account_provisioned', 'password_reset', 'account_disabled', 'account_enabled', 'sessions_revoked', 'login_succeeded', 'login_failed_unknown_user', 'login_failed_bad_password', 'login_locked_out', 'login_rejected_locked', 'login_rejected_disabled', 'logout', 'session_rejected')");
                });

            migrationBuilder.CreateTable(
                name: "staff_accounts",
                schema: "identity_access",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    username = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    display_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    password_hash = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    security_stamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    failed_login_count = table.Column<int>(type: "integer", nullable: false),
                    lockout_end_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_login_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_accounts", x => x.id);
                    table.CheckConstraint("ck_staff_accounts_display_name", "char_length(btrim(display_name)) BETWEEN 1 AND 100");
                    table.CheckConstraint("ck_staff_accounts_failed_login_count", "failed_login_count >= 0");
                    table.CheckConstraint("ck_staff_accounts_password_hash", "password_hash = '' OR char_length(password_hash) >= 80");
                    table.CheckConstraint("ck_staff_accounts_role", "role IN ('clinic_admin')");
                    table.CheckConstraint("ck_staff_accounts_username_format", "username ~ '^[a-z0-9][a-z0-9._-]{2,63}$'");
                });

            migrationBuilder.CreateTable(
                name: "staff_sessions",
                schema: "identity_access",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    security_stamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_seen_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    idle_expires_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    absolute_expires_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    revoked_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoked_reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_sessions", x => x.id);
                    table.CheckConstraint("ck_staff_sessions_expiry", "idle_expires_at_utc <= absolute_expires_at_utc AND absolute_expires_at_utc > created_at_utc");
                    table.CheckConstraint("ck_staff_sessions_token_hash_length", "octet_length(token_hash) = 32");
                    table.ForeignKey(
                        name: "fk_staff_sessions_staff_accounts_staff_account_id",
                        column: x => x.staff_account_id,
                        principalSchema: "identity_access",
                        principalTable: "staff_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_security_audit_events_occurred_at_utc",
                schema: "identity_access",
                table: "security_audit_events",
                column: "occurred_at_utc");

            migrationBuilder.CreateIndex(
                name: "ix_security_audit_events_staff_account_id_occurred_at_utc",
                schema: "identity_access",
                table: "security_audit_events",
                columns: new[] { "staff_account_id", "occurred_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_staff_accounts_username",
                schema: "identity_access",
                table: "staff_accounts",
                column: "username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_staff_sessions_staff_account_id_revoked_at_utc",
                schema: "identity_access",
                table: "staff_sessions",
                columns: new[] { "staff_account_id", "revoked_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_staff_sessions_token_hash",
                schema: "identity_access",
                table: "staff_sessions",
                column: "token_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "security_audit_events",
                schema: "identity_access");

            migrationBuilder.DropTable(
                name: "staff_sessions",
                schema: "identity_access");

            migrationBuilder.DropTable(
                name: "staff_accounts",
                schema: "identity_access");
        }
    }
}
