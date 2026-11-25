using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Booking.Persistence.Migrations
{
    /// <summary>
    /// MVP-010 (DEC-023): additive. Appointments gain <c>source</c> (existing rows become <c>patient</c>, unchanged
    /// otherwise) and <c>created_by_staff_id</c>; <c>verification_proof_id</c> becomes nullable ONLY for staff bookings
    /// (CHECK), and its unique index is kept. New append-only <c>staff_bookings</c> (creation audit + idempotency).
    /// Triggers: provenance columns are immutable; <c>staff_bookings</c> rejects UPDATE/DELETE and must match a staff
    /// appointment of the same staff account and patient; a staff appointment cannot commit without its record.
    /// Rollback is refused once a staff booking exists.
    /// </summary>
    public partial class StaffBooking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "verification_proof_id",
                schema: "booking",
                table: "appointments",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "created_by_staff_id",
                schema: "booking",
                table: "appointments",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source",
                schema: "booking",
                table: "appointments",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "patient");

            migrationBuilder.CreateTable(
                name: "staff_bookings",
                schema: "booking",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    appointment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    request_fingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_registration = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_bookings", x => x.id);
                    table.CheckConstraint("ck_staff_bookings_fingerprint_length", "octet_length(request_fingerprint) = 32");
                    table.CheckConstraint("ck_staff_bookings_key_format", "idempotency_key ~ '^[A-Za-z0-9_-]{16,100}$'");
                    table.CheckConstraint("ck_staff_bookings_patient_registration", "patient_registration IN ('created', 'reused')");
                    table.ForeignKey(
                        name: "fk_staff_bookings_appointments_appointment_id",
                        column: x => x.appointment_id,
                        principalSchema: "booking",
                        principalTable: "appointments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointments_source",
                schema: "booking",
                table: "appointments",
                sql: "(source = 'patient' AND verification_proof_id IS NOT NULL AND created_by_staff_id IS NULL) OR (source = 'staff' AND verification_proof_id IS NULL AND created_by_staff_id IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "ix_staff_bookings_appointment_id",
                schema: "booking",
                table: "staff_bookings",
                column: "appointment_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_staff_bookings_staff_account_id_idempotency_key",
                schema: "booking",
                table: "staff_bookings",
                columns: new[] { "staff_account_id", "idempotency_key" },
                unique: true);

            migrationBuilder.Sql(
                """
                CREATE FUNCTION booking.appointment_provenance_immutable() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.source IS DISTINCT FROM OLD.source
                       OR NEW.created_by_staff_id IS DISTINCT FROM OLD.created_by_staff_id
                       OR NEW.verification_proof_id IS DISTINCT FROM OLD.verification_proof_id
                       OR NEW.patient_id IS DISTINCT FROM OLD.patient_id
                       OR NEW.reference IS DISTINCT FROM OLD.reference
                       OR NEW.created_at_utc IS DISTINCT FROM OLD.created_at_utc THEN
                        RAISE EXCEPTION 'The origin of an appointment (source, creator, proof, patient, reference, creation time) cannot change.'
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_appointments_provenance_immutable
                    BEFORE UPDATE ON booking.appointments
                    FOR EACH ROW EXECUTE FUNCTION booking.appointment_provenance_immutable();

                CREATE FUNCTION booking.staff_bookings_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'booking.staff_bookings is append-only.' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_staff_bookings_append_only
                    BEFORE UPDATE OR DELETE ON booking.staff_bookings
                    FOR EACH ROW EXECUTE FUNCTION booking.staff_bookings_append_only();

                CREATE FUNCTION booking.staff_bookings_match_appointment() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM booking.appointments a
                        WHERE a.id = NEW.appointment_id AND a.source = 'staff'
                          AND a.created_by_staff_id = NEW.staff_account_id AND a.patient_id = NEW.patient_id) THEN
                        RAISE EXCEPTION 'A staff booking record must match a staff appointment of the same staff account and patient.'
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_staff_bookings_match_appointment
                    BEFORE INSERT ON booking.staff_bookings
                    FOR EACH ROW EXECUTE FUNCTION booking.staff_bookings_match_appointment();

                CREATE FUNCTION booking.staff_appointment_requires_record() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM booking.staff_bookings b WHERE b.appointment_id = NEW.id) THEN
                        RAISE EXCEPTION 'A staff-created appointment must be committed with its staff booking record.'
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NULL;
                END;
                $$;
                CREATE CONSTRAINT TRIGGER tr_appointments_staff_record_required
                    AFTER INSERT ON booking.appointments
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW WHEN (NEW.source = 'staff')
                    EXECUTE FUNCTION booking.staff_appointment_requires_record();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM booking.staff_bookings) OR EXISTS (SELECT 1 FROM booking.appointments WHERE source <> 'patient') THEN
                        RAISE EXCEPTION 'Cannot roll back StaffBooking: staff-created appointments exist.';
                    END IF;
                END;
                $$;
                DROP TRIGGER IF EXISTS tr_appointments_staff_record_required ON booking.appointments;
                DROP FUNCTION IF EXISTS booking.staff_appointment_requires_record();
                DROP TRIGGER IF EXISTS tr_staff_bookings_match_appointment ON booking.staff_bookings;
                DROP FUNCTION IF EXISTS booking.staff_bookings_match_appointment();
                DROP TRIGGER IF EXISTS tr_staff_bookings_append_only ON booking.staff_bookings;
                DROP FUNCTION IF EXISTS booking.staff_bookings_append_only();
                DROP TRIGGER IF EXISTS tr_appointments_provenance_immutable ON booking.appointments;
                DROP FUNCTION IF EXISTS booking.appointment_provenance_immutable();
                """);

            migrationBuilder.DropTable(
                name: "staff_bookings",
                schema: "booking");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointments_source",
                schema: "booking",
                table: "appointments");

            migrationBuilder.DropColumn(
                name: "created_by_staff_id",
                schema: "booking",
                table: "appointments");

            migrationBuilder.DropColumn(
                name: "source",
                schema: "booking",
                table: "appointments");

            migrationBuilder.AlterColumn<Guid>(
                name: "verification_proof_id",
                schema: "booking",
                table: "appointments",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
