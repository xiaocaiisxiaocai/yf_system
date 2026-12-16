using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations;

/// <summary>
/// New actions require an explicit grant. The only carry-over for ordinary accounts is the existing
/// ability to inspect storage and backup settings, including personal exclusions for those same settings.
/// </summary>
[DbContext(typeof(YfDbContext))]
[Migration("20261216090000_SplitPermissionBoundaries")]
public sealed class SplitPermissionBoundaries : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Match installed identifiers and collation. Keep only genuinely new rows so a Down/Up
        // cannot re-grant an action removed by an administrator after the first upgrade.
        migrationBuilder.Sql("""
            DROP TEMPORARY TABLE IF EXISTS yf_new_boundary_actions;
            CREATE TEMPORARY TABLE yf_new_boundary_actions LIKE permissions;
            INSERT INTO yf_new_boundary_actions(code,name,type,parent_id,sort_no) VALUES
                ('project:review','确认、退回资料与重开项目','ACTION',(SELECT id FROM permissions WHERE code='project:view'),112),
                ('project:copy','复制项目及文件','ACTION',(SELECT id FROM permissions WHERE code='project:view'),113),
                ('supplier:account_import','导入供应商账号','ACTION',(SELECT id FROM permissions WHERE code='supplier:list'),114),
                ('supplier:contact_import','导入供应商联络人','ACTION',(SELECT id FROM permissions WHERE code='supplier:list'),115),
                ('outsource:history','查看工令变更履历','ACTION',(SELECT id FROM permissions WHERE code='outsource'),116),
                ('outsource:spec_view','预览工令功能规范书','ACTION',(SELECT id FROM permissions WHERE code='outsource'),117),
                ('outsource:file_download','下载工令档案','ACTION',(SELECT id FROM permissions WHERE code='outsource'),118),
                ('outsource:sync_all','同步全部未完成工令','ACTION',(SELECT id FROM permissions WHERE code='outsource'),119),
                ('outsource:skip_notice','标记工令无需通知','ACTION',(SELECT id FROM permissions WHERE code='outsource'),120),
                ('outsource:import_update','导入更新已有工令','ACTION',(SELECT id FROM permissions WHERE code='outsource'),121),
                ('outsource:field_access','设置工令栏位权限与通知','ACTION',(SELECT id FROM permissions WHERE code='outsource'),122),
                ('outsource:contact_view','查看对接联络表','ACTION',(SELECT id FROM permissions WHERE code='outsource'),123),
                ('outsource:contact_export','导出对接联络表','ACTION',(SELECT id FROM permissions WHERE code='outsource'),124),
                ('outsource:mail_attachment','下载工令邮件附件','ACTION',(SELECT id FROM permissions WHERE code='outsource'),125),
                ('outsource:vendor_scope','分配工令厂商范围','ACTION',(SELECT id FROM permissions WHERE code='outsource'),126),
                ('outsource:recipient_settings','维护工令邮件收件人','ACTION',(SELECT id FROM permissions WHERE code='outsource'),127),
                ('oem:account_reset','重置厂商账号密码','ACTION',(SELECT id FROM permissions WHERE code='oem'),128),
                ('oem:account_status','启停厂商账号','ACTION',(SELECT id FROM permissions WHERE code='oem'),129),
                ('oem:account_import','导入厂商账号','ACTION',(SELECT id FROM permissions WHERE code='oem'),130),
                ('oem:company_import','导入厂商','ACTION',(SELECT id FROM permissions WHERE code='oem'),131),
                ('oem:contact_import','导入厂商联络人','ACTION',(SELECT id FROM permissions WHERE code='oem'),132),
                ('oem:account_export','导出厂商账号','ACTION',(SELECT id FROM permissions WHERE code='oem'),133),
                ('oem:company_export','导出厂商','ACTION',(SELECT id FROM permissions WHERE code='oem'),134),
                ('oem:contact_export','导出厂商联络人','ACTION',(SELECT id FROM permissions WHERE code='oem'),135),
                ('oem:recipient_manage','维护厂商可选内部收件人','ACTION',(SELECT id FROM permissions WHERE code='oem'),136),
                ('oem:receive','接收厂商传递单','ACTION',(SELECT id FROM permissions WHERE code='oem'),137),
                ('oem:transfer_withdraw','撤回本人传递单','ACTION',(SELECT id FROM permissions WHERE code='oem'),138),
                ('storage:view','查看存储位置','ACTION',(SELECT id FROM permissions WHERE code='system:config'),139),
                ('backup:view','查看数据库备份','ACTION',(SELECT id FROM permissions WHERE code='system:config'),140),
                ('backup:run','立即执行数据库备份','ACTION',(SELECT id FROM permissions WHERE code='system:config'),141),
                ('mail:retry','全局重试通知邮件','ACTION',(SELECT id FROM permissions WHERE code='system:config'),142),
                ('user:access_view','查看用户授权详情','ACTION',(SELECT id FROM permissions WHERE code='org:user'),143),
                ('announcement:view','阅读公告','ACTION',(SELECT id FROM permissions WHERE code='announcement'),144),
                ('announcement:external','对厂商发布公告','ACTION',(SELECT id FROM permissions WHERE code='announcement'),145);

            DELETE added FROM yf_new_boundary_actions added
            LEFT JOIN permissions existing ON existing.code=added.code
            WHERE existing.id IS NOT NULL OR added.parent_id IS NULL;

            INSERT INTO permissions(code,name,type,parent_id,sort_no)
            SELECT code,name,type,parent_id,sort_no FROM yf_new_boundary_actions ORDER BY sort_no;

            INSERT INTO role_permissions(role_id,permission_id)
            SELECT r.id,p.id FROM roles r
            CROSS JOIN yf_new_boundary_actions added
            JOIN permissions p ON p.code=added.code
            WHERE r.is_built_in=1 AND r.name='系统管理员';

            UPDATE permissions SET name='发布公告' WHERE code='announcement:publish';
            UPDATE permissions SET name='查看外发邮件记录' WHERE code='outsource:mail_view';
            UPDATE permissions SET name='填写外发工令栏位' WHERE code='outsource:fill';
            UPDATE permissions SET name='同步所选 IPMS 工令' WHERE code='outsource:sync';
            """);

        foreach (var area in new[] { "storage", "backup" })
        {
            migrationBuilder.Sql($"""
                INSERT INTO role_permissions(role_id,permission_id)
                SELECT rp.role_id,target.id FROM role_permissions rp
                JOIN roles r ON r.id=rp.role_id
                JOIN permissions held ON held.id=rp.permission_id AND held.code='{area}:manage'
                JOIN yf_new_boundary_actions added ON added.code='{area}:view'
                JOIN permissions target ON target.code=added.code
                WHERE NOT (r.is_built_in=1 AND r.name='系统管理员');

                INSERT INTO user_permission_overrides(user_id,permission_id,effect)
                SELECT o.user_id,target.id,o.effect FROM user_permission_overrides o
                JOIN permissions held ON held.id=o.permission_id AND held.code='{area}:manage'
                JOIN yf_new_boundary_actions added ON added.code='{area}:view'
                JOIN permissions target ON target.code=added.code;
                """);
        }
        migrationBuilder.Sql("DROP TEMPORARY TABLE yf_new_boundary_actions;");
    }

    // Earlier releases have no representation for these selections. Preserve them for re-upgrade.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
