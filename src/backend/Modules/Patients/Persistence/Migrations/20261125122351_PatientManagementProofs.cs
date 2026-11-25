using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Patients.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PatientManagementProofs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "management_proofs",
                schema: "patients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: true),
                    challenge_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reference_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_management_proofs", x => x.id);
                    table.CheckConstraint("ck_management_proofs_expiry", "expires_at_utc > created_at_utc");
                    table.CheckConstraint("ck_management_proofs_hash_lengths", "octet_length(token_hash) = 32 AND octet_length(reference_hash) = 32");
                    table.ForeignKey(
                        name: "fk_management_proofs_otp_challenges_challenge_id",
                        column: x => x.challenge_id,
                        principalSchema: "patients",
                        principalTable: "otp_challenges",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_management_proofs_patients_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "patients",
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_management_proofs_challenge_id",
                schema: "patients",
                table: "management_proofs",
                column: "challenge_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_management_proofs_patient_id",
                schema: "patients",
                table: "management_proofs",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ix_management_proofs_token_hash",
                schema: "patients",
                table: "management_proofs",
                column: "token_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "management_proofs",
                schema: "patients");
        }
    }
}
