using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Yf.Api.Infrastructure.Migrations;

/// <summary>
/// 回退到上次发送 (2026-12-18): every send from now on also keeps the full stored state, and the new action is granted
/// only to the built-in system administrator (purchasing is granted by hand, never backfilled from another code).
/// </summary>
[DbContext(typeof(YfDbContext))]
[Migration("20261218120000_AddOutsourceRevertToSent")]
public sealed class AddOutsourceRevertToSent : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
                name: "last_sent_state",
                table: "outsource_items",
                type: "mediumtext",
                nullable: true,
                collation: "utf8mb4_unicode_ci")
            .Annotation("MySql:CharSet", "utf8mb4");

        // An empty database has no catalog yet: BootstrapSeedCatalog adds this row after the migration chain.
        migrationBuilder.Sql("""
            INSERT INTO permissions(code,name,type,parent_id,sort_no)
            SELECT 'outsource:revert_to_sent','回退工令到上次发送','ACTION',parent.id,150
            FROM permissions parent WHERE parent.code='outsource'
              AND NOT EXISTS (SELECT 1 FROM permissions WHERE code='outsource:revert_to_sent');

            INSERT IGNORE INTO role_permissions(role_id,permission_id)
            SELECT r.id,p.id FROM roles r JOIN permissions p ON p.code='outsource:revert_to_sent'
            WHERE r.is_built_in=1 AND r.name='系统管理员';
            """);
    }

    // Keep the permission and its explicit selections when rolling back and upgrading again.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn("last_sent_state", "outsource_items");
}
