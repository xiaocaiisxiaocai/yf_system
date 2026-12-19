using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Yf.Api.Infrastructure.Migrations;

/// <summary>
/// Outsourcing mail content retention (2026-12-19): delivered mails lose their frozen body and Excel attachment after
/// the page-managed <c>retention.outsource_mail_content_days</c> (default 365, 0 = forever) while the record stays.
/// <c>content_purged_at</c> marks the cleared ones; the index lets the hourly sweep read only unpurged mails delivered
/// before its cutoff. Nothing is cleared here: the first sweep after startup applies the setting.
/// </summary>
[DbContext(typeof(YfDbContext))]
[Migration("20261219120902_AddOutsourceMailContentRetention")]
public sealed class AddOutsourceMailContentRetention : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "content_purged_at",
            table: "outsource_mails",
            type: "datetime(3)",
            nullable: true);
        migrationBuilder.CreateIndex(
            name: "idx_outsource_mails_content_retention",
            table: "outsource_mails",
            columns: ["content_purged_at", "sent_at", "id"]);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "idx_outsource_mails_content_retention", table: "outsource_mails");
        migrationBuilder.DropColumn(name: "content_purged_at", table: "outsource_mails");
    }
}
