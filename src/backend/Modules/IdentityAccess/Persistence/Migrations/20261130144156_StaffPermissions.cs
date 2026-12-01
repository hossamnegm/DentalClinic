using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.IdentityAccess.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StaffPermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_security_audit_events_type",
                schema: "identity_access",
                table: "security_audit_events");

            migrationBuilder.CreateTable(
                name: "access_audit",
                schema: "identity_access",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    actor_kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    session_id = table.Column<Guid>(type: "uuid", nullable: true),
                    permission = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    resource_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    resource_id = table.Column<Guid>(type: "uuid", nullable: true),
                    outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    route = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    detail = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_access_audit", x => x.id);
                    table.CheckConstraint("ck_access_audit_action", "action IN ('request', 'list', 'read', 'create', 'release', 'status_change', 'cancel', 'reschedule', 'grant_role', 'revoke_role', 'link_doctor', 'unlink_doctor', 'bootstrap_owner', 'provision_account', 'disable_account', 'enable_account', 'reset_password', 'revoke_sessions')");
                    table.CheckConstraint("ck_access_audit_actor", "(actor_kind = 'staff' AND staff_account_id IS NOT NULL) OR actor_kind = 'host_operator'");
                    table.CheckConstraint("ck_access_audit_detail", "detail IS NULL OR detail ~ '^[a-z0-9_.:-]{1,64}$'");
                    table.CheckConstraint("ck_access_audit_outcome", "outcome IN ('allowed', 'denied')");
                    table.CheckConstraint("ck_access_audit_permission", "permission IS NULL OR permission ~ '^[a-z][a-z.]{2,63}$'");
                    table.CheckConstraint("ck_access_audit_resource_type", "resource_type IS NULL OR resource_type ~ '^[a-z_]{2,32}$'");
                    table.CheckConstraint("ck_access_audit_route", "route IS NULL OR route ~ '^(GET|POST|PUT|DELETE|PATCH|CLI) [A-Za-z0-9/{}_.:-]{1,150}$'");
                });

            migrationBuilder.CreateTable(
                name: "staff_doctor_links",
                schema: "identity_access",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    linked_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    unlinked_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_doctor_links", x => x.id);
                    table.CheckConstraint("ck_staff_doctor_links_doctor", "doctor_id <> '00000000-0000-0000-0000-000000000000'");
                    table.CheckConstraint("ck_staff_doctor_links_unlinked", "unlinked_at_utc IS NULL OR unlinked_at_utc >= linked_at_utc");
                    table.ForeignKey(
                        name: "fk_staff_doctor_links_staff_accounts_staff_account_id",
                        column: x => x.staff_account_id,
                        principalSchema: "identity_access",
                        principalTable: "staff_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "staff_role_assignments",
                schema: "identity_access",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    granted_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    granted_by = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    revoked_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoked_by = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_role_assignments", x => x.id);
                    table.CheckConstraint("ck_staff_role_assignments_granted_by", "granted_by IN ('migration', 'host_operator')");
                    table.CheckConstraint("ck_staff_role_assignments_revocation", "(revoked_at_utc IS NULL AND revoked_by IS NULL) OR (revoked_at_utc >= granted_at_utc AND revoked_by = 'host_operator')");
                    table.CheckConstraint("ck_staff_role_assignments_role", "role IN ('clinic_admin', 'owner', 'receptionist', 'doctor')");
                    table.ForeignKey(
                        name: "fk_staff_role_assignments_staff_accounts_staff_account_id",
                        column: x => x.staff_account_id,
                        principalSchema: "identity_access",
                        principalTable: "staff_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_security_audit_events_type",
                schema: "identity_access",
                table: "security_audit_events",
                sql: "event_type IN ('account_provisioned', 'password_reset', 'account_disabled', 'account_enabled', 'sessions_revoked', 'login_succeeded', 'login_failed_unknown_user', 'login_failed_bad_password', 'login_locked_out', 'login_rejected_locked', 'login_rejected_disabled', 'logout', 'session_rejected', 'role_granted', 'role_revoked', 'doctor_linked', 'doctor_unlinked', 'owner_bootstrapped', 'login_rejected_no_role')");

            migrationBuilder.CreateIndex(
                name: "ix_access_audit_occurred_at_utc",
                schema: "identity_access",
                table: "access_audit",
                column: "occurred_at_utc");

            migrationBuilder.CreateIndex(
                name: "ix_access_audit_resource_type_resource_id",
                schema: "identity_access",
                table: "access_audit",
                columns: new[] { "resource_type", "resource_id" });

            migrationBuilder.CreateIndex(
                name: "ix_access_audit_staff_account_id_occurred_at_utc",
                schema: "identity_access",
                table: "access_audit",
                columns: new[] { "staff_account_id", "occurred_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ux_staff_doctor_links_active_account",
                schema: "identity_access",
                table: "staff_doctor_links",
                column: "staff_account_id",
                unique: true,
                filter: "unlinked_at_utc IS NULL");

            migrationBuilder.CreateIndex(
                name: "ux_staff_doctor_links_active_doctor",
                schema: "identity_access",
                table: "staff_doctor_links",
                column: "doctor_id",
                unique: true,
                filter: "unlinked_at_utc IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_staff_role_assignments_active_role",
                schema: "identity_access",
                table: "staff_role_assignments",
                column: "role",
                filter: "revoked_at_utc IS NULL");

            migrationBuilder.CreateIndex(
                name: "ux_staff_role_assignments_active",
                schema: "identity_access",
                table: "staff_role_assignments",
                columns: new[] { "staff_account_id", "role" },
                unique: true,
                filter: "revoked_at_utc IS NULL");

            // Backfill (OD-AUTH-02): every existing account, active or disabled, gets EXACTLY clinic_admin. No owner,
            // doctor or receptionist grant and no doctor link. Accounts, password hashes, security stamps, sessions and
            // security audit rows are not modified, so existing sessions stay valid.
            migrationBuilder.Sql(
                """
                INSERT INTO identity_access.staff_role_assignments (id, staff_account_id, role, granted_at_utc, granted_by)
                SELECT gen_random_uuid(), a.id, 'clinic_admin', a.created_at_utc, 'migration'
                FROM identity_access.staff_accounts a;
                """);

            // Append-only access audit: the database itself rejects UPDATE and DELETE (TRUNCATE stays possible for
            // operators and test cleanup, as for booking.appointment_history).
            migrationBuilder.Sql(
                """
                CREATE FUNCTION identity_access.access_audit_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'identity_access.access_audit is append-only' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_access_audit_append_only
                    BEFORE UPDATE OR DELETE ON identity_access.access_audit
                    FOR EACH ROW EXECUTE FUNCTION identity_access.access_audit_append_only();
                """);

            // The sign-in and account event history becomes append-only too. Existing rows stay; INSERT is unaffected.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION identity_access.security_audit_events_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'identity_access.security_audit_events is append-only' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_security_audit_events_append_only
                    BEFORE UPDATE OR DELETE ON identity_access.security_audit_events
                    FOR EACH ROW EXECUTE FUNCTION identity_access.security_audit_events_append_only();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back is only safe while the data is exactly the backfill: once any other role, revocation, doctor
            // link, access audit row or new security event exists, REFUSE (the rollback is one transaction, so nothing
            // changes). Old code authorizes by the legacy role column alone, which would restore excess privilege and
            // discard audit evidence. The locks keep the checked state true until the drop commits.
            migrationBuilder.Sql(
                """
                LOCK TABLE identity_access.staff_accounts, identity_access.staff_role_assignments,
                    identity_access.staff_doctor_links, identity_access.access_audit, identity_access.security_audit_events
                    IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM identity_access.staff_role_assignments
                               WHERE role <> 'clinic_admin' OR granted_by <> 'migration' OR revoked_at_utc IS NOT NULL)
                       OR EXISTS (SELECT 1 FROM identity_access.staff_accounts a
                                  WHERE NOT EXISTS (SELECT 1 FROM identity_access.staff_role_assignments r
                                                    WHERE r.staff_account_id = a.id AND r.revoked_at_utc IS NULL))
                       OR EXISTS (SELECT 1 FROM identity_access.staff_doctor_links)
                       OR EXISTS (SELECT 1 FROM identity_access.access_audit)
                       OR EXISTS (SELECT 1 FROM identity_access.security_audit_events
                                  WHERE event_type IN ('role_granted', 'role_revoked', 'doctor_linked', 'doctor_unlinked', 'owner_bootstrapped', 'login_rejected_no_role')) THEN
                        RAISE EXCEPTION 'Cannot roll back StaffPermissions: role changes, doctor links or access audit evidence exist.';
                    END IF;
                END;
                $$;
                """);

            migrationBuilder.DropTable(
                name: "access_audit",
                schema: "identity_access");

            migrationBuilder.DropTable(
                name: "staff_doctor_links",
                schema: "identity_access");

            migrationBuilder.DropTable(
                name: "staff_role_assignments",
                schema: "identity_access");

            migrationBuilder.DropCheckConstraint(
                name: "ck_security_audit_events_type",
                schema: "identity_access",
                table: "security_audit_events");

            migrationBuilder.AddCheckConstraint(
                name: "ck_security_audit_events_type",
                schema: "identity_access",
                table: "security_audit_events",
                sql: "event_type IN ('account_provisioned', 'password_reset', 'account_disabled', 'account_enabled', 'sessions_revoked', 'login_succeeded', 'login_failed_unknown_user', 'login_failed_bad_password', 'login_locked_out', 'login_rejected_locked', 'login_rejected_disabled', 'logout', 'session_rejected')");

            migrationBuilder.Sql("DROP FUNCTION identity_access.access_audit_append_only();");

            // security_audit_events stays (it predates this migration); only its new trigger goes.
            migrationBuilder.Sql(
                """
                DROP TRIGGER tr_security_audit_events_append_only ON identity_access.security_audit_events;
                DROP FUNCTION identity_access.security_audit_events_append_only();
                """);
        }
    }
}
