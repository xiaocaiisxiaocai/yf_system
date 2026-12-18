using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Yf.Api.Infrastructure.Migrations;

[DbContext(typeof(YfDbContext))]
[Migration("20261218043000_AddSpecDownloadsAndLogs")]
public sealed class AddSpecDownloadsAndLogs : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>("vendor_spec_downloadable", "outsource_types",
            type: "tinyint(1)", nullable: false, defaultValue: true);

        // Only copy access on initial creation. Re-upgrading must not reverse a subsequent revocation.
        migrationBuilder.Sql("""
            UPDATE outsource_types SET vendor_spec_downloadable=vendor_spec_visible WHERE vendor_spec_visible=0;

            DROP TEMPORARY TABLE IF EXISTS yf_new_spec_actions;
            CREATE TEMPORARY TABLE yf_new_spec_actions LIKE permissions;
            INSERT INTO yf_new_spec_actions(code,name,type,parent_id,sort_no) VALUES
                ('outsource:spec_download','下载功能规范书','ACTION',(SELECT id FROM permissions WHERE code='outsource'),147),
                ('outsource:spec_read_log','查看规范书阅读日志','ACTION',(SELECT id FROM permissions WHERE code='outsource'),148),
                ('outsource:spec_download_log','查看规范书下载日志','ACTION',(SELECT id FROM permissions WHERE code='outsource'),149);
            DELETE added FROM yf_new_spec_actions added LEFT JOIN permissions p ON p.code=added.code
            WHERE p.id IS NOT NULL OR added.parent_id IS NULL;

            INSERT INTO permissions(code,name,type,parent_id,sort_no)
            SELECT code,name,type,parent_id,sort_no FROM yf_new_spec_actions ORDER BY sort_no;

            INSERT INTO role_permissions(role_id,permission_id)
            SELECT r.id,p.id FROM roles r
            CROSS JOIN yf_new_spec_actions added
            JOIN permissions p ON p.code=added.code
            LEFT JOIN role_permissions rp ON rp.role_id=r.id
                AND rp.permission_id=(SELECT id FROM permissions WHERE code='oem:audit_view')
            WHERE (r.is_built_in=1 AND r.name='系统管理员')
               OR (added.code IN ('outsource:spec_read_log','outsource:spec_download_log') AND rp.role_id IS NOT NULL);

            INSERT INTO user_permission_overrides(user_id,permission_id,effect)
            SELECT o.user_id,p.id,o.effect FROM user_permission_overrides o
            JOIN permissions held ON held.id=o.permission_id AND held.code='oem:audit_view'
            JOIN yf_new_spec_actions added ON added.code IN ('outsource:spec_read_log','outsource:spec_download_log')
            JOIN permissions p ON p.code=added.code;
            DROP TEMPORARY TABLE yf_new_spec_actions;
            """);
    }

    // Preserve explicit selections for re-upgrade, as with SplitPermissionBoundaries.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn("vendor_spec_downloadable", "outsource_types");
}
