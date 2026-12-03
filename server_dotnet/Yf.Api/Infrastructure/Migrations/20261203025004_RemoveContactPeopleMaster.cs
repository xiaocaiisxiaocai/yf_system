using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RemoveContactPeopleMaster : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "internal_manager",
                table: "outsource_vendor_contact_rows",
                type: "text",
                nullable: false,
                collation: "utf8mb4_unicode_ci")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "internal_window",
                table: "outsource_vendor_contact_rows",
                type: "text",
                nullable: false,
                collation: "utf8mb4_unicode_ci")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "vendor_manager",
                table: "outsource_vendor_contact_rows",
                type: "text",
                nullable: false,
                collation: "utf8mb4_unicode_ci")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "vendor_window",
                table: "outsource_vendor_contact_rows",
                type: "text",
                nullable: false,
                collation: "utf8mb4_unicode_ci")
                .Annotation("MySql:CharSet", "utf8mb4");

            // The people master is gone: each people cell keeps its people as text (name, then 电话：/邮箱：/微信：, people separated by a blank line).
            migrationBuilder.Sql("SET SESSION group_concat_max_len = 65535;");
            foreach (var (column, slot) in new[]
            {
                ("internal_window", "INTERNAL_WINDOW"), ("internal_manager", "INTERNAL_MANAGER"),
                ("vendor_window", "VENDOR_WINDOW"), ("vendor_manager", "VENDOR_MANAGER"),
            })
            {
                migrationBuilder.Sql($@"UPDATE outsource_vendor_contact_rows r SET r.{column} = COALESCE((
    SELECT GROUP_CONCAT(CONCAT_WS(CHAR(10), p.name,
            IF(p.phone <> '', CONCAT('电话：', p.phone), NULL),
            IF(IFNULL(p.email, '') <> '', CONCAT('邮箱：', p.email), NULL),
            IF(IFNULL(p.wechat, '') <> '', CONCAT('微信：', p.wechat), NULL))
        ORDER BY rp.sort_no, p.id SEPARATOR '\n\n')
    FROM outsource_vendor_contact_row_people rp
    JOIN outsource_contact_people p ON p.id = rp.person_id
    WHERE rp.row_id = r.id AND rp.slot = '{slot}'), '');");
            }

            // Cells pasted from Excel kept the quotes Excel wraps around multi-line text: drop them from the cells that are entirely one quoted block.
            foreach (var (table, column) in new[]
            {
                ("outsource_vendor_contact_rows", "group_chat"), ("outsource_vendor_contact_rows", "remark"),
                ("outsource_vendor_contact_rows", "internal_note"), ("outsource_vendor_contact_rows", "internal_window"),
                ("outsource_vendor_contact_rows", "internal_manager"), ("outsource_vendor_contact_rows", "vendor_window"),
                ("outsource_vendor_contact_rows", "vendor_manager"),
                ("outsource_vendor_contact_sheets", "handoff_text"), ("outsource_vendor_contact_sheets", "header_note"),
            })
            {
                migrationBuilder.Sql($@"UPDATE {table} SET {column} = SUBSTRING({column}, 2, CHAR_LENGTH({column}) - 2)
WHERE CHAR_LENGTH({column}) >= 2 AND LEFT({column}, 1) = CHAR(34) AND RIGHT({column}, 1) = CHAR(34)
  AND LOCATE(CHAR(10), {column}) > 0 AND LOCATE(CHAR(34), SUBSTRING({column}, 2, CHAR_LENGTH({column}) - 2)) = 0;");
            }

            migrationBuilder.DropTable(
                name: "outsource_vendor_contact_row_people");

            migrationBuilder.DropTable(
                name: "outsource_contact_people");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "internal_manager",
                table: "outsource_vendor_contact_rows");

            migrationBuilder.DropColumn(
                name: "internal_window",
                table: "outsource_vendor_contact_rows");

            migrationBuilder.DropColumn(
                name: "vendor_manager",
                table: "outsource_vendor_contact_rows");

            migrationBuilder.DropColumn(
                name: "vendor_window",
                table: "outsource_vendor_contact_rows");

            migrationBuilder.CreateTable(
                name: "outsource_contact_people",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    created_at = table.Column<DateTime>(type: "datetime(3)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP(3)"),
                    email = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    kind = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, defaultValue: "PERSON", collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    name = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    phone = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    scope_type = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    status = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, defaultValue: "ACTIVE", collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    title_hint = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    updated_at = table.Column<DateTime>(type: "datetime(3)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP(3)")
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.ComputedColumn),
                    updated_by = table.Column<ulong>(type: "bigint unsigned", nullable: true),
                    user_id = table.Column<ulong>(type: "bigint unsigned", nullable: true),
                    vendor_id = table.Column<ulong>(type: "bigint unsigned", nullable: true),
                    wechat = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_people", x => x.id);
                    table.ForeignKey(
                        name: "fk_ocp_user",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_ocp_vendor",
                        column: x => x.vendor_id,
                        principalTable: "oem_companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_vendor_contact_row_people",
                columns: table => new
                {
                    row_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    slot = table.Column<string>(type: "varchar(24)", maxLength: 24, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    person_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    sort_no = table.Column<int>(type: "int", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_vendor_contact_row_people", x => new { x.row_id, x.slot, x.person_id });
                    table.ForeignKey(
                        name: "fk_ovcrp_person",
                        column: x => x.person_id,
                        principalTable: "outsource_contact_people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_ovcrp_row",
                        column: x => x.row_id,
                        principalTable: "outsource_vendor_contact_rows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateIndex(
                name: "idx_ocp_phone",
                table: "outsource_contact_people",
                column: "phone");

            migrationBuilder.CreateIndex(
                name: "idx_ocp_scope_vendor_status",
                table: "outsource_contact_people",
                columns: new[] { "scope_type", "vendor_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_outsource_contact_people_vendor_id",
                table: "outsource_contact_people",
                column: "vendor_id");

            migrationBuilder.CreateIndex(
                name: "uk_ocp_user_id",
                table: "outsource_contact_people",
                column: "user_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "idx_ovcrp_person",
                table: "outsource_vendor_contact_row_people",
                column: "person_id");
        }
    }
}
