using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Booking.Persistence.Migrations
{
    /// <summary>
    /// MVP-012 (DEC-024): additive. The clinic booking policy becomes ONE Booking-owned row (<c>booking.booking_policy</c>,
    /// id 1) plus an append-only edit audit (<c>booking.booking_policy_history</c>). The row is initialized exactly once
    /// with the owner-approved <c>Africa/Cairo</c> / 15 / 60 / 30 (version 1, no staff actor); re-running the insert is a
    /// no-op. No appointment, calendar entry, outbox message, doctor or patient row is touched.
    /// Triggers: the row cannot be deleted; an update must bump the version by exactly 1, name a staff actor and keep the
    /// (read-only) zone; every update must commit together with its matching audit entry; the audit is append-only and
    /// cannot run ahead of the policy. Rollback is refused once an audited edit exists (it would destroy the audit).
    /// </summary>
    public partial class BookingSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "booking_policy",
                schema: "booking",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false),
                    time_zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    slot_increment_minutes = table.Column<int>(type: "integer", nullable: false),
                    minimum_lead_time_minutes = table.Column<int>(type: "integer", nullable: false),
                    maximum_days_ahead = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_booking_policy", x => x.id);
                    table.CheckConstraint("ck_booking_policy_actor", "updated_by_staff_id IS NOT NULL OR version = 1");
                    table.CheckConstraint("ck_booking_policy_days_ahead", "maximum_days_ahead BETWEEN 0 AND 90");
                    table.CheckConstraint("ck_booking_policy_lead_time", "minimum_lead_time_minutes BETWEEN 0 AND 10080");
                    table.CheckConstraint("ck_booking_policy_singleton", "id = 1");
                    table.CheckConstraint("ck_booking_policy_slot_increment", "slot_increment_minutes BETWEEN 5 AND 240");
                    table.CheckConstraint("ck_booking_policy_time_zone_id", "time_zone_id ~ '^[A-Za-z][A-Za-z0-9_+-]*(/[A-Za-z0-9_+-]+)*$'");
                    table.CheckConstraint("ck_booking_policy_version", "version >= 1");
                });

            migrationBuilder.CreateTable(
                name: "booking_policy_history",
                schema: "booking",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    from_version = table.Column<int>(type: "integer", nullable: false),
                    to_version = table.Column<int>(type: "integer", nullable: false),
                    changed_by_staff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    changed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    time_zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    from_slot_increment_minutes = table.Column<int>(type: "integer", nullable: false),
                    to_slot_increment_minutes = table.Column<int>(type: "integer", nullable: false),
                    from_minimum_lead_time_minutes = table.Column<int>(type: "integer", nullable: false),
                    to_minimum_lead_time_minutes = table.Column<int>(type: "integer", nullable: false),
                    from_maximum_days_ahead = table.Column<int>(type: "integer", nullable: false),
                    to_maximum_days_ahead = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_booking_policy_history", x => x.id);
                    table.CheckConstraint("ck_booking_policy_history_changed", "from_slot_increment_minutes <> to_slot_increment_minutes OR from_minimum_lead_time_minutes <> to_minimum_lead_time_minutes OR from_maximum_days_ahead <> to_maximum_days_ahead");
                    table.CheckConstraint("ck_booking_policy_history_days_ahead", "to_maximum_days_ahead BETWEEN 0 AND 90");
                    table.CheckConstraint("ck_booking_policy_history_lead_time", "to_minimum_lead_time_minutes BETWEEN 0 AND 10080");
                    table.CheckConstraint("ck_booking_policy_history_slot_increment", "to_slot_increment_minutes BETWEEN 5 AND 240");
                    table.CheckConstraint("ck_booking_policy_history_versions", "from_version >= 1 AND to_version = from_version + 1");
                });

            migrationBuilder.CreateIndex(
                name: "ix_booking_policy_history_to_version",
                schema: "booking",
                table: "booking_policy_history",
                column: "to_version",
                unique: true);

            migrationBuilder.Sql(
                """
                INSERT INTO booking.booking_policy
                    (id, time_zone_id, slot_increment_minutes, minimum_lead_time_minutes, maximum_days_ahead, version, updated_at_utc, updated_by_staff_id)
                VALUES (1, 'Africa/Cairo', 15, 60, 30, 1, now(), NULL)
                ON CONFLICT (id) DO NOTHING;

                CREATE FUNCTION booking.booking_policy_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'The booking policy row cannot be deleted.' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.id <> OLD.id OR NEW.version <> OLD.version + 1 OR NEW.updated_by_staff_id IS NULL
                       OR NEW.time_zone_id IS DISTINCT FROM OLD.time_zone_id THEN
                        RAISE EXCEPTION 'A booking policy edit must bump the version by exactly 1, name the staff actor and keep the clinic time zone.'
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_booking_policy_guard
                    BEFORE UPDATE OR DELETE ON booking.booking_policy
                    FOR EACH ROW EXECUTE FUNCTION booking.booking_policy_guard();

                CREATE FUNCTION booking.booking_policy_requires_audit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM booking.booking_policy_history h
                        WHERE h.from_version = OLD.version AND h.to_version = NEW.version
                          AND h.changed_by_staff_id = NEW.updated_by_staff_id AND h.time_zone_id = NEW.time_zone_id
                          AND h.from_slot_increment_minutes = OLD.slot_increment_minutes AND h.to_slot_increment_minutes = NEW.slot_increment_minutes
                          AND h.from_minimum_lead_time_minutes = OLD.minimum_lead_time_minutes AND h.to_minimum_lead_time_minutes = NEW.minimum_lead_time_minutes
                          AND h.from_maximum_days_ahead = OLD.maximum_days_ahead AND h.to_maximum_days_ahead = NEW.maximum_days_ahead) THEN
                        RAISE EXCEPTION 'A booking policy edit must be committed with its matching audit entry.' USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NULL;
                END;
                $$;
                CREATE CONSTRAINT TRIGGER tr_booking_policy_requires_audit
                    AFTER UPDATE ON booking.booking_policy
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION booking.booking_policy_requires_audit();

                CREATE FUNCTION booking.booking_policy_history_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'booking.booking_policy_history is append-only.' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_booking_policy_history_append_only
                    BEFORE UPDATE OR DELETE ON booking.booking_policy_history
                    FOR EACH ROW EXECUTE FUNCTION booking.booking_policy_history_append_only();

                CREATE FUNCTION booking.booking_policy_history_matches_policy() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM booking.booking_policy p WHERE p.version >= NEW.to_version) THEN
                        RAISE EXCEPTION 'A booking policy audit entry cannot precede the policy version it records.' USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NULL;
                END;
                $$;
                CREATE CONSTRAINT TRIGGER tr_booking_policy_history_matches_policy
                    AFTER INSERT ON booking.booking_policy_history
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION booking.booking_policy_history_matches_policy();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM booking.booking_policy_history) THEN
                        RAISE EXCEPTION 'Cannot roll back BookingSettings: audited booking policy edits exist.';
                    END IF;
                END;
                $$;
                DROP TRIGGER IF EXISTS tr_booking_policy_history_matches_policy ON booking.booking_policy_history;
                DROP FUNCTION IF EXISTS booking.booking_policy_history_matches_policy();
                DROP TRIGGER IF EXISTS tr_booking_policy_history_append_only ON booking.booking_policy_history;
                DROP FUNCTION IF EXISTS booking.booking_policy_history_append_only();
                DROP TRIGGER IF EXISTS tr_booking_policy_requires_audit ON booking.booking_policy;
                DROP FUNCTION IF EXISTS booking.booking_policy_requires_audit();
                DROP TRIGGER IF EXISTS tr_booking_policy_guard ON booking.booking_policy;
                DROP FUNCTION IF EXISTS booking.booking_policy_guard();
                """);

            migrationBuilder.DropTable(
                name: "booking_policy",
                schema: "booking");

            migrationBuilder.DropTable(
                name: "booking_policy_history",
                schema: "booking");
        }
    }
}
