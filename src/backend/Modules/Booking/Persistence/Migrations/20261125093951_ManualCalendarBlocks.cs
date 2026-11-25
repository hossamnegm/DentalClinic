using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Booking.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ManualCalendarBlocks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "calendar_blocks",
                schema: "booking",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    calendar_entry_id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    time_zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    created_by_staff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    request_fingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    released_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    released_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_calendar_blocks", x => x.id);
                    table.CheckConstraint("ck_calendar_blocks_fingerprint_length", "octet_length(request_fingerprint) = 32");
                    table.CheckConstraint("ck_calendar_blocks_key_format", "idempotency_key ~ '^[A-Za-z0-9_-]{16,100}$'");
                    table.CheckConstraint("ck_calendar_blocks_reason", "char_length(reason) BETWEEN 1 AND 500");
                    table.CheckConstraint("ck_calendar_blocks_release", "(released_at_utc IS NULL AND released_by_staff_id IS NULL AND version = 1) OR (released_at_utc IS NOT NULL AND released_by_staff_id IS NOT NULL AND version = 2)");
                    table.ForeignKey(
                        name: "fk_calendar_blocks_calendar_entries_calendar_entry_id",
                        column: x => x.calendar_entry_id,
                        principalSchema: "booking",
                        principalTable: "calendar_entries",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "calendar_block_history",
                schema: "booking",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    block_id = table.Column<Guid>(type: "uuid", nullable: false),
                    action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version_after = table.Column<int>(type: "integer", nullable: false),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_calendar_block_history", x => x.id);
                    table.CheckConstraint("ck_calendar_block_history_action", "action IN ('created', 'released')");
                    table.CheckConstraint("ck_calendar_block_history_version", "version_after IN (1, 2)");
                    table.ForeignKey(
                        name: "fk_calendar_block_history_calendar_blocks_block_id",
                        column: x => x.block_id,
                        principalSchema: "booking",
                        principalTable: "calendar_blocks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_calendar_block_history_block_id_action",
                schema: "booking",
                table: "calendar_block_history",
                columns: new[] { "block_id", "action" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_calendar_blocks_calendar_entry_id",
                schema: "booking",
                table: "calendar_blocks",
                column: "calendar_entry_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_calendar_blocks_created_by_staff_id_idempotency_key",
                schema: "booking",
                table: "calendar_blocks",
                columns: new[] { "created_by_staff_id", "idempotency_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_calendar_blocks_doctor_id",
                schema: "booking",
                table: "calendar_blocks",
                column: "doctor_id");

            // History is append-only; a block's metadata may only point at a calendar entry of kind 'block'.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION booking.calendar_block_history_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'booking.calendar_block_history is append-only' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_calendar_block_history_append_only
                    BEFORE UPDATE OR DELETE ON booking.calendar_block_history
                    FOR EACH ROW EXECUTE FUNCTION booking.calendar_block_history_append_only();

                CREATE FUNCTION booking.calendar_blocks_entry_kind() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.calendar_entry_id IS DISTINCT FROM OLD.calendar_entry_id OR NEW.doctor_id IS DISTINCT FROM OLD.doctor_id THEN
                        IF NOT EXISTS (SELECT 1 FROM booking.calendar_entries e
                                       WHERE e.id = NEW.calendar_entry_id AND e.kind = 'block' AND e.doctor_id = NEW.doctor_id) THEN
                            RAISE EXCEPTION 'calendar_blocks must reference a block entry of the same doctor' USING ERRCODE = 'check_violation';
                        END IF;
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_calendar_blocks_entry_kind
                    BEFORE INSERT OR UPDATE ON booking.calendar_blocks
                    FOR EACH ROW EXECUTE FUNCTION booking.calendar_blocks_entry_kind();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse once any block exists (whole rollback is one transaction): dropping the metadata would leave
            // anonymous active block entries occupying the calendar.
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM booking.calendar_blocks) OR EXISTS (SELECT 1 FROM booking.calendar_block_history) THEN
                        RAISE EXCEPTION 'Cannot roll back ManualCalendarBlocks: manual calendar blocks exist.';
                    END IF;
                END;
                $$;
                DROP TRIGGER IF EXISTS tr_calendar_block_history_append_only ON booking.calendar_block_history;
                DROP FUNCTION IF EXISTS booking.calendar_block_history_append_only();
                DROP TRIGGER IF EXISTS tr_calendar_blocks_entry_kind ON booking.calendar_blocks;
                DROP FUNCTION IF EXISTS booking.calendar_blocks_entry_kind();
                """);

            migrationBuilder.DropTable(
                name: "calendar_block_history",
                schema: "booking");

            migrationBuilder.DropTable(
                name: "calendar_blocks",
                schema: "booking");
        }
    }
}
