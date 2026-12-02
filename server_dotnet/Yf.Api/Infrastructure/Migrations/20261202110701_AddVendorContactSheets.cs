using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddVendorContactSheets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "outsource_contact_row_people");

            migrationBuilder.DropTable(
                name: "outsource_contact_row_values");

            migrationBuilder.DropTable(
                name: "outsource_contact_row_vendors");

            migrationBuilder.DropTable(
                name: "outsource_contact_columns");

            migrationBuilder.DropTable(
                name: "outsource_contact_rows");

            // The global contact sheet is replaced by per-vendor sheets: its people were only meaningful there.
            migrationBuilder.Sql("DELETE FROM outsource_contact_people;");
            migrationBuilder.Sql("""
                DELETE rp FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id
                WHERE p.code='outsource:contact_settings';
                """);
            migrationBuilder.Sql("DELETE FROM permissions WHERE code='outsource:contact_settings';");

            migrationBuilder.AddColumn<string>(
                name: "kind",
                table: "outsource_contact_people",
                type: "varchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "PERSON",
                collation: "utf8mb4_unicode_ci")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "wechat",
                table: "outsource_contact_people",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true,
                collation: "utf8mb4_unicode_ci")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "outsource_vendor_contact_rows",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    vendor_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    sort_no = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    project = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    internal_note = table.Column<string>(type: "varchar(1000)", maxLength: 1000, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    group_chat = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    remark = table.Column<string>(type: "varchar(1000)", maxLength: 1000, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    version = table.Column<uint>(type: "int unsigned", nullable: false, defaultValue: 1u),
                    updated_by = table.Column<ulong>(type: "bigint unsigned", nullable: true),
                    created_at = table.Column<DateTime>(type: "datetime(3)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP(3)"),
                    updated_at = table.Column<DateTime>(type: "datetime(3)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP(3)")
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.ComputedColumn)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_vendor_contact_rows", x => x.id);
                    table.ForeignKey(
                        name: "fk_ovcr_vendor",
                        column: x => x.vendor_id,
                        principalTable: "oem_companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_vendor_contact_sheets",
                columns: table => new
                {
                    vendor_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    handoff_text = table.Column<string>(type: "text", nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    version = table.Column<uint>(type: "int unsigned", nullable: false, defaultValue: 1u),
                    updated_by = table.Column<ulong>(type: "bigint unsigned", nullable: true),
                    updated_at = table.Column<DateTime>(type: "datetime(3)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP(3)")
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.ComputedColumn)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_vendor_contact_sheets", x => x.vendor_id);
                    table.ForeignKey(
                        name: "fk_ovcs_vendor",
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
                name: "idx_ovcrp_person",
                table: "outsource_vendor_contact_row_people",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "idx_ovcr_vendor_sort",
                table: "outsource_vendor_contact_rows",
                columns: new[] { "vendor_id", "sort_no", "id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "outsource_vendor_contact_row_people");

            migrationBuilder.DropTable(
                name: "outsource_vendor_contact_sheets");

            migrationBuilder.DropTable(
                name: "outsource_vendor_contact_rows");

            migrationBuilder.DropColumn(
                name: "kind",
                table: "outsource_contact_people");

            migrationBuilder.DropColumn(
                name: "wechat",
                table: "outsource_contact_people");

            migrationBuilder.CreateTable(
                name: "outsource_contact_columns",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    auto_merge = table.Column<bool>(type: "tinyint(1)", nullable: false, defaultValue: false),
                    col_key = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    created_at = table.Column<DateTime>(type: "datetime(3)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP(3)"),
                    data_type = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    is_group_column = table.Column<bool>(type: "tinyint(1)", nullable: false, defaultValue: false),
                    person_display = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, defaultValue: "COMBINED", collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    phone_title = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    sort_no = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    status = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, defaultValue: "ACTIVE", collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    title = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    updated_at = table.Column<DateTime>(type: "datetime(3)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP(3)")
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.ComputedColumn),
                    vendor_visible = table.Column<bool>(type: "tinyint(1)", nullable: false, defaultValue: true),
                    width_hint = table.Column<double>(type: "double", nullable: false, defaultValue: 18.0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_columns", x => x.id);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_contact_rows",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    created_at = table.Column<DateTime>(type: "datetime(3)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP(3)"),
                    created_by = table.Column<ulong>(type: "bigint unsigned", nullable: true),
                    sort_no = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    updated_at = table.Column<DateTime>(type: "datetime(3)", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP(3)")
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.ComputedColumn),
                    updated_by = table.Column<ulong>(type: "bigint unsigned", nullable: true),
                    version = table.Column<uint>(type: "int unsigned", nullable: false, defaultValue: 1u),
                    visibility = table.Column<string>(type: "varchar(24)", maxLength: 24, nullable: false, defaultValue: "INTERNAL_ONLY", collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_rows", x => x.id);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_contact_row_people",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    column_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    person_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    prefix_label = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    row_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    sort_no = table.Column<int>(type: "int", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_row_people", x => x.id);
                    table.ForeignKey(
                        name: "fk_ocrp_column",
                        column: x => x.column_id,
                        principalTable: "outsource_contact_columns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_ocrp_person",
                        column: x => x.person_id,
                        principalTable: "outsource_contact_people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_ocrp_row",
                        column: x => x.row_id,
                        principalTable: "outsource_contact_rows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_contact_row_values",
                columns: table => new
                {
                    row_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    column_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    text_value = table.Column<string>(type: "varchar(2000)", maxLength: 2000, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_row_values", x => new { x.row_id, x.column_id });
                    table.ForeignKey(
                        name: "fk_ocrval_column",
                        column: x => x.column_id,
                        principalTable: "outsource_contact_columns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_ocrval_row",
                        column: x => x.row_id,
                        principalTable: "outsource_contact_rows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_contact_row_vendors",
                columns: table => new
                {
                    row_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    vendor_id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_row_vendors", x => new { x.row_id, x.vendor_id });
                    table.ForeignKey(
                        name: "fk_ocrv_row",
                        column: x => x.row_id,
                        principalTable: "outsource_contact_rows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_ocrv_vendor",
                        column: x => x.vendor_id,
                        principalTable: "oem_companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateIndex(
                name: "idx_occ_sort",
                table: "outsource_contact_columns",
                columns: new[] { "sort_no", "id" });

            migrationBuilder.CreateIndex(
                name: "uk_occ_col_key",
                table: "outsource_contact_columns",
                column: "col_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "idx_ocrp_column",
                table: "outsource_contact_row_people",
                column: "column_id");

            migrationBuilder.CreateIndex(
                name: "idx_ocrp_person",
                table: "outsource_contact_row_people",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "uk_ocrp_row_col_person",
                table: "outsource_contact_row_people",
                columns: new[] { "row_id", "column_id", "person_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "idx_ocrval_column",
                table: "outsource_contact_row_values",
                column: "column_id");

            migrationBuilder.CreateIndex(
                name: "idx_ocrv_vendor",
                table: "outsource_contact_row_vendors",
                column: "vendor_id");

            migrationBuilder.CreateIndex(
                name: "idx_ocr_sort",
                table: "outsource_contact_rows",
                columns: new[] { "sort_no", "id" });

            migrationBuilder.CreateIndex(
                name: "idx_ocr_visibility",
                table: "outsource_contact_rows",
                column: "visibility");

            migrationBuilder.Sql("""
                INSERT INTO permissions(code,name,type,parent_id,sort_no)
                SELECT 'outsource:contact_settings','管理联络表列布局','ACTION',parent.id,87 FROM permissions parent
                WHERE parent.code='outsource'
                  AND NOT EXISTS (SELECT 1 FROM permissions existing WHERE existing.code='outsource:contact_settings');
                """);
            migrationBuilder.Sql("""
                INSERT IGNORE INTO role_permissions(role_id,permission_id)
                SELECT r.id,p.id FROM roles r CROSS JOIN permissions p
                WHERE r.is_built_in=1 AND r.name='系统管理员' AND p.code='outsource:contact_settings';
                """);
        }
    }
}
