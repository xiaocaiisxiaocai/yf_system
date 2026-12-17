using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Yf.Api.Infrastructure.Migrations;

[DbContext(typeof(YfDbContext))]
[Migration("20261216090200_AddOutsourceSyncView")]
public sealed class AddOutsourceSyncView : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        INSERT INTO permissions(code,name,type,parent_id,sort_no)
        SELECT 'outsource:sync_view','查看 IPMS 同步明细','ACTION',parent.id,146
        FROM permissions parent WHERE parent.code='outsource'
          AND NOT EXISTS (SELECT 1 FROM permissions WHERE code='outsource:sync_view');

        INSERT IGNORE INTO role_permissions(role_id,permission_id)
        SELECT r.id,p.id FROM roles r JOIN permissions p ON p.code='outsource:sync_view'
        WHERE r.is_built_in=1 AND r.name='系统管理员';
        """);

    // Keep explicit selections when rolling back and upgrading again.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
