using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Patients.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialPatientsSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "patients");

            migrationBuilder.CreateTable(
                name: "otp_challenges",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    phone_e164 = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    code_salt = table.Column<byte[]>(type: "bytea", nullable: false),
                    code_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    attempt_count = table.Column<int>(type: "integer", nullable: false),
                    max_attempts = table.Column<int>(type: "integer", nullable: false),
                    consumed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_otp_challenges", x => x.id);
                    table.CheckConstraint("ck_otp_challenges_attempts", "attempt_count >= 0 AND attempt_count <= max_attempts AND max_attempts > 0");
                    table.CheckConstraint("ck_otp_challenges_expiry", "expires_at_utc > created_at_utc");
                    table.CheckConstraint("ck_otp_challenges_hash_lengths", "octet_length(code_hash) = 32 AND octet_length(code_salt) = 16");
                    table.CheckConstraint("ck_otp_challenges_phone_e164", "phone_e164 ~ '^\\+[1-9][0-9]{7,14}$'");
                });

            migrationBuilder.CreateTable(
                name: "patients",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    full_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    phone_e164 = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patients", x => x.id);
                    table.CheckConstraint("ck_patients_full_name_length", "char_length(btrim(full_name)) BETWEEN 2 AND 100");
                    table.CheckConstraint("ck_patients_phone_e164", "phone_e164 ~ '^\\+[1-9][0-9]{7,14}$'");
                });

            migrationBuilder.CreateTable(
                name: "verification_proofs",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    challenge_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_verification_proofs", x => x.id);
                    table.CheckConstraint("ck_verification_proofs_expiry", "expires_at_utc > created_at_utc");
                    table.CheckConstraint("ck_verification_proofs_token_hash_length", "octet_length(token_hash) = 32");
                    table.ForeignKey(
                        name: "fk_verification_proofs_otp_challenges_challenge_id",
                        column: x => x.challenge_id,
                        principalSchema: "patients",
                        principalTable: "otp_challenges",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_verification_proofs_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_otp_challenges_phone_e164_created_at_utc",
                schema: "patients",
                table: "otp_challenges",
                columns: new[] { "phone_e164", "created_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_patients_phone_e164",
                schema: "patients",
                table: "patients",
                column: "phone_e164",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_verification_proofs_challenge_id",
                schema: "patients",
                table: "verification_proofs",
                column: "challenge_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_verification_proofs_patient_id",
                schema: "patients",
                table: "verification_proofs",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ix_verification_proofs_token_hash",
                schema: "patients",
                table: "verification_proofs",
                column: "token_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "verification_proofs",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "otp_challenges",
                schema: "patients");

            migrationBuilder.DropTable(
                name: "patients",
                schema: "patients");
        }
    }
}
