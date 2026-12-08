using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class LinkContactDepartmentsToOrganizations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "name",
                table: "outsource_contact_departments",
                type: "varchar(64)",
                maxLength: 64,
                nullable: false,
                collation: "utf8mb4_unicode_ci",
                oldClrType: typeof(string),
                oldType: "varchar(32)",
                oldMaxLength: 32)
                .Annotation("MySql:CharSet", "utf8mb4")
                .OldAnnotation("MySql:CharSet", "utf8mb4")
                .OldAnnotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.AddColumn<ulong>(
                name: "org_id",
                table: "outsource_contact_departments",
                type: "bigint unsigned",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_outsource_contact_departments_org_id",
                table: "outsource_contact_departments",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ux_ocd_vendor_org",
                table: "outsource_contact_departments",
                columns: new[] { "vendor_id", "org_id" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_ocd_org",
                table: "outsource_contact_departments",
                column: "org_id",
                principalTable: "departments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_ocd_org",
                table: "outsource_contact_departments");

            migrationBuilder.DropIndex(
                name: "IX_outsource_contact_departments_org_id",
                table: "outsource_contact_departments");

            migrationBuilder.DropIndex(
                name: "ux_ocd_vendor_org",
                table: "outsource_contact_departments");

            migrationBuilder.DropColumn(
                name: "org_id",
                table: "outsource_contact_departments");

            migrationBuilder.AlterColumn<string>(
                name: "name",
                table: "outsource_contact_departments",
                type: "varchar(32)",
                maxLength: 32,
                nullable: false,
                collation: "utf8mb4_unicode_ci",
                oldClrType: typeof(string),
                oldType: "varchar(64)",
                oldMaxLength: 64)
                .Annotation("MySql:CharSet", "utf8mb4")
                .OldAnnotation("MySql:CharSet", "utf8mb4")
                .OldAnnotation("Relational:Collation", "utf8mb4_unicode_ci");
        }
    }
}
