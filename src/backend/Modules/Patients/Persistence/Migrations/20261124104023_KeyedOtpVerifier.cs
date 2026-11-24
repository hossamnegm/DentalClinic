using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Patients.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KeyedOtpVerifier : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_otp_challenges_hash_lengths",
                schema: "patients",
                table: "otp_challenges");

            migrationBuilder.RenameColumn(
                name: "code_hash",
                schema: "patients",
                table: "otp_challenges",
                newName: "code_mac");

            migrationBuilder.AddColumn<string>(
                name: "key_id",
                schema: "patients",
                table: "otp_challenges",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "legacy-sha256");

            // Challenges created before this migration hold an UNKEYED salted SHA-256 (brute-forceable offline).
            // They are tagged with a key id that is never configured and any still-pending one expires immediately,
            // so no legacy code can ever be verified. Challenges are short-lived; patients simply request a new code.
            migrationBuilder.Sql(
                "UPDATE patients.otp_challenges SET expires_at_utc = created_at_utc + interval '1 microsecond' " +
                "WHERE key_id = 'legacy-sha256' AND consumed_at_utc IS NULL;");

            migrationBuilder.AddCheckConstraint(
                name: "ck_otp_challenges_key_id",
                schema: "patients",
                table: "otp_challenges",
                sql: "key_id ~ '^[A-Za-z0-9_-]{1,32}$'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_otp_challenges_mac_lengths",
                schema: "patients",
                table: "otp_challenges",
                sql: "octet_length(code_mac) = 32 AND octet_length(code_salt) = 16");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_otp_challenges_key_id",
                schema: "patients",
                table: "otp_challenges");

            migrationBuilder.DropCheckConstraint(
                name: "ck_otp_challenges_mac_lengths",
                schema: "patients",
                table: "otp_challenges");

            migrationBuilder.DropColumn(
                name: "key_id",
                schema: "patients",
                table: "otp_challenges");

            migrationBuilder.RenameColumn(
                name: "code_mac",
                schema: "patients",
                table: "otp_challenges",
                newName: "code_hash");

            migrationBuilder.AddCheckConstraint(
                name: "ck_otp_challenges_hash_lengths",
                schema: "patients",
                table: "otp_challenges",
                sql: "octet_length(code_hash) = 32 AND octet_length(code_salt) = 16");
        }
    }
}
