using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Clinic.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ClinicAdministration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "version",
                schema: "clinic",
                table: "services",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "version",
                schema: "clinic",
                table: "doctors",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "version",
                schema: "clinic",
                table: "doctor_working_hours",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "version",
                schema: "clinic",
                table: "doctor_schedule_exceptions",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateTable(
                name: "admin_operations",
                schema: "clinic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    request_fingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
                    response_status = table.Column<int>(type: "integer", nullable: false),
                    response_body = table.Column<string>(type: "jsonb", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_admin_operations", x => x.id);
                    table.CheckConstraint("ck_admin_operations_expiry", "expires_at_utc > created_at_utc");
                    table.CheckConstraint("ck_admin_operations_fingerprint_length", "octet_length(request_fingerprint) = 32");
                    table.CheckConstraint("ck_admin_operations_key_format", "key ~ '^[A-Za-z0-9_-]{16,100}$'");
                });

            migrationBuilder.CreateTable(
                name: "configuration_audit",
                schema: "clinic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    entity_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    change = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    version_after = table.Column<int>(type: "integer", nullable: true),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_configuration_audit", x => x.id);
                    table.CheckConstraint("ck_configuration_audit_change", "change IN ('created', 'updated', 'activated', 'deactivated', 'deleted', 'assigned', 'unassigned')");
                    table.CheckConstraint("ck_configuration_audit_entity_type", "entity_type IN ('doctor', 'service', 'doctor_service', 'working_hours', 'closure')");
                });

            migrationBuilder.CreateIndex(
                name: "ix_admin_operations_expires_at_utc",
                schema: "clinic",
                table: "admin_operations",
                column: "expires_at_utc");

            migrationBuilder.CreateIndex(
                name: "ix_admin_operations_staff_account_id_key",
                schema: "clinic",
                table: "admin_operations",
                columns: new[] { "staff_account_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_configuration_audit_entity_type_entity_id_occurred_at_utc",
                schema: "clinic",
                table: "configuration_audit",
                columns: new[] { "entity_type", "entity_id", "occurred_at_utc" });

            // Append-only staff audit: the database rejects UPDATE and DELETE (TRUNCATE stays possible for operators/tests).
            migrationBuilder.Sql(
                """
                CREATE FUNCTION clinic.configuration_audit_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'clinic.configuration_audit is append-only' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_configuration_audit_append_only
                    BEFORE UPDATE OR DELETE ON clinic.configuration_audit
                    FOR EACH ROW EXECUTE FUNCTION clinic.configuration_audit_append_only();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back would discard the staff audit trail: refuse once any staff change was recorded (the whole
            // rollback runs in one transaction, so nothing changes).
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM clinic.configuration_audit) THEN
                        RAISE EXCEPTION 'Cannot roll back ClinicAdministration: staff configuration audit rows exist.';
                    END IF;
                END;
                $$;
                DROP TRIGGER IF EXISTS tr_configuration_audit_append_only ON clinic.configuration_audit;
                DROP FUNCTION IF EXISTS clinic.configuration_audit_append_only();
                """);

            migrationBuilder.DropTable(
                name: "admin_operations",
                schema: "clinic");

            migrationBuilder.DropTable(
                name: "configuration_audit",
                schema: "clinic");

            migrationBuilder.DropColumn(
                name: "version",
                schema: "clinic",
                table: "services");

            migrationBuilder.DropColumn(
                name: "version",
                schema: "clinic",
                table: "doctors");

            migrationBuilder.DropColumn(
                name: "version",
                schema: "clinic",
                table: "doctor_working_hours");

            migrationBuilder.DropColumn(
                name: "version",
                schema: "clinic",
                table: "doctor_schedule_exceptions");
        }
    }
}
