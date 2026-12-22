using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.SystemManagement;

/// <summary>
/// Mails everyone who can manage backups when a scheduled backup failed (a failed day is not retried by itself).
/// Queued in the transaction that records the failure; the business reminder switches do not apply to it.
/// </summary>
internal static class DatabaseBackupAlerts
{
    internal const string FailedEvent = "BACKUP_FAILED";
    private const string ManagePermission = "backup:manage";

    /// <summary>The mail names no cause: the tool's message may hold server details, which stay on the settings page.</summary>
    internal static async Task EnqueueAsync(YfDbContext context, DatabaseBackupRun run, string webBaseUrl, DateTime now, CancellationToken ct)
    {
        var recipients = await Recipients(context).Select(user => new { user.Id, user.Email }).ToArrayAsync(ct);
        var started = run.StartedAt.AddHours(8).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        context.EmailOutbox.AddRange(recipients.Select(user => new EmailOutbox
        {
            EventType = FailedEvent,
            DedupeKey = $"backup:failed:{run.Id}:{user.Id}",
            RecipientUserId = user.Id,
            RecipientEmail = user.Email.Trim(),
            Subject = "数据库定时备份失败",
            Body = $"{started} 开始的数据库定时备份没有成功，今天不会自动重试。\n\n请到「系统参数 → 数据库备份」查看失败原因，处理后点击「立即备份」。\n\n{webBaseUrl.TrimEnd('/')}/system/config",
            Status = MailStatuses.Pending,
            CreatedAt = now,
        }));
        await context.SaveChangesAsync(ct);
    }

    internal static IQueryable<User> Recipients(YfDbContext context)
    {
        var managers = AccessService.UsersWithPermission(context, ManagePermission);
        return context.Users.Where(user => user.UserType == UserTypes.Internal && user.Status == AccountStatuses.Active
            && user.Email.Trim() != string.Empty && managers.Contains(user.Id));
    }
}

/// <summary>Send-time check: the recipient must still manage backups and still use the address.</summary>
public sealed class DatabaseBackupMailPolicy : IOutboxRecipientPolicy
{
    public string EventTypePrefix => "BACKUP_";
    /// <summary>No prefix, so deliveries appear in the ordinary mail records.</summary>
    public string AuditActionPrefix => "";

    public async Task<OutboxDecision> EvaluateAsync(MySqlConnection conn, MySqlTransaction tx, OutboxMailInfo mail, CancellationToken ct)
    {
        await using var context = EfDb.Use(conn, tx);
        var email = await DatabaseBackupAlerts.Recipients(context).Where(user => user.Id == mail.RecipientUserId)
            .Select(user => user.Email).SingleOrDefaultAsync(ct);
        return email is not null && string.Equals(email.Trim(), mail.RecipientEmail.Trim(), StringComparison.OrdinalIgnoreCase)
            ? OutboxDecision.Allow
            : OutboxDecision.Cancel("收件人已无权接收该通知", "BACKUP_RECIPIENT_UNAUTHORIZED");
    }
}
