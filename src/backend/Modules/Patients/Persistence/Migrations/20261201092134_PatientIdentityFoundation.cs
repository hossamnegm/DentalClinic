using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Patients.Persistence.Migrations
{
    /// <summary>
    /// EDHR-002B M2 (docs/edhr/IDENTITY_AND_MIGRATION.md). Additive and deterministic:
    /// <list type="bullet">
    /// <item>every existing patient keeps its id, name, phone and timestamps, gets a record number in
    ///   <c>(created_at_utc, id)</c> order, stays <c>unverified</c> (clinical hold), and gets one contact and one grant for
    ///   its phone, dated at the record's creation so unexpired proofs keep working;</item>
    /// <item>existing management proofs are marked <c>legacy</c>: they stay limited to the patient they recorded, and one
    ///   that recorded none never gains access;</item>
    /// <item>database rules: immutable record id and number, one active grant per phone before activation, immutable
    ///   grants, one-way markers, append-only name revisions, and a compatibility trigger for inserts of an EDHR-002A
    ///   rollback build.</item>
    /// </list>
    /// No appointment, proof, idempotency or outbox row is rewritten. <c>Down</c> refuses unless the data is still exactly
    /// the backfill; application rollback (schema kept) is a separate, checked procedure (docs/edhr/ROLLBACK_RUNBOOK.md).
    /// </summary>
    public partial class PatientIdentityFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                LOCK TABLE patients.patients, patients.management_proofs IN ACCESS EXCLUSIVE MODE;

                ALTER TABLE patients.patients ALTER COLUMN phone_e164 DROP NOT NULL;
                ALTER TABLE patients.patients
                    ADD COLUMN record_number character varying(32),
                    ADD COLUMN canonical_patient_id uuid,
                    ADD COLUMN identity_status character varying(16) NOT NULL DEFAULT 'unverified',
                    ADD COLUMN version integer NOT NULL DEFAULT 1;
                ALTER TABLE patients.management_proofs
                    ADD COLUMN authority character varying(16) NOT NULL DEFAULT 'legacy';
                ALTER TABLE patients.management_proofs
                    ADD CONSTRAINT ck_management_proofs_authority CHECK (authority IN ('legacy', 'grants'));

                CREATE SEQUENCE patients.record_number_seq AS bigint MINVALUE 1 START WITH 1 NO CYCLE;

                CREATE FUNCTION patients.damm_check_digit(digits text) RETURNS integer LANGUAGE plpgsql IMMUTABLE STRICT AS $$
                DECLARE
                    damm constant text := '0317598642709215486342068713591750983426612304597836742095815869720134894536201794386172052581436790';
                    interim integer := 0;
                BEGIN
                    IF digits !~ '^[0-9]+$' THEN
                        RAISE EXCEPTION 'damm_check_digit expects digits' USING ERRCODE = 'invalid_parameter_value';
                    END IF;
                    FOR i IN 1..length(digits) LOOP
                        interim := substr(damm, interim * 10 + substr(digits, i, 1)::integer + 1, 1)::integer;
                    END LOOP;
                    RETURN interim;
                END;
                $$;

                -- Padded to AT LEAST six digits (lpad would truncate longer values), then the check digit.
                CREATE FUNCTION patients.format_record_number(n bigint) RETURNS text LANGUAGE sql IMMUTABLE STRICT AS $$
                    SELECT 'P-' || s.d || patients.damm_check_digit(s.d)::text
                    FROM (SELECT CASE WHEN length(n::text) >= 6 THEN n::text ELSE lpad(n::text, 6, '0') END AS d) AS s
                $$;

                CREATE FUNCTION patients.next_record_number() RETURNS text LANGUAGE sql VOLATILE AS $$
                    SELECT patients.format_record_number(nextval('patients.record_number_seq'))
                $$;

                WITH ordered AS (
                    SELECT id, row_number() OVER (ORDER BY created_at_utc, id) AS n FROM patients.patients)
                UPDATE patients.patients AS p
                SET record_number = patients.format_record_number(o.n), canonical_patient_id = p.id
                FROM ordered AS o WHERE o.id = p.id;

                SELECT setval('patients.record_number_seq', (SELECT count(*) FROM patients.patients), true)
                WHERE EXISTS (SELECT 1 FROM patients.patients);

                ALTER TABLE patients.patients
                    ALTER COLUMN record_number SET NOT NULL,
                    ALTER COLUMN canonical_patient_id SET NOT NULL;
                """);

            migrationBuilder.CreateTable(
                name: "channel_grants",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    phone_e164 = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    source = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    granted_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    granted_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    grant_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    revoked_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoked_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    revoke_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_channel_grants", x => x.id);
                    table.CheckConstraint("ck_channel_grants_phone_e164", "phone_e164 ~ '^\\+[1-9][0-9]{7,14}$'");
                    table.CheckConstraint("ck_channel_grants_revocation", "(revoked_at_utc IS NULL AND revoked_by_staff_id IS NULL AND revoke_reason IS NULL) OR (revoked_at_utc >= granted_at_utc AND revoked_by_staff_id IS NOT NULL AND revoke_reason IS NOT NULL)");
                    table.CheckConstraint("ck_channel_grants_source", "source IN ('legacy_backfill', 'compatibility', 'otp', 'staff')");
                    table.CheckConstraint("ck_channel_grants_staff", "(source = 'staff' AND granted_by_staff_id IS NOT NULL AND grant_reason IS NOT NULL) OR (source <> 'staff' AND granted_by_staff_id IS NULL AND grant_reason IS NULL)");
                    table.ForeignKey(
                        name: "fk_channel_grants_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "contact_points",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    value = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    belongs_to = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    is_primary = table.Column<bool>(type: "boolean", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    ended_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ended_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_contact_points", x => x.id);
                    table.CheckConstraint("ck_contact_points_belongs_to", "belongs_to IN ('self', 'guardian', 'other', 'unknown')");
                    table.CheckConstraint("ck_contact_points_ended", "ended_at_utc IS NULL OR NOT is_primary");
                    table.CheckConstraint("ck_contact_points_kind", "kind = 'phone'");
                    table.CheckConstraint("ck_contact_points_value", "value ~ '^\\+[1-9][0-9]{7,14}$'");
                    table.ForeignKey(
                        name: "fk_contact_points_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "identity_markers",
                schema: "patients",
                columns: table => new
                {
                    marker = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    recorded_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    recorded_by_staff_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_identity_markers", x => x.marker);
                    table.CheckConstraint("ck_identity_markers_marker", "marker IN ('phone_sharing_activation', 'first_name_correction', 'first_formal_verification')");
                });

            migrationBuilder.CreateTable(
                name: "patient_name_revisions",
                schema: "patients",
                columns: table => new
                {
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    old_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    new_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    corrected_by_staff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    corrected_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patient_name_revisions", x => new { x.patient_id, x.version });
                    table.CheckConstraint("ck_patient_name_revisions_values", "version >= 2 AND char_length(btrim(reason)) >= 1 AND old_name <> new_name");
                    table.ForeignKey(
                        name: "fk_patient_name_revisions_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "review_cases",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    signal = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    dedupe_key = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    phone_e164 = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    declared_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    occurrences = table.Column<int>(type: "integer", nullable: false),
                    opened_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_seen_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    resolved_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    resolved_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    resolution = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    resolution_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_review_cases", x => x.id);
                    table.CheckConstraint("ck_review_cases_counts", "occurrences >= 1 AND version >= 1");
                    table.CheckConstraint("ck_review_cases_kind", "kind IN ('provisional_booking', 'name_mismatch', 'legacy_ambiguous', 'phone_threshold', 'quarantine')");
                    table.CheckConstraint("ck_review_cases_resolution", "(status = 'open' AND resolved_at_utc IS NULL AND resolved_by_staff_id IS NULL AND resolution IS NULL) OR (status = 'resolved' AND resolved_at_utc IS NOT NULL AND resolved_by_staff_id IS NOT NULL AND resolution IS NOT NULL)");
                    table.CheckConstraint("ck_review_cases_signal", "signal ~ '^[a-z_]{2,40}$'");
                    table.CheckConstraint("ck_review_cases_status", "status IN ('open', 'resolved')");
                    table.ForeignKey(
                        name: "fk_review_cases_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "channel_changes",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    action = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    old_phone_e164 = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    new_phone_e164 = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    kept_old_grant_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    changed_by_staff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    changed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_channel_changes", x => x.id);
                    table.CheckConstraint("ck_channel_changes_action", "action IN ('phone_change', 'revoke', 'phone_reassigned')");
                    table.CheckConstraint("ck_channel_changes_reason", "char_length(btrim(reason)) >= 1");
                    table.ForeignKey(
                        name: "fk_channel_changes_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_channel_changes_patient_id",
                schema: "patients",
                table: "channel_changes",
                column: "patient_id");

            // One contact and one backdated grant per existing record. Nothing about the owner of the phone is guessed.
            migrationBuilder.Sql(
                """
                INSERT INTO patients.contact_points (id, patient_id, kind, value, belongs_to, is_primary, created_at_utc)
                SELECT gen_random_uuid(), p.id, 'phone', p.phone_e164, 'unknown', true, p.created_at_utc
                FROM patients.patients AS p;

                INSERT INTO patients.channel_grants (id, patient_id, phone_e164, source, granted_at_utc)
                SELECT gen_random_uuid(), p.id, p.phone_e164, 'legacy_backfill', p.created_at_utc
                FROM patients.patients AS p;
                """);

            migrationBuilder.CreateIndex(
                name: "ix_patients_canonical_patient_id",
                schema: "patients",
                table: "patients",
                column: "canonical_patient_id");

            migrationBuilder.CreateIndex(
                name: "ix_patients_record_number",
                schema: "patients",
                table: "patients",
                column: "record_number",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_canonical_self",
                schema: "patients",
                table: "patients",
                sql: "canonical_patient_id = id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_identity_status",
                schema: "patients",
                table: "patients",
                sql: "identity_status IN ('unverified', 'provisional', 'quarantined')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_record_number",
                schema: "patients",
                table: "patients",
                sql: "record_number ~ '^P-[0-9]{7,}$'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_version",
                schema: "patients",
                table: "patients",
                sql: "version >= 1");

            migrationBuilder.CreateIndex(
                name: "ix_channel_grants_patient_id",
                schema: "patients",
                table: "channel_grants",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ux_channel_grants_active",
                schema: "patients",
                table: "channel_grants",
                columns: new[] { "phone_e164", "patient_id" },
                unique: true,
                filter: "revoked_at_utc IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_contact_points_active_value",
                schema: "patients",
                table: "contact_points",
                column: "value",
                filter: "ended_at_utc IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_contact_points_patient_id",
                schema: "patients",
                table: "contact_points",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ux_contact_points_primary",
                schema: "patients",
                table: "contact_points",
                columns: new[] { "patient_id", "kind" },
                unique: true,
                filter: "is_primary AND ended_at_utc IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_review_cases_patient_id",
                schema: "patients",
                table: "review_cases",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ix_review_cases_status_opened_at_utc_id",
                schema: "patients",
                table: "review_cases",
                columns: new[] { "status", "opened_at_utc", "id" });

            migrationBuilder.CreateIndex(
                name: "ux_review_cases_open_dedupe",
                schema: "patients",
                table: "review_cases",
                column: "dedupe_key",
                unique: true,
                filter: "status = 'open'");

            migrationBuilder.AddForeignKey(
                name: "fk_patients_patients_canonical_patient_id",
                schema: "patients",
                table: "patients",
                column: "canonical_patient_id",
                principalSchema: "patients",
                principalTable: "patients",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql(
                """
                -- Every insert (any build) gets its number and canonical self from the database.
                CREATE FUNCTION patients.patients_assign_identity() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    NEW.record_number := patients.next_record_number();
                    NEW.canonical_patient_id := NEW.id;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_patients_assign_identity BEFORE INSERT ON patients.patients
                    FOR EACH ROW EXECUTE FUNCTION patients.patients_assign_identity();

                -- Immutable id and number, no deletion; once rollback is irreversibly closed, a name changes only
                -- together with its revision evidence (this also stops an older build from renaming).
                CREATE FUNCTION patients.patients_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'patients.patients rows are never deleted' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.id <> OLD.id OR NEW.record_number <> OLD.record_number THEN
                        RAISE EXCEPTION 'patient id and record number are immutable' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.full_name IS DISTINCT FROM OLD.full_name
                       AND EXISTS (SELECT 1 FROM patients.identity_markers WHERE marker IN ('first_name_correction', 'first_formal_verification'))
                       AND NOT EXISTS (SELECT 1 FROM patients.patient_name_revisions r
                                       WHERE r.patient_id = NEW.id AND r.version = NEW.version
                                         AND r.old_name = OLD.full_name AND r.new_name = NEW.full_name) THEN
                        RAISE EXCEPTION 'a patient name changes only through an audited correction' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_patients_guard BEFORE UPDATE OR DELETE ON patients.patients
                    FOR EACH ROW EXECUTE FUNCTION patients.patients_guard();

                -- Compatibility for an EDHR-002A rollback build: a record it inserts (anchor, no grant by commit) gets its
                -- contact and grant, dated at the record's creation. The current build inserts its grant in the same
                -- transaction, so it never gets a second one.
                CREATE FUNCTION patients.patients_legacy_channel() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.phone_e164 IS NOT NULL
                       AND NOT EXISTS (SELECT 1 FROM patients.channel_grants WHERE patient_id = NEW.id) THEN
                        INSERT INTO patients.contact_points (id, patient_id, kind, value, belongs_to, is_primary, created_at_utc)
                        SELECT gen_random_uuid(), NEW.id, 'phone', NEW.phone_e164, 'unknown', true, NEW.created_at_utc
                        WHERE NOT EXISTS (SELECT 1 FROM patients.contact_points WHERE patient_id = NEW.id);
                        INSERT INTO patients.channel_grants (id, patient_id, phone_e164, source, granted_at_utc)
                        VALUES (gen_random_uuid(), NEW.id, NEW.phone_e164, 'compatibility', NEW.created_at_utc);
                    END IF;
                    RETURN NULL;
                END;
                $$;
                CREATE CONSTRAINT TRIGGER tr_patients_legacy_channel AFTER INSERT ON patients.patients
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION patients.patients_legacy_channel();

                -- Race-safe grant rules: the per-phone lock (the same one the application takes), the record row, then
                -- "one active grant per phone" until phone sharing is activated.
                CREATE FUNCTION patients.channel_grants_insert_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                    status text;
                BEGIN
                    PERFORM pg_advisory_xact_lock(hashtextextended('patients.channel:' || NEW.phone_e164, 0));
                    IF NEW.revoked_at_utc IS NOT NULL THEN
                        RAISE EXCEPTION 'a channel grant is inserted active' USING ERRCODE = 'check_violation';
                    END IF;
                    SELECT identity_status INTO status FROM patients.patients WHERE id = NEW.patient_id FOR SHARE;
                    IF status = 'quarantined' THEN
                        RAISE EXCEPTION 'no new grant for a quarantined record'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'ck_channel_grants_not_quarantined';
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM patients.identity_markers WHERE marker = 'phone_sharing_activation')
                       AND EXISTS (SELECT 1 FROM patients.channel_grants
                                   WHERE phone_e164 = NEW.phone_e164 AND revoked_at_utc IS NULL AND patient_id <> NEW.patient_id) THEN
                        RAISE EXCEPTION 'phone sharing is not activated: one active grant per phone'
                            USING ERRCODE = 'unique_violation', CONSTRAINT = 'ux_channel_grants_single_before_activation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_channel_grants_insert_guard BEFORE INSERT ON patients.channel_grants
                    FOR EACH ROW EXECUTE FUNCTION patients.channel_grants_insert_guard();

                CREATE FUNCTION patients.channel_grants_immutable() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'UPDATE'
                       AND OLD.revoked_at_utc IS NULL AND NEW.revoked_at_utc IS NOT NULL
                       AND (NEW.id, NEW.patient_id, NEW.phone_e164, NEW.source, NEW.granted_at_utc, NEW.granted_by_staff_id, NEW.grant_reason)
                           IS NOT DISTINCT FROM
                           (OLD.id, OLD.patient_id, OLD.phone_e164, OLD.source, OLD.granted_at_utc, OLD.granted_by_staff_id, OLD.grant_reason) THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'channel grants are immutable except one revocation' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_channel_grants_immutable BEFORE UPDATE OR DELETE ON patients.channel_grants
                    FOR EACH ROW EXECUTE FUNCTION patients.channel_grants_immutable();
                CREATE TRIGGER tr_channel_grants_no_truncate BEFORE TRUNCATE ON patients.channel_grants
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.channel_grants_immutable();

                CREATE FUNCTION patients.contact_points_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'UPDATE' AND OLD.ended_at_utc IS NULL
                       AND (NEW.id, NEW.patient_id, NEW.kind, NEW.value, NEW.created_at_utc)
                           IS NOT DISTINCT FROM (OLD.id, OLD.patient_id, OLD.kind, OLD.value, OLD.created_at_utc) THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'contact points are ended, never rewritten or deleted' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_contact_points_guard BEFORE UPDATE OR DELETE ON patients.contact_points
                    FOR EACH ROW EXECUTE FUNCTION patients.contact_points_guard();

                CREATE FUNCTION patients.patient_name_revisions_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'patients.patient_name_revisions is append-only' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_patient_name_revisions_append_only BEFORE UPDATE OR DELETE ON patients.patient_name_revisions
                    FOR EACH ROW EXECUTE FUNCTION patients.patient_name_revisions_append_only();
                CREATE TRIGGER tr_patient_name_revisions_no_truncate BEFORE TRUNCATE ON patients.patient_name_revisions
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.patient_name_revisions_append_only();

                CREATE FUNCTION patients.channel_changes_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'patients.channel_changes is append-only' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER tr_channel_changes_append_only BEFORE UPDATE OR DELETE ON patients.channel_changes
                    FOR EACH ROW EXECUTE FUNCTION patients.channel_changes_append_only();
                CREATE TRIGGER tr_channel_changes_no_truncate BEFORE TRUNCATE ON patients.channel_changes
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.channel_changes_append_only();

                -- One-way markers. Phone-sharing activation is NOT AVAILABLE in this release: the database accepts it only
                -- in synthetic test databases. A later, separately approved release must replace this function.
                CREATE FUNCTION patients.identity_markers_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP <> 'INSERT' THEN
                        RAISE EXCEPTION 'identity markers are one-way' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.marker = 'phone_sharing_activation' AND current_database() !~ '^dc_(test|synthetic)_' THEN
                        RAISE EXCEPTION 'phone sharing activation is not available in this release'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_identity_markers_guard BEFORE INSERT OR UPDATE OR DELETE ON patients.identity_markers
                    FOR EACH ROW EXECUTE FUNCTION patients.identity_markers_guard();
                CREATE TRIGGER tr_identity_markers_no_truncate BEFORE TRUNCATE ON patients.identity_markers
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.identity_markers_guard();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Schema rollback only while nothing but the backfill exists: otherwise record numbers, grant history, review
            // cases, revisions or markers would be destroyed, and an older build would regain revoked access. One
            // transaction under exclusive locks; any refusal changes nothing.
            migrationBuilder.Sql(
                """
                LOCK TABLE patients.patients, patients.channel_grants, patients.contact_points, patients.review_cases,
                    patients.patient_name_revisions, patients.channel_changes, patients.identity_markers, patients.management_proofs,
                    patients.verification_proofs IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM patients.identity_markers)
                       OR EXISTS (SELECT 1 FROM patients.channel_changes)
                       OR EXISTS (SELECT 1 FROM patients.patient_name_revisions)
                       OR EXISTS (SELECT 1 FROM patients.review_cases)
                       OR EXISTS (SELECT 1 FROM patients.channel_grants WHERE source <> 'legacy_backfill' OR revoked_at_utc IS NOT NULL)
                       OR EXISTS (SELECT 1 FROM patients.contact_points WHERE ended_at_utc IS NOT NULL OR created_by_staff_id IS NOT NULL)
                       OR EXISTS (SELECT 1 FROM patients.management_proofs WHERE authority <> 'legacy')
                       OR EXISTS (SELECT 1 FROM patients.patients p
                                  WHERE p.identity_status <> 'unverified' OR p.version <> 1 OR p.phone_e164 IS NULL
                                     OR (SELECT count(*) FROM patients.channel_grants g
                                         WHERE g.patient_id = p.id AND g.phone_e164 = p.phone_e164) <> 1
                                     OR (SELECT count(*) FROM patients.channel_grants g WHERE g.patient_id = p.id) <> 1
                                     OR (SELECT count(*) FROM patients.contact_points c WHERE c.patient_id = p.id) <> 1) THEN
                        RAISE EXCEPTION 'Cannot roll back PatientIdentityFoundation: identity data newer than the backfill exists.';
                    END IF;
                END;
                $$;

                DROP TRIGGER tr_patients_assign_identity ON patients.patients;
                DROP TRIGGER tr_patients_guard ON patients.patients;
                DROP TRIGGER tr_patients_legacy_channel ON patients.patients;
                """);

            migrationBuilder.DropForeignKey(
                name: "fk_patients_patients_canonical_patient_id",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropTable(
                name: "channel_changes",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "channel_grants",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "contact_points",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "identity_markers",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "patient_name_revisions",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "review_cases",
                schema: "patients");

            migrationBuilder.DropIndex(
                name: "ix_patients_canonical_patient_id",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropIndex(
                name: "ix_patients_record_number",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_canonical_self",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_identity_status",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_record_number",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_version",
                schema: "patients",
                table: "patients");

            migrationBuilder.Sql(
                """
                ALTER TABLE patients.patients
                    DROP COLUMN canonical_patient_id,
                    DROP COLUMN identity_status,
                    DROP COLUMN record_number,
                    DROP COLUMN version;
                ALTER TABLE patients.patients ALTER COLUMN phone_e164 SET NOT NULL;
                ALTER TABLE patients.management_proofs DROP CONSTRAINT ck_management_proofs_authority;
                ALTER TABLE patients.management_proofs DROP COLUMN authority;

                DROP FUNCTION patients.patients_assign_identity();
                DROP FUNCTION patients.patients_guard();
                DROP FUNCTION patients.patients_legacy_channel();
                DROP FUNCTION patients.channel_grants_insert_guard();
                DROP FUNCTION patients.channel_grants_immutable();
                DROP FUNCTION patients.contact_points_guard();
                DROP FUNCTION patients.patient_name_revisions_append_only();
                DROP FUNCTION patients.channel_changes_append_only();
                DROP FUNCTION patients.identity_markers_guard();
                DROP FUNCTION patients.next_record_number();
                DROP FUNCTION patients.format_record_number(bigint);
                DROP FUNCTION patients.damm_check_digit(text);
                DROP SEQUENCE patients.record_number_seq;
                """);
        }
    }
}
