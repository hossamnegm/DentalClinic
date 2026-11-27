using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Booking.Persistence.Migrations
{
    /// <summary>
    /// MVP-014 (DEC-026), additive: the terminal status <c>no_show</c> is accepted by the appointment and history status
    /// CHECKs; <c>staff_bookings</c> gains <c>booking_mode</c> ('regular' default, so every existing record reads as a
    /// regular booking without an UPDATE) and <c>immediate_reason</c>, tied together by a CHECK. The append-only triggers
    /// keep both immutable. No row is changed; nothing runs at startup. Down refuses once any No-show or immediate
    /// booking exists, so audit evidence is never dropped.
    /// </summary>
    public partial class AppointmentOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_appointments_status",
                schema: "booking",
                table: "appointments");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointment_history_from_status",
                schema: "booking",
                table: "appointment_history");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointment_history_to_status",
                schema: "booking",
                table: "appointment_history");

            migrationBuilder.AddColumn<string>(
                name: "booking_mode",
                schema: "booking",
                table: "staff_bookings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "regular");

            migrationBuilder.AddColumn<string>(
                name: "immediate_reason",
                schema: "booking",
                table: "staff_bookings",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_staff_bookings_booking_mode",
                schema: "booking",
                table: "staff_bookings",
                sql: "booking_mode IN ('regular', 'immediate')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_staff_bookings_immediate_reason",
                schema: "booking",
                table: "staff_bookings",
                sql: "(booking_mode = 'regular' AND immediate_reason IS NULL) OR (booking_mode = 'immediate' AND immediate_reason IS NOT NULL AND length(btrim(immediate_reason)) BETWEEN 1 AND 500)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointments_status",
                schema: "booking",
                table: "appointments",
                sql: "status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled', 'no_show')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointment_history_from_status",
                schema: "booking",
                table: "appointment_history",
                sql: "from_status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled', 'no_show')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointment_history_to_status",
                schema: "booking",
                table: "appointment_history",
                sql: "to_status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled', 'no_show')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM booking.appointments WHERE status = 'no_show')
                       OR EXISTS (SELECT 1 FROM booking.appointment_history WHERE from_status = 'no_show' OR to_status = 'no_show')
                       OR EXISTS (SELECT 1 FROM booking.staff_bookings WHERE booking_mode <> 'regular') THEN
                        RAISE EXCEPTION 'Cannot roll back AppointmentOperations: No-show or immediate staff booking records exist.'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                END;
                $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "ck_staff_bookings_booking_mode",
                schema: "booking",
                table: "staff_bookings");

            migrationBuilder.DropCheckConstraint(
                name: "ck_staff_bookings_immediate_reason",
                schema: "booking",
                table: "staff_bookings");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointments_status",
                schema: "booking",
                table: "appointments");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointment_history_from_status",
                schema: "booking",
                table: "appointment_history");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointment_history_to_status",
                schema: "booking",
                table: "appointment_history");

            migrationBuilder.DropColumn(
                name: "booking_mode",
                schema: "booking",
                table: "staff_bookings");

            migrationBuilder.DropColumn(
                name: "immediate_reason",
                schema: "booking",
                table: "staff_bookings");

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointments_status",
                schema: "booking",
                table: "appointments",
                sql: "status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointment_history_from_status",
                schema: "booking",
                table: "appointment_history",
                sql: "from_status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointment_history_to_status",
                schema: "booking",
                table: "appointment_history",
                sql: "to_status IN ('confirmed', 'checked_in', 'in_progress', 'completed', 'cancelled')");
        }
    }
}
