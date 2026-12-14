using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations;

/// <summary>
/// Menu codes stop being grantable (page access follows the action codes) and a few coarse codes are split.
/// Every split code goes to exactly the roles that held its source code, so nobody gains or loses a capability.
/// Data only; <c>Down</c> keeps the reorganized catalog because older versions cannot express the split grants.
/// </summary>
public partial class ReorganizePermissionCatalog : Migration
{
    // source code -> (new code, name, sort). The new row hangs below the same module heading as its source.
    private static readonly (string Source, string Code, string Name, int Sort)[] Splits =
    [
        ("user:manage", "user:grant", "分配角色、个人权限与数据范围", 89),
        ("user:manage", "user:import", "导入账号", 90),
        ("config:manage", "mail:manage", "邮件服务器与发送管理", 91),
        ("oem:company_manage", "oem:contact_manage", "ODM/OEMA 联络人管理", 92),
        ("outsource:fill", "outsource:complete", "标记外发工令完成", 93),
        ("outsource:fill", "outsource:sync", "手动同步 IPMS", 94),
        ("outsource:settings", "outsource:field_settings", "外发工令栏位设定", 95),
        ("outsource:settings", "outsource:ipms_settings", "IPMS 连接设置", 96),
    ];

    private static readonly (string Old, string Code, string Name, string Type)[] Renames =
    [
        ("project:list", "project:view", "查看项目", "ACTION"),
        ("org:dept", "dept:view", "查看组织架构", "ACTION"),
        ("outsource:manage", "outsource:fill", "编辑外发工令", "ACTION"),
    ];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Migrations precede the catalog on an empty installation, so every statement is a no-op there.
        // Older migrations can bring a retired code back after a rollback; a rename then merges into the existing row.
        foreach (var (old, code, name, type) in Renames)
        {
            migrationBuilder.Sql($"""
                INSERT IGNORE INTO role_permissions(role_id,permission_id)
                SELECT rp.role_id,target.id FROM role_permissions rp
                JOIN permissions held ON held.id=rp.permission_id AND held.code='{old}'
                JOIN permissions target ON target.code='{code}';

                UPDATE permissions child
                JOIN permissions held ON held.id=child.parent_id AND held.code='{old}'
                JOIN permissions target ON target.code='{code}'
                SET child.parent_id=target.id;

                DELETE rp FROM role_permissions rp
                JOIN permissions held ON held.id=rp.permission_id AND held.code='{old}'
                JOIN permissions target ON target.code='{code}';

                DELETE held FROM permissions held
                JOIN (SELECT code FROM permissions) target ON target.code='{code}'
                WHERE held.code='{old}';

                UPDATE permissions SET code='{code}', name='{name}', type='{type}' WHERE code='{old}';
                """);
        }
        foreach (var (source, code, name, sort) in Splits)
        {
            migrationBuilder.Sql($"""
                INSERT INTO permissions(code,name,type,parent_id,sort_no)
                SELECT '{code}','{name}','ACTION',p.parent_id,{sort} FROM permissions p
                WHERE p.code='{source}' AND NOT EXISTS (SELECT 1 FROM (SELECT code FROM permissions) existing WHERE existing.code='{code}');

                INSERT IGNORE INTO role_permissions(role_id,permission_id)
                SELECT rp.role_id,target.id FROM role_permissions rp
                JOIN permissions held ON held.id=rp.permission_id AND held.code='{source}'
                JOIN permissions target ON target.code='{code}';
                """);
        }
        // Module headings stay in the catalog for grouping but are never granted.
        migrationBuilder.Sql("""
            DELETE rp FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id WHERE p.type='MENU';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
