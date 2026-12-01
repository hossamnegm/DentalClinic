using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Booking.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AppointmentSubjects : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "appointment_subjects",
                schema: "booking",
                columns: table => new
                {
                    appointment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<int>(type: "integer", nullable: false),
                    subject_patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    assigned_by_staff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    assigned_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_appointment_subjects", x => new { x.appointment_id, x.sequence });
                    table.CheckConstraint("ck_appointment_subjects_reason", "reason IS NULL OR char_length(btrim(reason)) BETWEEN 1 AND 500");
                    table.CheckConstraint("ck_appointment_subjects_sequence", "sequence >= 1");
                    table.ForeignKey(
                        name: "fk_appointment_subjects_appointments_appointment_id",
                        column: x => x.appointment_id,
                        principalSchema: "booking",
                        principalTable: "appointments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            // EDHR-002B M3. booking.appointments is not altered. The appointment row lock serializes assignments with
            // status changes; history is append-only. Existing appointments get no row: their subject is unconfirmed.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION booking.appointment_subjects_insert_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                    appointment_status text;
                    booking_patient uuid;
                    latest integer;
                BEGIN
                    SELECT status, patient_id INTO appointment_status, booking_patient
                    FROM booking.appointments WHERE id = NEW.appointment_id FOR UPDATE;
                    IF appointment_status IS NULL OR appointment_status NOT IN ('confirmed', 'checked_in') THEN
                        RAISE EXCEPTION 'a visit subject is recorded only while confirmed or checked in'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'ck_appointment_subjects_status';
                    END IF;
                    IF NEW.subject_patient_id <> booking_patient AND NEW.reason IS NULL THEN
                        RAISE EXCEPTION 'a different subject needs a reason'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'ck_appointment_subjects_different_reason';
                    END IF;
                    SELECT coalesce(max(sequence), 0) INTO latest
                    FROM booking.appointment_subjects WHERE appointment_id = NEW.appointment_id;
                    IF NEW.sequence <> latest + 1 THEN
                        RAISE EXCEPTION 'subject history is appended in order'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'ck_appointment_subjects_order';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_appointment_subjects_insert_guard BEFORE INSERT ON booking.appointment_subjects
                    FOR EACH ROW EXECUTE FUNCTION booking.appointment_subjects_insert_guard();

                CREATE FUNCTION booking.appointment_subjects_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'booking.appointment_subjects is append-only' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_appointment_subjects_append_only BEFORE UPDATE OR DELETE ON booking.appointment_subjects
                    FOR EACH ROW EXECUTE FUNCTION booking.appointment_subjects_append_only();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Never discard recorded subject history.
            migrationBuilder.Sql(
                """
                LOCK TABLE booking.appointment_subjects IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM booking.appointment_subjects) THEN
                        RAISE EXCEPTION 'Cannot roll back AppointmentSubjects: visit subject history exists.';
                    END IF;
                END;
                $$;
                """);

            migrationBuilder.DropTable(
                name: "appointment_subjects",
                schema: "booking");

            migrationBuilder.Sql(
                """
                DROP FUNCTION booking.appointment_subjects_insert_guard();
                DROP FUNCTION booking.appointment_subjects_append_only();
                """);
        }
    }
}
