using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOutsourceProductionTasksAndFunctionSpecs : Migration
    {
        /// <summary>
        /// 机构课别 changes source (directory supervisor → IPMS 研发-机构 任务负责人) and starts empty. Mark what sent items were
        /// told as a legacy baseline, so the first sync adopts the IPMS value without queueing or highlighting every sent item.
        /// </summary>
        internal const string MarkLegacySupervisorSql = """
                UPDATE outsource_items
                SET last_sent_snapshot = JSON_SET(last_sent_snapshot, '$.supervisor', '~legacy-section~')
                WHERE last_sent_snapshot IS NOT NULL AND JSON_VALID(last_sent_snapshot)
                  AND JSON_CONTAINS_PATH(last_sent_snapshot, 'one', '$.supervisor');
                """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "supervisor",
                table: "outsource_items",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true,
                collation: "utf8mb4_unicode_ci")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "mes_function_spec_files",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    work_order_no = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    sort = table.Column<int>(type: "int", nullable: false),
                    file_name = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    url = table.Column<string>(type: "varchar(1024)", maxLength: 1024, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    cache_path = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    cache_size = table.Column<long>(type: "bigint", nullable: true),
                    cached_at = table.Column<DateTime>(type: "datetime(3)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mes_function_spec_files", x => x.id);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "mes_function_specs",
                columns: table => new
                {
                    work_order_no = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    specification_id = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    specification_name = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    work_id = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    label_json = table.Column<string>(type: "text", nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    approved = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    fingerprint = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    fetched_at = table.Column<DateTime>(type: "datetime(3)", nullable: false),
                    export_path = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    export_file_name = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    export_size = table.Column<long>(type: "bigint", nullable: true),
                    export_cached_at = table.Column<DateTime>(type: "datetime(3)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mes_function_specs", x => x.work_order_no);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "mes_production_tasks",
                columns: table => new
                {
                    task_id = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    work_order_no = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    process_node = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    charge_user = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    detail_person = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    specification_id = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    specification_name = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    work_id = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: true, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    fetched_at = table.Column<DateTime>(type: "datetime(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mes_production_tasks", x => x.task_id);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateIndex(
                name: "idx_mes_function_spec_files_work_order",
                table: "mes_function_spec_files",
                columns: new[] { "work_order_no", "sort" });

            migrationBuilder.CreateIndex(
                name: "idx_mes_production_tasks_work_order",
                table: "mes_production_tasks",
                column: "work_order_no");

            migrationBuilder.Sql(MarkLegacySupervisorSql);

            // The 功能规范书 column follows 档案; everything after it moves down one place, keeping the (sort_no, id) order.
            migrationBuilder.Sql("""
                UPDATE outsource_fields AS field
                JOIN outsource_fields AS files ON files.field_key='files'
                SET field.sort_no=field.sort_no+1
                WHERE field.sort_no>files.sort_no OR (field.sort_no=files.sort_no AND field.id>files.id);
                """);
            migrationBuilder.Sql("""
                INSERT INTO outsource_fields(field_key,built_in,label,data_type,sort_no,status,vendor_visible,vendor_editable,editor_scope)
                SELECT 'functionSpec',1,'功能规范书','TEXT',sort_no+1,'ACTIVE',1,0,'NONE'
                FROM outsource_fields WHERE field_key='files';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM outsource_fields WHERE field_key='functionSpec';");

            migrationBuilder.DropTable(
                name: "mes_function_spec_files");

            migrationBuilder.DropTable(
                name: "mes_function_specs");

            migrationBuilder.DropTable(
                name: "mes_production_tasks");

            migrationBuilder.DropColumn(
                name: "supervisor",
                table: "outsource_items");
        }
    }
}
