using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DentalClinic.Modules.Clinic.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ClinicProvisioningKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "provisioning_key",
                schema: "clinic",
                table: "services",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "provisioning_key",
                schema: "clinic",
                table: "doctors",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_services_provisioning_key",
                schema: "clinic",
                table: "services",
                column: "provisioning_key",
                unique: true,
                filter: "provisioning_key IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_services_provisioning_key_format",
                schema: "clinic",
                table: "services",
                sql: "provisioning_key IS NULL OR provisioning_key ~ '^[a-z][a-z0-9]*(\\.[a-z0-9]+(-[a-z0-9]+)*)+$'");

            migrationBuilder.CreateIndex(
                name: "ix_doctors_provisioning_key",
                schema: "clinic",
                table: "doctors",
                column: "provisioning_key",
                unique: true,
                filter: "provisioning_key IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_doctors_provisioning_key_format",
                schema: "clinic",
                table: "doctors",
                sql: "provisioning_key IS NULL OR provisioning_key ~ '^[a-z][a-z0-9]*(\\.[a-z0-9]+(-[a-z0-9]+)*)+$'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_services_provisioning_key",
                schema: "clinic",
                table: "services");

            migrationBuilder.DropCheckConstraint(
                name: "ck_services_provisioning_key_format",
                schema: "clinic",
                table: "services");

            migrationBuilder.DropIndex(
                name: "ix_doctors_provisioning_key",
                schema: "clinic",
                table: "doctors");

            migrationBuilder.DropCheckConstraint(
                name: "ck_doctors_provisioning_key_format",
                schema: "clinic",
                table: "doctors");

            migrationBuilder.DropColumn(
                name: "provisioning_key",
                schema: "clinic",
                table: "services");

            migrationBuilder.DropColumn(
                name: "provisioning_key",
                schema: "clinic",
                table: "doctors");
        }
    }
}
