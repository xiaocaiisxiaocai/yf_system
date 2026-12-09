using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOutsourceTypeOwners : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "outsource_type_owner_users",
                columns: table => new
                {
                    type_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    action = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    user_id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_type_owner_users", x => new { x.type_id, x.action, x.user_id });
                    table.ForeignKey(
                        name: "fk_outsource_type_owner_users_type",
                        column: x => x.type_id,
                        principalTable: "outsource_types",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_outsource_type_owner_users_user",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateIndex(
                name: "idx_outsource_type_owner_users_user",
                table: "outsource_type_owner_users",
                column: "user_id");
            migrationBuilder.Sql("""
                INSERT INTO permissions(code,name,type,parent_id,sort_no)
                SELECT 'outsource:type_owner_manage','管理外发类型负责人','ACTION',parent.id,88
                FROM permissions parent
                WHERE parent.code='outsource'
                  AND NOT EXISTS (SELECT 1 FROM permissions existing WHERE existing.code='outsource:type_owner_manage');
                """);
            migrationBuilder.Sql("""
                INSERT IGNORE INTO role_permissions(role_id,permission_id)
                SELECT r.id,p.id FROM roles r
                INNER JOIN permissions p ON p.code='outsource:type_owner_manage'
                WHERE r.is_built_in=1 AND r.name='系统管理员';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Keeps the outsource:type_owner_manage permission and its grants: reference data survives a rollback (round-trip convention).
            migrationBuilder.DropTable(
                name: "outsource_type_owner_users");
        }
    }
}
