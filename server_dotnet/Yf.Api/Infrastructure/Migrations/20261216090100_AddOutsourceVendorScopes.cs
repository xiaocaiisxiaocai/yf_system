using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Yf.Api.Infrastructure.Migrations;

[DbContext(typeof(YfDbContext))]
[Migration("20261216090100_AddOutsourceVendorScopes")]
public sealed class AddOutsourceVendorScopes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A missing row preserves the historic default. Keep an explicit version even after resetting to ALL.
        // CHARACTER SET is written out as well as COLLATE: MySQL 8 rewrites a COLLATE-only longtext
        // when the test schema template replays SHOW CREATE TABLE, so the two schemas would diverge.
        migrationBuilder.Sql("""
            CREATE TABLE outsource_vendor_scopes (
                user_id bigint unsigned NOT NULL,
                vendor_ids longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL,
                version bigint unsigned NOT NULL,
                PRIMARY KEY (user_id),
                CONSTRAINT fk_outsource_vendor_scopes_user FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE outsource_vendor_scopes");
}
