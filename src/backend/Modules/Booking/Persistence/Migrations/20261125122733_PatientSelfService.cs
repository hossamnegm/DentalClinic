using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Booking.Persistence.Migrations
{
    /// <summary>
    /// MVP-009 (DEC-022): additive. Appointment history gains an actor (existing rows become <c>staff</c>, unchanged
    /// otherwise; no history row is updated or deleted) and a nullable patient actor id; staff_account_id becomes nullable
    /// only for patient rows (CHECK). New patient_operations idempotency table. Rollback is refused once any patient
    /// cancellation exists, so audit data is never silently dropped or forged into a staff row.
    /// </summary>
    public partial class PatientSelfService : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "staff_account_id",
                schema: "booking",
                table: "appointment_history",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "actor",
                schema: "booking",
                table: "appointment_history",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "staff"); // backfills every existing (staff) row without an UPDATE

            // The model has no default: every insert states its actor explicitly.
            migrationBuilder.Sql("ALTER TABLE booking.appointment_history ALTER COLUMN actor DROP DEFAULT;");

            migrationBuilder.AddColumn<Guid>(
                name: "patient_actor_id",
                schema: "booking",
                table: "appointment_history",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "patient_operations",
                schema: "booking",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    appointment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    management_proof_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_fingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
                    response_body = table.Column<string>(type: "jsonb", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patient_operations", x => x.id);
                    table.CheckConstraint("ck_patient_operations_expiry", "expires_at_utc > created_at_utc");
                    table.CheckConstraint("ck_patient_operations_fingerprint_length", "octet_length(request_fingerprint) = 32");
                    table.CheckConstraint("ck_patient_operations_key_format", "key ~ '^[A-Za-z0-9_-]{16,100}$'");
                    table.ForeignKey(
                        name: "fk_patient_operations_appointments_appointment_id",
                        column: x => x.appointment_id,
                        principalSchema: "booking",
                        principalTable: "appointments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointment_history_actor",
                schema: "booking",
                table: "appointment_history",
                sql: "(actor = 'staff' AND staff_account_id IS NOT NULL AND patient_actor_id IS NULL) OR (actor = 'patient' AND staff_account_id IS NULL AND patient_actor_id IS NOT NULL AND action = 'cancelled')");

            migrationBuilder.CreateIndex(
                name: "ix_patient_operations_appointment_id",
                schema: "booking",
                table: "patient_operations",
                column: "appointment_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_patient_operations_expires_at_utc",
                schema: "booking",
                table: "patient_operations",
                column: "expires_at_utc");

            migrationBuilder.CreateIndex(
                name: "ix_patient_operations_patient_id_key",
                schema: "booking",
                table: "patient_operations",
                columns: new[] { "patient_id", "key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM booking.patient_operations) OR EXISTS (SELECT 1 FROM booking.appointment_history WHERE actor <> 'staff') THEN
                        RAISE EXCEPTION 'Cannot roll back PatientSelfService: patient cancellations exist.';
                    END IF;
                END;
                $$;
                """);

            migrationBuilder.DropTable(
                name: "patient_operations",
                schema: "booking");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointment_history_actor",
                schema: "booking",
                table: "appointment_history");

            migrationBuilder.DropColumn(
                name: "actor",
                schema: "booking",
                table: "appointment_history");

            migrationBuilder.DropColumn(
                name: "patient_actor_id",
                schema: "booking",
                table: "appointment_history");

            migrationBuilder.AlterColumn<Guid>(
                name: "staff_account_id",
                schema: "booking",
                table: "appointment_history",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
