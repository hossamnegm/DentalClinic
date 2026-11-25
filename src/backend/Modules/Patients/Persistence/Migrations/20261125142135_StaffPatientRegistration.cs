using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Patients.Persistence.Migrations
{
    /// <summary>
    /// MVP-010 (DEC-023): additive. Every existing patient was created by an OTP verification and is backfilled as
    /// <c>otp</c> (no row is otherwise changed); staff-entered patients are <c>staff</c> with their staff account. The
    /// column has no default afterwards: every insert states its source explicitly. Rollback is refused once a
    /// staff-entered patient exists, so that provenance is never silently dropped.
    /// </summary>
    public partial class StaffPatientRegistration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "registered_by_staff_id",
                schema: "patients",
                table: "patients",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "registered_via",
                schema: "patients",
                table: "patients",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "otp"); // backfills every existing (OTP-created) patient

            migrationBuilder.Sql("ALTER TABLE patients.patients ALTER COLUMN registered_via DROP DEFAULT;");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_registration",
                schema: "patients",
                table: "patients",
                sql: "(registered_via = 'otp' AND registered_by_staff_id IS NULL) OR (registered_via = 'staff' AND registered_by_staff_id IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM patients.patients WHERE registered_via <> 'otp') THEN
                        RAISE EXCEPTION 'Cannot roll back StaffPatientRegistration: staff-entered patients exist.';
                    END IF;
                END;
                $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_registration",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropColumn(
                name: "registered_by_staff_id",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropColumn(
                name: "registered_via",
                schema: "patients",
                table: "patients");
        }
    }
}
