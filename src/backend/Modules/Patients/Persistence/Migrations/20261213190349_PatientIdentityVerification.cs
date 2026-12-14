using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Patients.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PatientIdentityVerification : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_review_cases_kind",
                schema: "patients",
                table: "review_cases");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_identity_status",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patient_revisions_action",
                schema: "patients",
                table: "patient_revisions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_identity_markers_marker",
                schema: "patients",
                table: "identity_markers");

            migrationBuilder.AddColumn<Guid>(
                name: "current_verification_id",
                schema: "patients",
                table: "patients",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "sex",
                schema: "patients",
                table: "patients",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "patient_identity_verifications",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_version = table.Column<int>(type: "integer", nullable: false),
                    action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    method = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    in_person_confirmed = table.Column<bool>(type: "boolean", nullable: true),
                    note = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    full_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    date_of_birth = table.Column<DateOnly>(type: "date", nullable: true),
                    dob_precision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    sex = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    reason_code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    review_case_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_staff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    request_fingerprint = table.Column<byte[]>(type: "bytea", nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patient_identity_verifications", x => x.id);
                    table.UniqueConstraint("ak_patient_identity_verifications_id_patient_id", x => new { x.id, x.patient_id });
                    table.CheckConstraint("ck_identity_verifications_action", "action IN ('verified', 'corrected', 'revoked', 'rejected')");
                    table.CheckConstraint("ck_identity_verifications_idempotency", "(idempotency_key IS NULL AND request_fingerprint IS NULL) OR (char_length(idempotency_key) BETWEEN 8 AND 128 AND octet_length(request_fingerprint) = 32)");
                    table.CheckConstraint("ck_identity_verifications_note", "note IS NULL OR char_length(btrim(note)) BETWEEN 1 AND 300");
                    table.CheckConstraint("ck_identity_verifications_reason", "(action = 'verified' AND reason_code IS NULL AND reason IS NULL) OR (action = 'corrected' AND reason_code IS NULL AND char_length(btrim(reason)) >= 1) OR (action = 'revoked' AND (reason_code IS NULL OR reason_code = 'quarantined') AND char_length(btrim(reason)) >= 1) OR (action = 'rejected' AND reason_code IN ('details_mismatch', 'different_person', 'other') AND reason IS NULL AND (reason_code <> 'other' OR char_length(btrim(note)) >= 1))");
                    table.CheckConstraint("ck_identity_verifications_review_case", "(action = 'rejected') = (review_case_id IS NOT NULL)");
                    table.CheckConstraint("ck_identity_verifications_values", "(action IN ('verified', 'corrected') AND method = 'in_person_patient_confirmation' AND in_person_confirmed AND char_length(btrim(full_name)) BETWEEN 2 AND 100 AND date_of_birth >= DATE '1900-01-01' AND dob_precision = 'exact' AND sex IN ('male', 'female')) OR (action IN ('revoked', 'rejected') AND method IS NULL AND in_person_confirmed IS NULL AND full_name IS NULL AND date_of_birth IS NULL AND dob_precision IS NULL AND sex IS NULL)");
                    table.CheckConstraint("ck_identity_verifications_version", "patient_version >= 2");
                    table.ForeignKey(
                        name: "fk_patient_identity_verifications_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_patient_identity_verifications_review_cases_review_case_id",
                        column: x => x.review_case_id,
                        principalSchema: "patients",
                        principalTable: "review_cases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_review_cases_kind",
                schema: "patients",
                table: "review_cases",
                sql: "kind IN ('provisional_booking', 'name_mismatch', 'legacy_ambiguous', 'phone_threshold', 'quarantine', 'verification_mismatch')");

            migrationBuilder.CreateIndex(
                name: "ix_patients_current_verification_id_id",
                schema: "patients",
                table: "patients",
                columns: new[] { "current_verification_id", "id" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_identity_status",
                schema: "patients",
                table: "patients",
                sql: "identity_status IN ('unverified', 'provisional', 'quarantined', 'verified')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_sex",
                schema: "patients",
                table: "patients",
                sql: "sex IS NULL OR sex IN ('male', 'female')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_verification",
                schema: "patients",
                table: "patients",
                sql: "(identity_status = 'verified') = (current_verification_id IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_verified_fields",
                schema: "patients",
                table: "patients",
                sql: "identity_status <> 'verified' OR (date_of_birth IS NOT NULL AND dob_precision = 'exact' AND sex IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patient_revisions_action",
                schema: "patients",
                table: "patient_revisions",
                sql: "action IN ('registered', 'demographics', 'archived', 'reactivated', 'merged_away', 'merge_target', 'merge_reversed', 'merge_target_reversed', 'contact_added', 'contact_ended', 'relationship_added', 'relationship_ended', 'identity_verified', 'identity_corrected', 'identity_revoked', 'identity_rejected')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_identity_markers_marker",
                schema: "patients",
                table: "identity_markers",
                sql: "marker IN ('phone_sharing_activation', 'first_name_correction', 'first_formal_verification', 'patient_confirmation_enabled')");

            migrationBuilder.CreateIndex(
                name: "ix_identity_verifications_history",
                schema: "patients",
                table: "patient_identity_verifications",
                columns: new[] { "patient_id", "created_at_utc", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_patient_identity_verifications_review_case_id",
                schema: "patients",
                table: "patient_identity_verifications",
                column: "review_case_id");

            migrationBuilder.CreateIndex(
                name: "ux_identity_verifications_actor_key",
                schema: "patients",
                table: "patient_identity_verifications",
                columns: new[] { "actor_staff_id", "idempotency_key" },
                unique: true,
                filter: "idempotency_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_identity_verifications_patient_version",
                schema: "patients",
                table: "patient_identity_verifications",
                columns: new[] { "patient_id", "patient_version" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_patients_current_verification",
                schema: "patients",
                table: "patients",
                columns: new[] { "current_verification_id", "id" },
                principalSchema: "patients",
                principalTable: "patient_identity_verifications",
                principalColumns: new[] { "id", "patient_id" },
                onDelete: ReferentialAction.Restrict);

            // EDHR-002C-V database guards (OD-VER-T2/T3/T5/T6, DEC-034). No backfill and no status change: every existing
            // record keeps its status, version, record number and date of birth; sex starts NULL (never inferred).
            migrationBuilder.Sql(
                """
                -- Directory guard (M4) extended: sex is frozen on a merged record and changes only with its revision.
                CREATE OR REPLACE FUNCTION patients.patients_directory_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF OLD.record_status = 'merged' AND NEW.record_status = 'merged'
                       AND (NEW.full_name, NEW.date_of_birth, NEW.dob_precision, NEW.email, NEW.address, NEW.sex)
                           IS DISTINCT FROM (OLD.full_name, OLD.date_of_birth, OLD.dob_precision, OLD.email, OLD.address, OLD.sex) THEN
                        RAISE EXCEPTION 'a merged record is not edited' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF (NEW.date_of_birth, NEW.dob_precision, NEW.email, NEW.address, NEW.record_status, NEW.sex)
                           IS DISTINCT FROM (OLD.date_of_birth, OLD.dob_precision, OLD.email, OLD.address, OLD.record_status, OLD.sex)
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

                -- One-way markers: the confirmation gate, like phone sharing, is accepted only in synthetic test databases in
                -- this release (OD-VER-02: any other activation needs its own authorization and a later release).
                CREATE OR REPLACE FUNCTION patients.identity_markers_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP <> 'INSERT' THEN
                        RAISE EXCEPTION 'identity markers are one-way' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.marker = 'phone_sharing_activation' AND current_database() !~ '^dc_(test|synthetic)_' THEN
                        RAISE EXCEPTION 'phone sharing activation is not available in this release'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.marker = 'patient_confirmation_enabled' AND current_database() !~ '^dc_(test|synthetic)_' THEN
                        RAISE EXCEPTION 'patient confirmation activation is not available in this release'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;

                -- Evidence: append-only; only with the gate on; always for the NEXT version of its record.
                CREATE FUNCTION patients.identity_verifications_insert_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                    record_version integer;
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM patients.identity_markers WHERE marker = 'patient_confirmation_enabled') THEN
                        RAISE EXCEPTION 'in-person patient confirmation is not enabled'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'ck_patient_confirmation_enabled';
                    END IF;
                    SELECT version INTO record_version FROM patients.patients WHERE id = NEW.patient_id FOR SHARE;
                    IF record_version IS NULL OR NEW.patient_version <> record_version + 1 THEN
                        RAISE EXCEPTION 'confirmation evidence is written for the next version of its record'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_identity_verifications_insert_guard BEFORE INSERT ON patients.patient_identity_verifications
                    FOR EACH ROW EXECUTE FUNCTION patients.identity_verifications_insert_guard();
                CREATE TRIGGER tr_identity_verifications_append_only BEFORE UPDATE OR DELETE ON patients.patient_identity_verifications
                    FOR EACH ROW EXECUTE FUNCTION patients.directory_append_only();
                CREATE TRIGGER tr_identity_verifications_no_truncate BEFORE TRUNCATE ON patients.patient_identity_verifications
                    FOR EACH STATEMENT EXECUTE FUNCTION patients.directory_append_only();

                -- A rejection names its review case before that case is written (step 7 of the same transaction).
                ALTER TABLE patients.patient_identity_verifications
                    ALTER CONSTRAINT fk_patient_identity_verifications_review_cases_review_case_id DEFERRABLE INITIALLY DEFERRED;

                -- At commit: the event's record really reached that version, with the revision of the same action. Evidence
                -- therefore never exists without the change (and revision) it records; a rejection names the mismatch case
                -- of its own record, so its idempotent replay returns exactly that case.
                CREATE FUNCTION patients.identity_verifications_settled() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (
                           SELECT 1 FROM patients.patients p
                            WHERE p.id = NEW.patient_id AND p.version >= NEW.patient_version)
                       OR NOT EXISTS (
                           SELECT 1 FROM patients.patient_revisions r
                            WHERE r.patient_id = NEW.patient_id AND r.version = NEW.patient_version
                              AND r.action = 'identity_' || NEW.action) THEN
                        RAISE EXCEPTION 'confirmation evidence needs its record version and revision in the same transaction'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.action = 'rejected' AND NOT EXISTS (
                           SELECT 1 FROM patients.review_cases c
                            WHERE c.id = NEW.review_case_id AND c.patient_id = NEW.patient_id AND c.kind = 'verification_mismatch') THEN
                        RAISE EXCEPTION 'a rejection names the mismatch case of its record'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NULL;
                END;
                $$;
                CREATE CONSTRAINT TRIGGER tr_identity_verifications_settled AFTER INSERT ON patients.patient_identity_verifications
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION patients.identity_verifications_settled();

                -- Status projection (OD-VER-T6): verified only through current evidence of the same record and version;
                -- confirmed fields always equal that evidence; leaving verified needs a revocation of the new version;
                -- quarantine is not lifted (OD-VER-07); archived, merged and quarantined records are not confirmed (OD-VER-T5).
                CREATE FUNCTION patients.patients_identity_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                    evidence patients.patient_identity_verifications%ROWTYPE;
                BEGIN
                    IF OLD.identity_status = 'quarantined' AND NEW.identity_status <> 'quarantined' THEN
                        RAISE EXCEPTION 'a quarantined record stays quarantined' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.current_verification_id IS NOT NULL
                       AND NEW.current_verification_id IS DISTINCT FROM OLD.current_verification_id THEN
                        IF NOT EXISTS (SELECT 1 FROM patients.identity_markers WHERE marker = 'patient_confirmation_enabled') THEN
                            RAISE EXCEPTION 'in-person patient confirmation is not enabled'
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'ck_patient_confirmation_enabled';
                        END IF;
                        SELECT * INTO evidence FROM patients.patient_identity_verifications
                         WHERE id = NEW.current_verification_id AND patient_id = NEW.id;
                        IF NOT FOUND OR evidence.patient_version <> NEW.version OR NEW.version <= OLD.version
                           OR NOT ((evidence.action = 'verified' AND OLD.identity_status IN ('unverified', 'provisional'))
                                OR (evidence.action = 'corrected' AND OLD.identity_status = 'verified'))
                           OR NEW.record_status <> 'active' OR OLD.record_status <> 'active' THEN
                            RAISE EXCEPTION 'the current confirmation must be new evidence of this record version'
                                USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF OLD.identity_status <> 'verified' THEN
                            INSERT INTO patients.identity_markers (marker, recorded_at_utc, recorded_by_staff_id)
                            VALUES ('first_formal_verification', now(), evidence.actor_staff_id)
                            ON CONFLICT (marker) DO NOTHING;
                        END IF;
                    END IF;
                    -- A verified status without any current evidence is refused by ck_patients_verification.
                    IF NEW.identity_status = 'verified' AND NEW.current_verification_id IS NOT NULL THEN
                        SELECT * INTO evidence FROM patients.patient_identity_verifications
                         WHERE id = NEW.current_verification_id AND patient_id = NEW.id;
                        IF NOT FOUND OR (NEW.full_name, NEW.date_of_birth, NEW.dob_precision, NEW.sex)
                               IS DISTINCT FROM (evidence.full_name, evidence.date_of_birth, evidence.dob_precision, evidence.sex) THEN
                            RAISE EXCEPTION 'confirmed details change only with a new confirmation' USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;
                    IF OLD.identity_status = 'verified' AND NEW.identity_status <> 'verified'
                       AND NOT (NEW.identity_status IN ('unverified', 'quarantined') AND NEW.version > OLD.version AND EXISTS (
                           SELECT 1 FROM patients.patient_identity_verifications v
                            WHERE v.patient_id = NEW.id AND v.patient_version = NEW.version AND v.action = 'revoked')) THEN
                        RAISE EXCEPTION 'confirmation is removed only by a revocation of this record version'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tr_patients_identity_guard BEFORE UPDATE ON patients.patients
                    FOR EACH ROW EXECUTE FUNCTION patients.patients_identity_guard();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Schema rollback only while no in-person confirmation data exists (no event, marker, recorded sex, mismatch
            // case or identity revision): otherwise evidence would be destroyed. One transaction under exclusive locks.
            migrationBuilder.Sql(
                """
                LOCK TABLE patients.patients, patients.patient_identity_verifications, patients.identity_markers,
                    patients.review_cases, patients.patient_revisions IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM patients.patient_identity_verifications)
                       OR EXISTS (SELECT 1 FROM patients.identity_markers
                                  WHERE marker IN ('patient_confirmation_enabled', 'first_formal_verification'))
                       OR EXISTS (SELECT 1 FROM patients.patients WHERE sex IS NOT NULL OR identity_status = 'verified')
                       OR EXISTS (SELECT 1 FROM patients.review_cases WHERE kind = 'verification_mismatch')
                       OR EXISTS (SELECT 1 FROM patients.patient_revisions WHERE action LIKE 'identity\_%') THEN
                        RAISE EXCEPTION 'Cannot roll back PatientIdentityVerification: in-person confirmation data exists.';
                    END IF;
                END;
                $$;

                DROP TRIGGER tr_patients_identity_guard ON patients.patients;
                DROP FUNCTION patients.patients_identity_guard();

                CREATE OR REPLACE FUNCTION patients.patients_directory_guard() RETURNS trigger LANGUAGE plpgsql AS $$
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

                CREATE OR REPLACE FUNCTION patients.identity_markers_guard() RETURNS trigger LANGUAGE plpgsql AS $$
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
                """);

            migrationBuilder.DropForeignKey(
                name: "fk_patients_current_verification",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropTable(
                name: "patient_identity_verifications",
                schema: "patients");

            migrationBuilder.Sql(
                """
                DROP FUNCTION patients.identity_verifications_insert_guard();
                DROP FUNCTION patients.identity_verifications_settled();
                """);

            migrationBuilder.DropCheckConstraint(
                name: "ck_review_cases_kind",
                schema: "patients",
                table: "review_cases");

            migrationBuilder.DropIndex(
                name: "ix_patients_current_verification_id_id",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_identity_status",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_sex",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_verification",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_verified_fields",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patient_revisions_action",
                schema: "patients",
                table: "patient_revisions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_identity_markers_marker",
                schema: "patients",
                table: "identity_markers");

            migrationBuilder.DropColumn(
                name: "current_verification_id",
                schema: "patients",
                table: "patients");

            migrationBuilder.DropColumn(
                name: "sex",
                schema: "patients",
                table: "patients");

            migrationBuilder.AddCheckConstraint(
                name: "ck_review_cases_kind",
                schema: "patients",
                table: "review_cases",
                sql: "kind IN ('provisional_booking', 'name_mismatch', 'legacy_ambiguous', 'phone_threshold', 'quarantine')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_identity_status",
                schema: "patients",
                table: "patients",
                sql: "identity_status IN ('unverified', 'provisional', 'quarantined')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patient_revisions_action",
                schema: "patients",
                table: "patient_revisions",
                sql: "action IN ('registered', 'demographics', 'archived', 'reactivated', 'merged_away', 'merge_target', 'merge_reversed', 'merge_target_reversed', 'contact_added', 'contact_ended', 'relationship_added', 'relationship_ended')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_identity_markers_marker",
                schema: "patients",
                table: "identity_markers",
                sql: "marker IN ('phone_sharing_activation', 'first_name_correction', 'first_formal_verification')");
        }
    }
}
