using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddContactSheetDepartments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<ulong>(
                name: "department_id",
                table: "outsource_vendor_contact_rows",
                type: "bigint unsigned",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "outsource_contact_departments",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    vendor_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    name = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    sort_no = table.Column<int>(type: "int", nullable: false),
                    internal_title = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    vendor_title = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    header_note = table.Column<string>(type: "text", nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    vendor_header_note = table.Column<string>(type: "text", nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    version = table.Column<uint>(type: "int unsigned", nullable: false, defaultValue: 1u)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_departments", x => x.id);
                    table.ForeignKey(
                        name: "fk_ocd_vendor",
                        column: x => x.vendor_id,
                        principalTable: "oem_companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_contact_columns",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    department_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    side = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    name = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    kind = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    sort_no = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_columns", x => x.id);
                    table.ForeignKey(
                        name: "fk_occ_department",
                        column: x => x.department_id,
                        principalTable: "outsource_contact_departments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_contact_cells",
                columns: table => new
                {
                    row_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    column_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    merge_up = table.Column<int>(type: "int", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_cells", x => new { x.row_id, x.column_id });
                    table.ForeignKey(
                        name: "fk_ocell_column",
                        column: x => x.column_id,
                        principalTable: "outsource_contact_columns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_ocell_row",
                        column: x => x.row_id,
                        principalTable: "outsource_vendor_contact_rows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateIndex(
                name: "IX_outsource_vendor_contact_rows_department_id",
                table: "outsource_vendor_contact_rows",
                column: "department_id");

            migrationBuilder.CreateIndex(
                name: "IX_outsource_contact_cells_column_id",
                table: "outsource_contact_cells",
                column: "column_id");

            migrationBuilder.CreateIndex(
                name: "ux_occ_dept_side_name",
                table: "outsource_contact_columns",
                columns: new[] { "department_id", "side", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_ocd_vendor_name",
                table: "outsource_contact_departments",
                columns: new[] { "vendor_id", "name" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_ovcr_department",
                table: "outsource_vendor_contact_rows",
                column: "department_id",
                principalTable: "outsource_contact_departments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // No department is created here. A sheet stays empty until someone adds a department.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The fixed text columns are still on the row, so a plain drop loses nothing
            // while every department is still the migrated 电控 with the standard nine columns.
            // Anything added or renamed after that has no place to go back to.
            migrationBuilder.Sql("""
                UPDATE outsource_contact_departments d
                JOIN (
                  SELECT d2.id AS department_id
                  FROM outsource_contact_departments d2
                  LEFT JOIN (
                    SELECT department_id, COUNT(*) AS n
                    FROM outsource_contact_columns
                    WHERE (side, name, kind) IN (
                      ('INTERNAL', '项目', 'project'),
                      ('INTERNAL', '窗口', 'people'),
                      ('INTERNAL', '主管', 'people'),
                      ('INTERNAL', '群聊名', 'text'),
                      ('INTERNAL', '串接工作', 'text'),
                      ('VENDOR', '厂商项目名', 'vendorProject'),
                      ('VENDOR', '窗口', 'people'),
                      ('VENDOR', '主管', 'people'),
                      ('VENDOR', '备注', 'text')
                    )
                    GROUP BY department_id
                  ) ok ON ok.department_id = d2.id AND ok.n = 9
                  LEFT JOIN (
                    SELECT department_id, COUNT(*) AS n
                    FROM outsource_contact_columns
                    GROUP BY department_id
                  ) allc ON allc.department_id = d2.id
                  WHERE ok.department_id IS NULL OR allc.n <> 9
                  UNION
                  SELECT d3.id
                  FROM outsource_contact_departments d3
                  JOIN outsource_contact_departments sib ON sib.vendor_id = d3.vendor_id AND sib.id <> d3.id
                ) bad ON bad.department_id = d.id
                SET d.vendor_id = 0;
                """);

            migrationBuilder.DropForeignKey(
                name: "fk_ovcr_department",
                table: "outsource_vendor_contact_rows");

            migrationBuilder.DropTable(
                name: "outsource_contact_cells");

            migrationBuilder.DropTable(
                name: "outsource_contact_columns");

            migrationBuilder.DropTable(
                name: "outsource_contact_departments");

            migrationBuilder.DropIndex(
                name: "IX_outsource_vendor_contact_rows_department_id",
                table: "outsource_vendor_contact_rows");

            migrationBuilder.DropColumn(
                name: "department_id",
                table: "outsource_vendor_contact_rows");
        }
    }
}
