using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations;

/// <summary>
/// Reading the IPMS data page gets its own code, so it can be granted without the connection settings. Every role
/// and personal adjustment of the connection code gets the same for the new one, so nobody gains or loses anything.
/// Data only; <c>Down</c> keeps the row and grants, which older versions ignore.
/// </summary>
public partial class SplitIpmsViewPermission : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Migrations precede the catalog on an empty installation, so every statement is a no-op there.
        migrationBuilder.Sql("""
            INSERT INTO permissions(code,name,type,parent_id,sort_no)
            SELECT 'outsource:ipms_view','查看 IPMS 资料','ACTION',p.parent_id,97 FROM permissions p
            WHERE p.code='outsource:ipms_settings'
              AND NOT EXISTS (SELECT 1 FROM (SELECT code FROM permissions) existing WHERE existing.code='outsource:ipms_view');

            INSERT IGNORE INTO role_permissions(role_id,permission_id)
            SELECT rp.role_id,target.id FROM role_permissions rp
            JOIN permissions held ON held.id=rp.permission_id AND held.code='outsource:ipms_settings'
            JOIN permissions target ON target.code='outsource:ipms_view';

            INSERT IGNORE INTO user_permission_overrides(user_id,permission_id,effect)
            SELECT o.user_id,target.id,o.effect FROM user_permission_overrides o
            JOIN permissions held ON held.id=o.permission_id AND held.code='outsource:ipms_settings'
            JOIN permissions target ON target.code='outsource:ipms_view';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
