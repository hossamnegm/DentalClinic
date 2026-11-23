using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Clinic.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialClinicSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "clinic");

            migrationBuilder.CreateTable(
                name: "doctors",
                schema: "clinic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_doctors", x => x.id);
                    table.CheckConstraint("ck_doctors_name_not_blank", "length(btrim(name)) > 0");
                });

            migrationBuilder.CreateTable(
                name: "services",
                schema: "clinic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    duration_minutes = table.Column<int>(type: "integer", nullable: false),
                    buffer_minutes = table.Column<int>(type: "integer", nullable: false),
                    price = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_services", x => x.id);
                    table.CheckConstraint("ck_services_buffer_minutes_non_negative", "buffer_minutes >= 0");
                    table.CheckConstraint("ck_services_duration_minutes_positive", "duration_minutes > 0");
                    table.CheckConstraint("ck_services_name_not_blank", "length(btrim(name)) > 0");
                    table.CheckConstraint("ck_services_price_non_negative", "price IS NULL OR price >= 0");
                });

            migrationBuilder.CreateTable(
                name: "doctor_schedule_exceptions",
                schema: "clinic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    local_date = table.Column<DateOnly>(type: "date", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    start_local_time = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    end_local_time = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_doctor_schedule_exceptions", x => x.id);
                    table.CheckConstraint("ck_doctor_schedule_exceptions_kind", "kind IN ('closed')");
                    table.CheckConstraint("ck_doctor_schedule_exceptions_period", "(start_local_time IS NULL AND end_local_time IS NULL) OR (start_local_time IS NOT NULL AND end_local_time IS NOT NULL AND start_local_time < end_local_time)");
                    table.ForeignKey(
                        name: "fk_doctor_schedule_exceptions_doctors_doctor_id",
                        column: x => x.doctor_id,
                        principalSchema: "clinic",
                        principalTable: "doctors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "doctor_working_hours",
                schema: "clinic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    weekday = table.Column<short>(type: "smallint", nullable: false),
                    start_local_time = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    end_local_time = table.Column<TimeOnly>(type: "time without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_doctor_working_hours", x => x.id);
                    table.CheckConstraint("ck_doctor_working_hours_start_before_end", "start_local_time < end_local_time");
                    table.CheckConstraint("ck_doctor_working_hours_weekday_range", "weekday BETWEEN 0 AND 6");
                    table.ForeignKey(
                        name: "fk_doctor_working_hours_doctors_doctor_id",
                        column: x => x.doctor_id,
                        principalSchema: "clinic",
                        principalTable: "doctors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "doctor_services",
                schema: "clinic",
                columns: table => new
                {
                    doctor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    service_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_doctor_services", x => new { x.doctor_id, x.service_id });
                    table.ForeignKey(
                        name: "fk_doctor_services_doctors_doctor_id",
                        column: x => x.doctor_id,
                        principalSchema: "clinic",
                        principalTable: "doctors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_doctor_services_services_service_id",
                        column: x => x.service_id,
                        principalSchema: "clinic",
                        principalTable: "services",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_doctor_schedule_exceptions_doctor_id_local_date",
                schema: "clinic",
                table: "doctor_schedule_exceptions",
                columns: new[] { "doctor_id", "local_date" });

            migrationBuilder.CreateIndex(
                name: "ix_doctor_services_service_id",
                schema: "clinic",
                table: "doctor_services",
                column: "service_id");

            migrationBuilder.CreateIndex(
                name: "ix_doctor_working_hours_doctor_id_weekday",
                schema: "clinic",
                table: "doctor_working_hours",
                columns: new[] { "doctor_id", "weekday" });

            // ---- Hand-written: weekly working-interval overlap invariant (not expressible in the EF model). ----
            // btree_gist lets a GiST exclusion constraint combine equality on uuid/smallint with range overlap.
            // It is database-wide and will also be needed by the Booking module, so Down() does not drop it.
            migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS btree_gist;");

            // PostgreSQL has no built-in range type over `time`; define one owned by the clinic schema.
            migrationBuilder.Sql("CREATE TYPE clinic.time_range AS RANGE (subtype = time);");

            // Same doctor + same weekday + overlapping [start, end) => rejected (SQLSTATE 23P01), also for
            // concurrent transactions. Adjacent intervals (end == next start) are allowed; different doctors
            // or weekdays never conflict.
            migrationBuilder.Sql(
                """
                ALTER TABLE clinic.doctor_working_hours
                    ADD CONSTRAINT ex_doctor_working_hours_no_overlap
                    EXCLUDE USING gist (
                        doctor_id WITH =,
                        weekday WITH =,
                        clinic.time_range(start_local_time, end_local_time, '[)') WITH &&
                    );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "doctor_schedule_exceptions",
                schema: "clinic");

            migrationBuilder.DropTable(
                name: "doctor_services",
                schema: "clinic");

            migrationBuilder.DropTable(
                name: "doctor_working_hours",
                schema: "clinic");

            migrationBuilder.DropTable(
                name: "services",
                schema: "clinic");

            migrationBuilder.DropTable(
                name: "doctors",
                schema: "clinic");

            // The exclusion constraint was dropped with doctor_working_hours; the range type can go now.
            // btree_gist is intentionally kept (database-wide, shared with other modules).
            migrationBuilder.Sql("DROP TYPE IF EXISTS clinic.time_range;");
        }
    }
}
