using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations;

/// <summary>
/// 出机即完成 (外协清单契约, 2026-12-15): IPMS 出机状态 closes work orders at sync, so the manual 完成与重开 action is gone
/// and its permission code is retired. The grants of roles and the personal adjustments of accounts go with it; nobody
/// gains a capability. Data only; <c>Down</c> leaves reference data alone, like the other catalog migrations.
/// </summary>
public partial class RetireOutsourceCompletePermission : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DELETE rp FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id WHERE p.code='outsource:complete';
            DELETE o FROM user_permission_overrides o JOIN permissions p ON p.id=o.permission_id WHERE p.code='outsource:complete';
            DELETE FROM permissions WHERE code='outsource:complete';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The retired code, its role grants and personal adjustments are not reconstructed.
    }
}
