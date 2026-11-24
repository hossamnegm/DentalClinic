using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Booking.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialBookingSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "booking");

            migrationBuilder.CreateTable(
                name: "calendar_entries",
                schema: "booking",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    start_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    end_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_calendar_entries", x => x.id);
                    table.CheckConstraint("ck_calendar_entries_end_after_start", "end_at_utc > start_at_utc");
                    table.CheckConstraint("ck_calendar_entries_kind", "kind IN ('appointment', 'block')");
                });

            migrationBuilder.CreateIndex(
                name: "ix_calendar_entries_doctor_id_start_at_utc",
                schema: "booking",
                table: "calendar_entries",
                columns: new[] { "doctor_id", "start_at_utc" });

            // ---- Hand-written invariant (EF Core cannot model exclusion constraints) -------------------------
            // btree_gist lets one GiST constraint combine uuid equality with range overlap. Idempotent: the
            // Clinic migration may already have created it (the extension is database-wide).
            migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS btree_gist;");

            // Two ACTIVE entries of the same doctor may never overlap. Half-open '[)' ranges: an entry may start
            // exactly when another ends. Inactive (released) entries are history and never conflict. Violations
            // raise SQLSTATE 23P01, including between concurrent transactions (the database arbitrates).
            migrationBuilder.Sql(
                """
                ALTER TABLE booking.calendar_entries
                    ADD CONSTRAINT ex_calendar_entries_doctor_no_overlap
                    EXCLUDE USING gist (
                        doctor_id WITH =,
                        tstzrange(start_at_utc, end_at_utc, '[)') WITH &&
                    ) WHERE (is_active);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping the table drops ex_calendar_entries_doctor_no_overlap with it.
            // btree_gist is intentionally kept (database-wide, also used by the Clinic schema).
            migrationBuilder.DropTable(
                name: "calendar_entries",
                schema: "booking");
        }
    }
}
