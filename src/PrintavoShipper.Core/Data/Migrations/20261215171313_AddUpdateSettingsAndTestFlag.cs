using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrintavoShipper.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddUpdateSettingsAndTestFlag : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsTestShipment",
                table: "ShipmentRecords",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "CheckForUpdates",
                table: "AppSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: true); // On for existing installs too — EF generates false here.

            migrationBuilder.AddColumn<string>(
                name: "SkippedUpdateVersion",
                table: "AppSettings",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsTestShipment",
                table: "ShipmentRecords");

            migrationBuilder.DropColumn(
                name: "CheckForUpdates",
                table: "AppSettings");

            migrationBuilder.DropColumn(
                name: "SkippedUpdateVersion",
                table: "AppSettings");
        }
    }
}
