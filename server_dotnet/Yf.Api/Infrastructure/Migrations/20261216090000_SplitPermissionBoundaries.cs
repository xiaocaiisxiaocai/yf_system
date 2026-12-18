using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations;

/// <summary>
/// Carry forward old capabilities only when the corresponding action is first created.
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
                ('announcement:external','对厂商发布公告','ACTION',(SELECT id FROM permissions WHERE code='announcement'),145),
                ('outsource:sync_view','查看 IPMS 同步明细','ACTION',(SELECT id FROM permissions WHERE code='outsource'),146);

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
        PreserveLegacyAccess(migrationBuilder);
        migrationBuilder.Sql("DROP TEMPORARY TABLE yf_new_boundary_actions;");
    }

    // Only the pre-split upgrade has yf_new_boundary_actions rows. Include sync_view here
    // so the later AddOutsourceSyncView (also used by partially upgraded sites) is a no-op.
    // Each rule is an AND; multiple paths to the same action are alternatives.
    private static void PreserveLegacyAccess(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            DROP TEMPORARY TABLE IF EXISTS yf_legacy_paths, yf_legacy_ids, yf_legacy_roles;
            CREATE TEMPORARY TABLE yf_legacy_paths(
                target_code varchar(100), source_code varchar(100), required_code varchar(100)
            ) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            INSERT INTO yf_legacy_paths VALUES
                ('project:review','project:view',NULL),
                ('project:copy','project:create','project:view'),
                ('supplier:account_import','supplier:account',NULL),
                ('supplier:contact_import','supplier:manage',NULL),
                ('outsource:history','outsource:view',NULL),
                ('outsource:spec_view','outsource:view',NULL),
                ('outsource:file_download','outsource:file_view','outsource:view'),
                ('outsource:sync_all','outsource:sync','outsource:view'),
                ('outsource:sync_all','outsource:sync','outsource:ipms_settings'),
                ('outsource:sync_view','outsource:view',NULL),
                ('outsource:sync_view','outsource:ipms_settings',NULL),
                ('outsource:skip_notice','outsource:send','outsource:view'),
                ('outsource:import_update','outsource:import','outsource:view'),
                ('outsource:field_access','outsource:field_settings',NULL),
                ('outsource:contact_view','outsource:view',NULL),
                ('outsource:contact_view','outsource:contact_manage',NULL),
                ('outsource:contact_export','outsource:view',NULL),
                ('outsource:contact_export','outsource:contact_manage',NULL),
                ('outsource:mail_attachment','outsource:mail_view',NULL),
                ('outsource:recipient_settings','outsource:settings',NULL),
                ('oem:account_reset','oem:account_manage',NULL),
                ('oem:account_status','oem:account_manage',NULL),
                ('oem:account_import','oem:account_manage',NULL),
                ('oem:account_export','oem:account_manage',NULL),
                ('oem:company_import','oem:company_manage',NULL),
                ('oem:company_export','oem:company_manage',NULL),
                ('oem:contact_import','oem:contact_manage',NULL),
                ('oem:contact_export','oem:contact_manage',NULL),
                ('oem:recipient_manage','oem:company_manage',NULL),
                ('oem:receive','oem:transfer_view','oem:file_download'),
                ('oem:transfer_withdraw','oem:transfer_create',NULL),
                ('backup:run','backup:manage',NULL),
                ('mail:retry','mail:manage',NULL),
                ('user:access_view','user:view',NULL),
                ('user:access_view','user:manage',NULL),
                ('announcement:external','announcement:publish',NULL);

            CREATE TEMPORARY TABLE yf_legacy_ids AS
            SELECT t.id target_id, s.id source_id, q.id required_id
            FROM yf_legacy_paths m
            JOIN yf_new_boundary_actions added ON added.code=m.target_code
            JOIN permissions t ON t.code=m.target_code
            JOIN permissions s ON s.code=m.source_code
            LEFT JOIN permissions q ON q.code=m.required_code
            WHERE m.required_code IS NULL OR q.id IS NOT NULL;

            -- Unassigned templates may be supplier roles. Never make a supplier role internal.
            CREATE TEMPORARY TABLE yf_legacy_roles AS
            SELECT r.id FROM roles r
            JOIN user_roles ur ON ur.role_id=r.id JOIN users u ON u.id=ur.user_id
            WHERE NOT (r.is_built_in=1 AND r.name IN ('系统管理员','供应商人员'))
            GROUP BY r.id HAVING MIN(u.user_type='INTERNAL')=1;

            INSERT INTO role_permissions(role_id,permission_id)
            SELECT DISTINCT r.id, m.target_id FROM yf_legacy_roles r
            JOIN role_permissions src ON src.role_id=r.id
            JOIN yf_legacy_ids m ON m.source_id=src.permission_id
            LEFT JOIN role_permissions req ON req.role_id=r.id AND req.permission_id=m.required_id
            WHERE m.required_id IS NULL OR req.permission_id IS NOT NULL;

            INSERT INTO role_permissions(role_id,permission_id)
            SELECT r.id,p.id FROM yf_legacy_roles r
            JOIN yf_new_boundary_actions a ON a.code='announcement:view'
            JOIN permissions p ON p.code=a.code;

            -- One role per account. Re-evaluate every path with personal GRANT/DENY applied
            -- before comparing with the inherited result. Never pin ordinary role grants to users.
            INSERT INTO user_permission_overrides(user_id,permission_id,effect)
            SELECT ur.user_id,m.target_id,
                IF(MAX((COALESCE(os.effect='GRANT',src.permission_id IS NOT NULL))
                    AND (m.required_id IS NULL OR COALESCE(oq.effect='GRANT',req.permission_id IS NOT NULL))),
                    'GRANT','DENY') AS new_effect
            FROM yf_legacy_roles r JOIN user_roles ur ON ur.role_id=r.id
            CROSS JOIN yf_legacy_ids m
            LEFT JOIN role_permissions src ON src.role_id=r.id AND src.permission_id=m.source_id
            LEFT JOIN role_permissions req ON req.role_id=r.id AND req.permission_id=m.required_id
            LEFT JOIN role_permissions inherited ON inherited.role_id=r.id AND inherited.permission_id=m.target_id
            LEFT JOIN user_permission_overrides os ON os.user_id=ur.user_id AND os.permission_id=m.source_id
            LEFT JOIN user_permission_overrides oq ON oq.user_id=ur.user_id AND oq.permission_id=m.required_id
            GROUP BY ur.user_id,m.target_id
            HAVING (new_effect='GRANT') <> MAX(inherited.permission_id IS NOT NULL);

            DROP TEMPORARY TABLE yf_legacy_paths, yf_legacy_ids, yf_legacy_roles;
            """);

    // Earlier releases have no representation for these selections. Preserve them for re-upgrade.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
