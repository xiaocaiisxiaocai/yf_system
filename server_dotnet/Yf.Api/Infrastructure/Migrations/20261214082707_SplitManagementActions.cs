using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations;

public partial class SplitManagementActions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Copy only the original action, including personal exclusions. An empty store is seeded later.
        (string Source, string Code, string Name, int Sort)[] splits =
        [
            ("user:manage", "user:create", "新增用户", 98),
            ("user:manage", "user:status", "启停用户", 99),
            ("user:manage", "user:reset_password", "重置用户密码", 100),
            ("user:manage", "user:export", "导出用户", 101),
            ("role:manage", "role:grant", "分配角色权限", 102),
            ("supplier:account", "supplier:reset_password", "重置供应商账号密码", 103),
            ("supplier:account", "supplier:account_export", "导出供应商账号", 104),
            ("supplier:manage", "supplier:contact_export", "导出供应商联络人", 105),
            ("dict:manage", "dict:view", "查看数据字典", 106),
            ("dict:manage", "dict:create", "新增数据字典项", 107),
            ("outsource:send", "outsource:mail_view", "查看外发邮件记录与附件", 108),
            ("outsource:send", "outsource:mail_retry", "重试发送外发邮件", 109),
            ("announcement:withdraw", "announcement:delete", "删除已下架公告", 110),
            ("oem:file_download", "oem:file_preview", "预览 ODM/OEMA 文件", 111),
        ];
        foreach (var (source, code, name, sort) in splits)
        {
            migrationBuilder.Sql($"""
                INSERT INTO permissions(code,name,type,parent_id,sort_no)
                SELECT '{code}','{name}','ACTION',p.parent_id,{sort} FROM permissions p
                WHERE p.code='{source}' AND NOT EXISTS
                    (SELECT 1 FROM (SELECT code FROM permissions) existing WHERE existing.code='{code}');

                INSERT IGNORE INTO role_permissions(role_id,permission_id)
                SELECT rp.role_id,target.id FROM role_permissions rp
                JOIN permissions held ON held.id=rp.permission_id AND held.code='{source}'
                JOIN permissions target ON target.code='{code}';

                INSERT IGNORE INTO user_permission_overrides(user_id,permission_id,effect)
                SELECT o.user_id,target.id,o.effect FROM user_permission_overrides o
                JOIN permissions held ON held.id=o.permission_id AND held.code='{source}'
                JOIN permissions target ON target.code='{code}';
                """);
        }
        migrationBuilder.Sql("""
            UPDATE permissions SET name='编辑用户' WHERE code='user:manage';
            UPDATE permissions SET name='维护角色' WHERE code='role:manage';
            UPDATE permissions SET name='编辑数据字典' WHERE code='dict:manage';
            UPDATE permissions SET name='下载 ODM/OEMA 文件' WHERE code='oem:file_download';
            """);
    }

    // Older binaries ignore the new codes. Never delete individually edited grants on rollback.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
