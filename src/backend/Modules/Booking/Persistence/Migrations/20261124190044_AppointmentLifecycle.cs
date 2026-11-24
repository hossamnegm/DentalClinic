using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Booking.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AppointmentLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_appointments_status",
                schema: "booking",
                table: "appointments");

            migrationBuilder.AddColumn<int>(
                name: "version",
                schema: "booking",
                table: "appointments",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateTable(
                name: "admin_operations",
                schema: "booking",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    operation = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    appointment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_fingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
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
                    table.CheckConstraint("ck_admin_operations_operation", "operation IN ('status_changed', 'cancelled', 'rescheduled')");
                    table.ForeignKey(
                        name: "fk_admin_operations_appointments_appointment_id",
                        column: x => x.appointment_id,
                        principalSchema: "booking",
                        principalTable: "appointments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "appointment_history",
                schema: "booking",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    appointment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    operation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    from_status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    to_status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    from_start_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    from_end_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    to_start_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    to_end_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    from_time_zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    to_time_zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    version_after = table.Column<int>(type: "integer", nullable: false),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_appointment_history", x => x.id);
                    table.CheckConstraint("ck_appointment_history_action", "action IN ('status_changed', 'cancelled', 'rescheduled')");
                    table.CheckConstraint("ck_appointment_history_from_status", "from_status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled')");
                    table.CheckConstraint("ck_appointment_history_intervals", "from_end_at_utc > from_start_at_utc AND to_end_at_utc > to_start_at_utc");
                    table.CheckConstraint("ck_appointment_history_reason", "reason IS NULL OR char_length(reason) BETWEEN 1 AND 500");
                    table.CheckConstraint("ck_appointment_history_to_status", "to_status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled')");
                    table.CheckConstraint("ck_appointment_history_version", "version_after >= 2");
                    table.ForeignKey(
                        name: "fk_appointment_history_appointments_appointment_id",
                        column: x => x.appointment_id,
                        principalSchema: "booking",
                        principalTable: "appointments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointments_status",
                schema: "booking",
                table: "appointments",
                sql: "status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointments_version",
                schema: "booking",
                table: "appointments",
                sql: "version >= 1");

            migrationBuilder.CreateIndex(
                name: "ix_admin_operations_appointment_id",
                schema: "booking",
                table: "admin_operations",
                column: "appointment_id");

            migrationBuilder.CreateIndex(
                name: "ix_admin_operations_expires_at_utc",
                schema: "booking",
                table: "admin_operations",
                column: "expires_at_utc");

            migrationBuilder.CreateIndex(
                name: "ix_admin_operations_staff_account_id_key",
                schema: "booking",
                table: "admin_operations",
                columns: new[] { "staff_account_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_appointment_history_appointment_id_version_after",
                schema: "booking",
                table: "appointment_history",
                columns: new[] { "appointment_id", "version_after" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_appointment_history_operation_id",
                schema: "booking",
                table: "appointment_history",
                column: "operation_id",
                unique: true);

            // Append-only history: the database itself rejects UPDATE and DELETE (TRUNCATE stays possible for
            // operators and test cleanup).
            migrationBuilder.Sql(
                """
                CREATE FUNCTION booking.appointment_history_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'booking.appointment_history is append-only' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_appointment_history_append_only
                    BEFORE UPDATE OR DELETE ON booking.appointment_history
                    FOR EACH ROW EXECUTE FUNCTION booking.appointment_history_append_only();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back is only safe before any staff change; otherwise refuse (the whole
            // rollback runs in one transaction, so nothing changes) instead of discarding lifecycle state.
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM booking.appointments WHERE status <> 'confirmed')
                       OR EXISTS (SELECT 1 FROM booking.appointment_history) THEN
                        RAISE EXCEPTION 'Cannot roll back AppointmentLifecycle: staff changes (statuses or history) exist.';
                    END IF;
                END;
                $$;
                DROP TRIGGER IF EXISTS tr_appointment_history_append_only ON booking.appointment_history;
                DROP FUNCTION IF EXISTS booking.appointment_history_append_only();
                """);

            migrationBuilder.DropTable(
                name: "admin_operations",
                schema: "booking");

            migrationBuilder.DropTable(
                name: "appointment_history",
                schema: "booking");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointments_status",
                schema: "booking",
                table: "appointments");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointments_version",
                schema: "booking",
                table: "appointments");

            migrationBuilder.DropColumn(
                name: "version",
                schema: "booking",
                table: "appointments");

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointments_status",
                schema: "booking",
                table: "appointments",
                sql: "status IN ('confirmed')");
        }
    }
}
