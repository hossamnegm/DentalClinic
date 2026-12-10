using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Patients.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PatientDirectoryFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_canonical_self",
                schema: "patients",
                table: "patients");

            migrationBuilder.AddColumn<string>(
                name: "address",
                schema: "patients",
                table: "patients",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "date_of_birth",
                schema: "patients",
                table: "patients",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "dob_precision",
                schema: "patients",
                table: "patients",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "email",
                schema: "patients",
                table: "patients",
                type: "character varying(254)",
                maxLength: 254,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "record_status",
                schema: "patients",
                table: "patients",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "active");

            migrationBuilder.CreateTable(
                name: "patient_merges",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_status_before = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    merged_by_staff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    merged_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    reversed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    reversed_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    reversal_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patient_merges", x => x.id);
                    table.CheckConstraint("ck_patient_merges_distinct", "source_patient_id <> target_patient_id");
                    table.CheckConstraint("ck_patient_merges_reason", "char_length(btrim(reason)) >= 1");
                    table.CheckConstraint("ck_patient_merges_reversal", "(reversed_at_utc IS NULL AND reversed_by_staff_id IS NULL AND reversal_reason IS NULL) OR (reversed_at_utc >= merged_at_utc AND reversed_by_staff_id IS NOT NULL AND reversal_reason IS NOT NULL AND char_length(btrim(reversal_reason)) >= 1)");
                    table.CheckConstraint("ck_patient_merges_source_status", "source_status_before IN ('active', 'archived')");
                    table.ForeignKey(
                        name: "fk_patient_merges_patients_source_patient_id",
                        column: x => x.source_patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_patient_merges_patients_target_patient_id",
                        column: x => x.target_patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "patient_registration_keys",
                schema: "patients",
                columns: table => new
                {
                    staff_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    fingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patient_registration_keys", x => new { x.staff_account_id, x.key });
                    table.CheckConstraint("ck_patient_registration_keys_fingerprint", "octet_length(fingerprint) = 32");
                    table.CheckConstraint("ck_patient_registration_keys_key", "char_length(key) BETWEEN 8 AND 128");
                    table.ForeignKey(
                        name: "fk_patient_registration_keys_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "patient_relationships",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    related_patient_id = table.Column<Guid>(type: "uuid", nullable: true),
                    related_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    related_phone_e164 = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    is_primary = table.Column<bool>(type: "boolean", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_staff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    ended_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ended_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    end_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patient_relationships", x => x.id);
                    table.CheckConstraint("ck_patient_relationships_ended", "(ended_at_utc IS NULL AND ended_by_staff_id IS NULL AND end_reason IS NULL) OR (ended_at_utc >= created_at_utc AND ended_by_staff_id IS NOT NULL AND end_reason IS NOT NULL AND NOT is_primary)");
                    table.CheckConstraint("ck_patient_relationships_kind", "kind IN ('parent', 'guardian', 'spouse', 'child', 'sibling', 'emergency', 'other')");
                    table.CheckConstraint("ck_patient_relationships_not_self", "related_patient_id IS NULL OR related_patient_id <> patient_id");
                    table.CheckConstraint("ck_patient_relationships_party", "(related_patient_id IS NOT NULL AND related_name IS NULL AND related_phone_e164 IS NULL) OR (related_patient_id IS NULL AND related_name IS NOT NULL AND related_phone_e164 IS NOT NULL AND char_length(btrim(related_name)) BETWEEN 2 AND 100 AND related_phone_e164 ~ '^\\+[1-9][0-9]{7,14}$')");
                    table.ForeignKey(
                        name: "fk_patient_relationships_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_patient_relationships_patients_related_patient_id",
                        column: x => x.related_patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "patient_revisions",
                schema: "patients",
                columns: table => new
                {
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    snapshot = table.Column<string>(type: "jsonb", nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    changed_by_staff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    changed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patient_revisions", x => new { x.patient_id, x.version });
                    table.CheckConstraint("ck_patient_revisions_action", "action IN ('registered', 'demographics', 'archived', 'reactivated', 'merged_away', 'merge_target', 'merge_reversed', 'merge_target_reversed', 'contact_added', 'contact_ended', 'relationship_added', 'relationship_ended')");
                    table.CheckConstraint("ck_patient_revisions_reason", "reason IS NULL OR char_length(btrim(reason)) >= 1");
                    table.CheckConstraint("ck_patient_revisions_snapshot", "jsonb_typeof(snapshot) = 'object'");
                    table.CheckConstraint("ck_patient_revisions_version", "version >= 1");
                    table.ForeignKey(
                        name: "fk_patient_revisions_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "patient_merge_members",
                schema: "patients",
                columns: table => new
                {
                    merge_id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patient_merge_members", x => new { x.merge_id, x.patient_id });
                    table.ForeignKey(
                        name: "fk_patient_merge_members_patient_merges_merge_id",
                        column: x => x.merge_id,
                        principalSchema: "patients",
                        principalTable: "patient_merges",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_patient_merge_members_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_patients_created_at_utc_id",
                schema: "patients",
                table: "patients",
                columns: new[] { "created_at_utc", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_patients_date_of_birth",
                schema: "patients",
                table: "patients",
                column: "date_of_birth");

            migrationBuilder.CreateIndex(
                name: "ix_patients_updated_at_utc_id",
                schema: "patients",
                table: "patients",
                columns: new[] { "updated_at_utc", "id" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_address",
                schema: "patients",
                table: "patients",
                sql: "address IS NULL OR char_length(btrim(address)) BETWEEN 1 AND 300");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_canonical",
                schema: "patients",
                table: "patients",
                sql: "(record_status = 'merged') = (canonical_patient_id <> id)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_dob",
                schema: "patients",
                table: "patients",
                sql: "(date_of_birth IS NULL AND dob_precision IS NULL) OR (date_of_birth >= DATE '1900-01-01' AND dob_precision IS NOT NULL AND dob_precision IN ('exact', 'estimated'))");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_email",
                schema: "patients",
                table: "patients",
                sql: "email IS NULL OR (char_length(email) BETWEEN 3 AND 254 AND email ~ '^[^@\\s]+@[^@\\s]+$')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_record_status",
                schema: "patients",
                table: "patients",
                sql: "record_status IN ('active', 'archived', 'merged')");

            migrationBuilder.CreateIndex(
                name: "ix_patient_merge_members_patient_id",
                schema: "patients",
                table: "patient_merge_members",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ix_patient_merges_target",
                schema: "patients",
                table: "patient_merges",
                columns: new[] { "target_patient_id", "merged_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ux_patient_merges_active_source",
                schema: "patients",
                table: "patient_merges",
                column: "source_patient_id",
                unique: true,
                filter: "reversed_at_utc IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_patient_registration_keys_patient_id",
                schema: "patients",
                table: "patient_registration_keys",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ix_patient_relationships_patient_id",
                schema: "patients",
                table: "patient_relationships",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ix_patient_relationships_related_patient_id",
                schema: "patients",
                table: "patient_relationships",
                column: "related_patient_id");

            migrationBuilder.CreateIndex(
                name: "ux_patient_relationships_active_person",
                schema: "patients",
                table: "patient_relationships",
                columns: new[] { "patient_id", "related_phone_e164", "related_name", "kind" },
                unique: true,
                filter: "ended_at_utc IS NULL AND related_phone_e164 IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_patient_relationships_active_record",
                schema: "patients",
                table: "patient_relationships",
                columns: new[] { "patient_id", "related_patient_id", "kind" },
                unique: true,
                filter: "ended_at_utc IS NULL AND related_patient_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_patient_relationships_primary",
                schema: "patients",
                table: "patient_relationships",
                columns: new[] { "patient_id", "kind" },
                unique: true,
                filter: "is_primary AND ended_at_utc IS NULL");

            migrationBuilder.Sql(
                """
                -- Search only: pg_trgm (database-wide, like btree_gist; needs CREATE EXTENSION rights).
                CREATE EXTENSION IF NOT EXISTS pg_trgm;

                -- The directory search key. Stored names are never changed: lower case, NFC, Arabic diacritics and tatweel
                -- removed, alef hamza forms -> alef, alef maqsura -> ya, ta marbuta -> ha, white space collapsed.
                CREATE FUNCTION patients.search_normalize(value text) RETURNS text
                LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
                    SELECT btrim(regexp_replace(
                        regexp_replace(
                            translate(lower(normalize(value, NFC)), 'أإآٱىة', 'اااايه'),
                            '[ؐ-ًؚ-ٰٟۖ-ۜ۟-۪ۤۧۨ-ۭـ]', '', 'g'),
                        '\s+', ' ', 'g'))
                $$;

                ALTER TABLE patients.patients
                    ADD COLUMN search_name text GENERATED ALWAYS AS (patients.search_normalize(full_name)) STORED;
                CREATE INDEX ix_patients_search_name_trgm ON patients.patients USING gin (search_name gin_trgm_ops);
                CREATE INDEX ix_patients_search_name_id ON patients.patients (search_name, id);
                CREATE INDEX ix_contact_points_value_trgm ON patients.contact_points USING gin (value gin_trgm_ops)
                    WHERE ended_at_utc IS NULL;

                -- EDHR-002C record rules, in addition to tr_patients_guard (unchanged):
                --  * a merged record's name and demographics are frozen;
                --  * a demographic or record-status change commits only with the revision of the new version;
                --  * the canonical pointer moves only as a merge listing the record dictates: to the target of an unreversed
                --    merge, or back to the source of a reversed one.
                CREATE FUNCTION patients.patients_directory_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF OLD.record_status = 'merged' AND NEW.record_status = 'merged'
                       AND (NEW.full_name, NEW.date_of_birth, NEW.dob_precision, NEW.email, NEW.address)
                           IS DISTINCT FROM (OLD.full_name, OLD.date_of_birth, OLD.dob_precision, OLD.email, OLD.address) THEN
                        RAISE EXCEPTION 'a merged record is not edited' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF (NEW.date_of_birth, NEW.dob_precision, NEW.email, NEW.address, NEW.record_status)
                           IS DISTINCT FROM (OLD.date_of_birth, OLD.dob_precision, OLD.email, OLD.address, OLD.record_status)
                       AND NOT (NEW.version > OLD.version AND EXISTS (
                           SELECT 1 FROM patients.patient_revisions r WHERE r.patient_id = NEW.id AND r.version = NEW.version)) THEN
                        RAISE EXCEPTION 'a demographic or record status change needs its revision' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.canonical_patient_id IS DISTINCT FROM OLD.canonical_patient_id
                       AND NOT EXISTS (
                           SELECT 1 FROM patients.patient_merge_members mm JOIN patients.patient_merges g ON g.id = mm.merge_id
                            WHERE mm.patient_id = NEW.id
                              AND ((g.reversed_at_utc IS NULL AND g.target_patient_id = NEW.canonical_patient_id)
                                OR (g.reversed_at_utc IS NOT NULL AND g.source_patient_id = NEW.canonical_patient_id))) THEN
                        RAISE EXCEPTION 'the canonical record changes only through a merge' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_patients_directory_guard BEFORE UPDATE ON patients.patients
                    FOR EACH ROW EXECUTE FUNCTION patients.patients_directory_guard();

                -- Nothing new attaches to a merged record: no contact, grant or relationship (either side). The record row is
                -- share-locked, so a concurrent merge (which locks it FOR UPDATE) is serialized with the insert.
                CREATE FUNCTION patients.refuse_merged_record() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                    ids uuid[];
                BEGIN
                    IF TG_TABLE_NAME = 'patient_relationships' THEN
                        ids := ARRAY[NEW.patient_id, NEW.related_patient_id];
                    ELSE
                        ids := ARRAY[NEW.patient_id];
                    END IF;
                    IF EXISTS (SELECT 1 FROM (SELECT record_status FROM patients.patients WHERE id = ANY(ids) ORDER BY id FOR SHARE) s
                               WHERE s.record_status = 'merged') THEN
                        RAISE EXCEPTION 'nothing new attaches to a merged record'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'ck_not_merged_record';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_contact_points_not_merged BEFORE INSERT ON patients.contact_points
                    FOR EACH ROW EXECUTE FUNCTION patients.refuse_merged_record();
                CREATE TRIGGER tr_channel_grants_not_merged BEFORE INSERT ON patients.channel_grants
                    FOR EACH ROW EXECUTE FUNCTION patients.refuse_merged_record();
                CREATE TRIGGER tr_patient_relationships_not_merged BEFORE INSERT ON patients.patient_relationships
                    FOR EACH ROW EXECUTE FUNCTION patients.refuse_merged_record();

                CREATE FUNCTION patients.directory_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% is append-only', TG_TABLE_NAME USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_patient_revisions_append_only BEFORE UPDATE OR DELETE ON patients.patient_revisions
                    FOR EACH ROW EXECUTE FUNCTION patients.directory_append_only();
                CREATE TRIGGER tr_patient_revisions_no_truncate BEFORE TRUNCATE ON patients.patient_revisions
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.directory_append_only();
                CREATE TRIGGER tr_patient_merge_members_append_only BEFORE UPDATE OR DELETE ON patients.patient_merge_members
                    FOR EACH ROW EXECUTE FUNCTION patients.directory_append_only();
                CREATE TRIGGER tr_patient_merge_members_no_truncate BEFORE TRUNCATE ON patients.patient_merge_members
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.directory_append_only();
                CREATE TRIGGER tr_patient_registration_keys_append_only BEFORE UPDATE OR DELETE ON patients.patient_registration_keys
                    FOR EACH ROW EXECUTE FUNCTION patients.directory_append_only();
                CREATE TRIGGER tr_patient_registration_keys_no_truncate BEFORE TRUNCATE ON patients.patient_registration_keys
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.directory_append_only();

                -- A merge is immutable except its one reversal.
                CREATE FUNCTION patients.patient_merges_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'UPDATE' AND OLD.reversed_at_utc IS NULL AND NEW.reversed_at_utc IS NOT NULL
                       AND (NEW.id, NEW.source_patient_id, NEW.target_patient_id, NEW.source_status_before, NEW.reason,
                            NEW.merged_by_staff_id, NEW.merged_at_utc)
                           IS NOT DISTINCT FROM
                           (OLD.id, OLD.source_patient_id, OLD.target_patient_id, OLD.source_status_before, OLD.reason,
                            OLD.merged_by_staff_id, OLD.merged_at_utc) THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'patient merges are immutable except one reversal' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_patient_merges_guard BEFORE UPDATE OR DELETE ON patients.patient_merges
                    FOR EACH ROW EXECUTE FUNCTION patients.patient_merges_guard();
                CREATE TRIGGER tr_patient_merges_no_truncate BEFORE TRUNCATE ON patients.patient_merges
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.patient_merges_guard();

                -- Relationships are ended (or their primary flag moved while active), never rewritten or deleted.
                CREATE FUNCTION patients.patient_relationships_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'UPDATE' AND OLD.ended_at_utc IS NULL
                       AND (NEW.id, NEW.patient_id, NEW.kind, NEW.related_patient_id, NEW.related_name, NEW.related_phone_e164,
                            NEW.created_at_utc, NEW.created_by_staff_id)
                           IS NOT DISTINCT FROM
                           (OLD.id, OLD.patient_id, OLD.kind, OLD.related_patient_id, OLD.related_name, OLD.related_phone_e164,
                            OLD.created_at_utc, OLD.created_by_staff_id) THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'relationships are ended, never rewritten or deleted' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_patient_relationships_guard BEFORE UPDATE OR DELETE ON patients.patient_relationships
                    FOR EACH ROW EXECUTE FUNCTION patients.patient_relationships_guard();
                CREATE TRIGGER tr_patient_relationships_no_truncate BEFORE TRUNCATE ON patients.patient_relationships
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.patient_relationships_guard();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Schema rollback only while no EDHR-002C evidence exists: otherwise registrations, revisions, relationships,
            // merges, demographics or archive states would be destroyed. One transaction under exclusive locks; any
            // refusal changes nothing. pg_trgm is kept (database-wide).
            migrationBuilder.Sql(
                """
                LOCK TABLE patients.patients, patients.patient_revisions, patients.patient_relationships, patients.patient_merges,
                    patients.patient_merge_members, patients.patient_registration_keys IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM patients.patient_revisions)
                       OR EXISTS (SELECT 1 FROM patients.patient_relationships)
                       OR EXISTS (SELECT 1 FROM patients.patient_merges)
                       OR EXISTS (SELECT 1 FROM patients.patient_registration_keys)
                       OR EXISTS (SELECT 1 FROM patients.patients
                                  WHERE record_status <> 'active' OR date_of_birth IS NOT NULL OR email IS NOT NULL
                                     OR address IS NOT NULL OR canonical_patient_id <> id) THEN
                        RAISE EXCEPTION 'Cannot roll back PatientDirectoryFoundation: EDHR-002C directory data exists.';
                    END IF;
                END;
                $$;

                DROP TRIGGER tr_patients_directory_guard ON patients.patients;
                DROP TRIGGER tr_contact_points_not_merged ON patients.contact_points;
                DROP TRIGGER tr_channel_grants_not_merged ON patients.channel_grants;
                DROP INDEX patients.ix_contact_points_value_trgm;
                ALTER TABLE patients.patients DROP COLUMN search_name;
                """);

            migrationBuilder.DropTable(
                name: "patient_merge_members",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "patient_registration_keys",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "patient_relationships",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "patient_revisions",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "patient_merges",
                schema: "patients");

            migrationBuilder.DropIndex(
                name: "ix_patients_created_at_utc_id",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropIndex(
                name: "ix_patients_date_of_birth",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropIndex(
                name: "ix_patients_updated_at_utc_id",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_address",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_canonical",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_dob",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_email",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_record_status",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropColumn(
                name: "address",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropColumn(
                name: "date_of_birth",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropColumn(
                name: "dob_precision",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropColumn(
                name: "email",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropColumn(
                name: "record_status",
                schema: "patients",
                table: "patients");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_canonical_self",
                schema: "patients",
                table: "patients",
                sql: "canonical_patient_id = id");

            migrationBuilder.Sql(
                """
                DROP FUNCTION patients.patients_directory_guard();
                DROP FUNCTION patients.refuse_merged_record();
                DROP FUNCTION patients.directory_append_only();
                DROP FUNCTION patients.patient_merges_guard();
                DROP FUNCTION patients.patient_relationships_guard();
                DROP FUNCTION patients.search_normalize(text);
                """);
        }
    }
}
