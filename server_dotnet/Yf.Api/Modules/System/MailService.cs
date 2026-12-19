using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Projects;

namespace Yf.Api.Modules.SystemManagement;

/// <summary>Identity and routing facts passed to the business line that owns a queued mail.</summary>
public sealed record OutboxMailInfo(
    ulong Id,
    string EventType,
    string? DedupeKey,
    ulong? RecipientUserId,
    string RecipientEmail,
    string? RecipientRealm,
    ulong? RecipientAccountId,
    ulong? OemTransferId);

public sealed record OutboxDecision(bool Allowed, string? Reason, string? AuditReason)
{
    public static readonly OutboxDecision Allow = new(true, null, null);
    public static OutboxDecision Cancel(string reason, string auditReason) => new(false, reason, auditReason);
}

/// <summary>
/// Owns send-time authorization for a separate business line that shares the outbox and SMTP worker.
/// </summary>
public interface IOutboxRecipientPolicy
{
    string EventTypePrefix { get; }
    string AuditActionPrefix { get; }
    Task<OutboxDecision> EvaluateAsync(
        MySqlConnection conn, MySqlTransaction tx, OutboxMailInfo mail, CancellationToken ct);
}

public sealed class MailService
{
    private readonly AppDb db;
    private readonly AuditService audit;
    private readonly ILogger<MailService> logger;
    private readonly ISmtpDelivery smtp;
    private readonly SmtpSettingsService settings;
    private readonly AppOptions options;
    private readonly TimeProvider time;
    private readonly IOutboxRecipientPolicy[] policies;
    private readonly object breakerGate = new();
    private DateTimeOffset breakerOpenUntil = DateTimeOffset.MinValue;
    private TimeSpan breakerDelay = TimeSpan.Zero;
    private string? breakerSettingsKey;
    private long nextExpirySweepTicks;
    // Per-message run of "SMTP unavailable" failures (process memory; the site is single-instance). See RecordUnavailableFailure.
    private readonly Dictionary<ulong, UnavailableStreak> unavailableStreaks = new();
    private long successEpoch;

    /// <summary>First pause after SMTP itself is unavailable; doubles on every consecutive failure.</summary>
    internal static readonly TimeSpan BreakerInitialDelay = TimeSpan.FromMinutes(1);
    /// <summary>Kept short so delivery resumes within minutes of an intermittent network fault clearing.</summary>
    internal static readonly TimeSpan BreakerMaximumDelay = TimeSpan.FromMinutes(5);
    /// <summary>
    /// Waits before reconnecting after a fast connect/TLS failure (e.g. a reset during the TLS handshake) in the
    /// same delivery, before the breaker is tripped. Nothing was sent at that stage, so reconnecting cannot duplicate mail.
    /// </summary>
    internal TimeSpan[] ConnectRetryDelays { get; init; } = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10)];
    internal const string RetryNowAuditAction = "EMAIL_RETRY_NOW";
    private readonly SemaphoreSlim wake = new(0, 1);
    internal static readonly TimeSpan ExpirySweepInterval = TimeSpan.FromMinutes(1);
    internal const string ExpiredPendingReason = "待发送邮件超过有效期，已取消";
    internal const string ExpiredPendingAuditReason = "PENDING_EXPIRED";
    internal const string SmtpUnavailableAuditReason = "SMTP_UNAVAILABLE";
    /// <summary>Consecutive unavailable-type failures of one message, with SMTP proven healthy in between, after which it is failed.</summary>
    internal const int PoisonUnavailableAttempts = 3;
    private const int MaximumTrackedUnavailableMails = 4096;
    internal const string PoisonedSendError = "该邮件多次导致 SMTP 连接中断，已停止重试";
    internal const string PoisonedAuditReason = "SMTP_REPEATED_DISCONNECT";

    public MailService(
        AppDb db,
        AppOptions options,
        AuditService audit,
        ILogger<MailService> logger)
        : this(db, options, audit, logger, new MailKitSmtpDelivery())
    {
    }

    public MailService(
        AppDb db,
        AppOptions options,
        AuditService audit,
        ILogger<MailService> logger,
        IEnumerable<IOutboxRecipientPolicy> policies)
        : this(db, options, audit, logger, new MailKitSmtpDelivery(), null, policies)
    {
    }

    internal MailService(
        AppDb db,
        AppOptions options,
        AuditService audit,
        ILogger<MailService> logger,
        ISmtpDelivery smtp,
        TimeProvider? time = null,
        IEnumerable<IOutboxRecipientPolicy>? policies = null)
    {
        this.db = db;
        this.audit = audit;
        this.logger = logger;
        this.smtp = smtp;
        this.options = options;
        this.time = time ?? TimeProvider.System;
        this.policies = policies?.ToArray() ?? [];
        settings = new(db, options, audit);
    }

    private IOutboxRecipientPolicy? PolicyFor(string eventType) =>
        policies.FirstOrDefault(policy => eventType.StartsWith(policy.EventTypePrefix, StringComparison.Ordinal));

    private string AuditAction(string eventType, string action) =>
        (PolicyFor(eventType)?.AuditActionPrefix ?? string.Empty) + action;

    private IQueryable<Infrastructure.Entities.EmailOutbox> CollaborationOnly(
        IQueryable<Infrastructure.Entities.EmailOutbox> query)
    {
        foreach (var prefix in policies.Select(policy => policy.EventTypePrefix))
            query = query.Where(mail => !mail.EventType.StartsWith(prefix));
        return query;
    }

    public static string SanitizeError(string message)
    {
        if (new[] { "SMTP 认证失败", "SMTP 连接超时", "SMTP 连接失败", "SMTP 发送失败", "收件地址或发件地址无效" }.Contains(message)) return message;
        var text = message.ToLowerInvariant();
        if (text.Contains("地址") || text.Contains("address") || text.Contains("mailbox")) return "收件地址或发件地址无效";
        if (text.Contains("timeout") || text.Contains("timed out") || text.Contains("连接超时")) return "SMTP 连接超时";
        if (new[] { "auth", "credential", "login", "password", "认证失败" }.Any(text.Contains)) return "SMTP 认证失败";
        return new[] { "connect", "dns", "network", "tls" }.Any(text.Contains) ? "SMTP 连接失败" : "SMTP 发送失败";
    }

    /// <summary>
    /// Administrator-facing explanation of a failed delivery, built like the connection check: fixed Chinese text,
    /// socket error names and SMTP status codes only, never the server's reply text or credentials.
    /// </summary>
    internal static string DeliveryDiagnosis(Exception error, string? stage)
    {
        if (error is OperationCanceledException) return "SMTP 服务器无响应（超时）：请检查网络、防火墙或代理";
        if (error is SmtpSenderAddressException) return "发件邮箱地址无效：请检查并重新保存 SMTP 配置";
        // A refused or unresolvable connection is a connect failure; anything else during connect happened after TCP succeeded.
        var connectFailure = error is System.Net.Sockets.SocketException
        {
            SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused or System.Net.Sockets.SocketError.HostNotFound
                or System.Net.Sockets.SocketError.TryAgain or System.Net.Sockets.SocketError.NoData
                or System.Net.Sockets.SocketError.TimedOut or System.Net.Sockets.SocketError.NetworkUnreachable
                or System.Net.Sockets.SocketError.HostUnreachable
        };
        var step = connectFailure ? MailKitSmtpDiagnoser.Connect : stage ?? "";
        var text = MailKitSmtpDiagnoser.Explain(step, error, CancellationToken.None);
        return text.StartsWith("检测失败", StringComparison.Ordinal) ? $"发送失败（{error.GetType().Name}）" : text;
    }

    public static async Task<bool> EnabledAsync(MySqlConnection conn, CancellationToken ct)
        => (await EmailNotificationPolicy.LoadAsync(conn, null, ct)).GlobalEnabled;

    public async Task<MailStatusResponse> StatusAsync(CancellationToken ct, string scope = "collaboration")
    {
        if (scope is not ("collaboration" or "oem" or "all")) throw ApiException.BadRequest("邮件业务范围无效");
        await using var conn = await db.OpenAsync(ct);
        var resolved = await settings.ResolveAsync(conn, null, ct);
        var notificationPolicy = await EmailNotificationPolicy.LoadAsync(conn, null, ct);
        var cfg = resolved.Options;
        var configured = resolved.Configured;
        await using var context = EfDb.Use(conn);
        var queue = scope == "all" ? context.EmailOutbox.AsQueryable()
            : scope == "oem" ? context.EmailOutbox.Where(mail => mail.EventType.StartsWith("OEM_"))
            : CollaborationOnly(context.EmailOutbox);
        var counts = (await queue
            .Where(mail => mail.EventType != "STORAGE_WARNING")
            .GroupBy(mail => mail.Status)
            .Select(group => new { Status = group.Key, Count = group.LongCount() })
            .ToListAsync(ct))
            .ToDictionary(item => item.Status, item => checked((ulong)item.Count));
        var missingCount = checked((ulong)await context.Users.LongCountAsync(
            user => user.UserType == UserTypes.Internal && user.Status == AccountStatuses.Active && user.Email.Trim() == string.Empty, ct));
        var missing = await context.Users
            .Where(user => user.UserType == UserTypes.Internal && user.Status == AccountStatuses.Active && user.Email.Trim() == string.Empty)
            .OrderBy(user => user.EmployeeNo)
            .Take(20)
            .Select(user => new MissingEmailAccount(user.Id, user.EmployeeNo, user.RealName, user.UserType, user.Status))
            .ToListAsync(ct);
        var auditActions = MailLogActions(scope, "all");
        var recent = await ReadMailLogsAsync(context, context.AuditLogs.Where(log => Enumerable.Contains(auditActions, log.Action)), 0, 10, ct);
        var latestSentAt = await queue.Where(mail => mail.Status == MailStatuses.Sent)
            .Select(mail => mail.SentAt).MaxAsync(ct);
        // Retries count as failures here: while SMTP is unavailable mail keeps its retry budget and never reaches FAILED.
        var failureActions = MailLogActions(scope, "problem");
        var latestFailure = (await ReadMailLogsAsync(context,
            context.AuditLogs.Where(log => Enumerable.Contains(failureActions, log.Action)), 0, 1, ct)).FirstOrDefault();
        var missingOemContacts = scope == "collaboration" ? 0UL : checked((ulong)await context.OemCompanies.LongCountAsync(
            company => company.Status == "ACTIVE" && !context.OemCompanyContacts.Any(contact => contact.OemCompanyId == company.Id
                && contact.TransferRecipient && contact.Status == "ACTIVE" && contact.Email != null && contact.Email.Trim() != ""), ct));
        return new MailStatusResponse(
            configured,
            configured ? cfg.Host : null,
            configured ? cfg.Port : null,
            configured ? cfg.From.Trim() : null,
            notificationPolicy.GlobalEnabled,
            notificationPolicy.ToResponse(),
            new MailQueueCounts(counts.GetValueOrDefault(MailStatuses.Pending), counts.GetValueOrDefault(MailStatuses.Sending),
                counts.GetValueOrDefault(MailStatuses.Sent), counts.GetValueOrDefault(MailStatuses.Failed), counts.GetValueOrDefault(MailStatuses.Cancelled)),
            latestSentAt,
            latestFailure?.CreatedAt,
            missingCount,
            missing,
            recent,
            missingOemContacts,
            latestFailure);
    }

    private static readonly string[] BusinessLogActions =
        ["EMAIL_SENT", "EMAIL_FAILED", "EMAIL_RETRY", "EMAIL_SKIPPED_MISSING_EMAIL", "EMAIL_CANCELLED_STALE"];
    private static readonly string[] TestLogActions =
        ["EMAIL_TEST_STARTED", "EMAIL_TEST_SENT", "EMAIL_TEST_FAILED", "EMAIL_TEST_UNKNOWN", "EMAIL_TEST_DIAGNOSE"];

    /// <summary>
    /// Audit actions shown in a mail log. <paramref name="result"/> is <c>all</c>, <c>problem</c> (failed or retried),
    /// <c>sent</c>, <c>skipped</c> (missing address or cancelled) or <c>test</c>; SMTP tests and checks are shared by every scope.
    /// </summary>
    internal static string[] MailLogActions(string scope, string result)
    {
        if (scope is not ("collaboration" or "oem" or "all")) throw ApiException.BadRequest("邮件业务范围无效");
        var business = result switch
        {
            "all" => BusinessLogActions,
            "problem" => ["EMAIL_FAILED", "EMAIL_RETRY"],
            "sent" => ["EMAIL_SENT"],
            "skipped" => ["EMAIL_SKIPPED_MISSING_EMAIL", "EMAIL_CANCELLED_STALE"],
            "test" => [],
            _ => throw ApiException.BadRequest("邮件日志结果筛选无效"),
        };
        var tests = result is "all" or "test" ? TestLogActions : [];
        var prefixed = scope switch
        {
            "collaboration" => business,
            "oem" => business.Select(action => "OEM_" + action).ToArray(),
            _ => business.Concat(business.Select(action => "OEM_" + action)).ToArray(),
        };
        return tests.Concat(prefixed).ToArray();
    }

    public async Task<PageResponse<MailAuditEntry>> LogsAsync(string scope, string result, ulong page, ulong pageSize, CancellationToken ct)
    {
        var actions = MailLogActions(scope, result);
        var (actualPage, size, offset) = QueryValues.NormalizePage(page, pageSize);
        await using var conn = await db.OpenAsync(ct);
        await using var context = EfDb.Use(conn);
        var query = context.AuditLogs.Where(log => Enumerable.Contains(actions, log.Action));
        // Counting stops at the audit sentinel (shown as "10000+"), so raising the retention does not make
        // every page load count the whole mail history.
        var total = checked((ulong)await query.Take(SystemService.MaximumReportedAuditTotal).LongCountAsync(ct));
        var list = await ReadMailLogsAsync(context, query, offset, size, ct);
        return new(list, total, actualPage, size);
    }

    private static async Task<MailAuditEntry[]> ReadMailLogsAsync(YfDbContext context,
        IQueryable<Infrastructure.Entities.AuditLog> query, ulong offset, ulong size, CancellationToken ct)
    {
        var rows = await query
            .OrderByDescending(log => log.CreatedAt).ThenByDescending(log => log.Id)
            .Page(offset, size)
            .Select(log => new MailAuditRow
            {
                Id = log.Id,
                Action = log.Action,
                TargetType = log.TargetType,
                TargetId = log.TargetId,
                Detail = log.Detail,
                CreatedAt = log.CreatedAt,
            })
            .ToListAsync(ct);
        // Older audit rows stored a masked address; the outbox row (while retained) still has the full one.
        var outboxIds = rows
            .Select(x => x.TargetType == "email_outbox" && ulong.TryParse(x.TargetId, out var id) ? id : 0UL)
            .Where(id => id != 0).Distinct().ToArray();
        var recipients = outboxIds.Length == 0 ? new Dictionary<ulong, string>() : await context.EmailOutbox
            .Where(mail => outboxIds.Contains(mail.Id))
            .Select(mail => new { mail.Id, mail.RecipientEmail })
            .ToDictionaryAsync(mail => mail.Id, mail => mail.RecipientEmail, ct);
        return rows.Select(x => new MailAuditEntry(x.Id, x.Action, x.TargetType, x.TargetId,
            SafeDetail(x.Detail, x.TargetType == "email_outbox" && ulong.TryParse(x.TargetId, out var id)
                && recipients.TryGetValue(id, out var recipient) ? recipient : null), x.CreatedAt)).ToArray();
    }

    private static IReadOnlyDictionary<string, object?> SafeDetail(string? detail, string? outboxRecipient = null)
    {
        var output = new Dictionary<string, object?>();
        if (detail is null) return output;
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(detail); }
        catch (JsonException) { return output; }
        using (parsed)
        {
            if (parsed.RootElement.ValueKind != JsonValueKind.Object) return output;
            foreach (var property in parsed.RootElement.EnumerateObject())
            {
                if (new[] { "eventType", "status", "reason", "employeeNo", "realName", "retryCount", "userId", "failedStep", "diagnosis", "nextAttemptAt", "reconnects" }.Contains(property.Name)) output[property.Name] = property.Value.Clone();
                if (property.Value.ValueKind == JsonValueKind.String && property.Name == "recipient") output[property.Name] = outboxRecipient ?? property.Value.GetString();
                if (property.Value.ValueKind == JsonValueKind.String && property.Name == "error") output[property.Name] = SanitizeError(property.Value.GetString()!);
            }
        }
        return output;
    }

    internal const int PurgeBatchSize = 1000;

    /// <summary>
    /// Deletes finished (sent, failed or cancelled) outbox rows older than <see cref="AppOptions.MailRetentionDays"/>.
    /// Pending rows are never touched. Small id batches keep each delete short.
    /// </summary>
    public async Task<long> PurgeFinishedAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        DateTime cutoff;
        await using (var clock = EfDb.Use(conn))
            cutoff = (await DbClock.UtcNowAsync(clock, ct, 0)).AddDays(-options.MailRetentionDays);
        long deleted = 0;
        while (true)
        {
            await using var context = EfDb.Use(conn);
            var ids = await context.EmailOutbox
                .Where(mail => (mail.Status == MailStatuses.Sent || mail.Status == MailStatuses.Failed || mail.Status == MailStatuses.Cancelled)
                    && mail.CreatedAt < cutoff)
                .OrderBy(mail => mail.Id).Select(mail => mail.Id).Take(PurgeBatchSize).ToArrayAsync(ct);
            if (ids.Length == 0) break;
            deleted += await context.EmailOutbox.Where(mail => Enumerable.Contains(ids, mail.Id)).ExecuteDeleteAsync(ct);
            if (ids.Length < PurgeBatchSize) break;
        }
        if (deleted > 0) logger.LogInformation("Purged {Count} finished outbox rows older than {Days} days.", deleted, options.MailRetentionDays);
        return deleted;
    }

    internal const int BatchSize = 10;
    internal const int MaximumSendAttempts = 3;
    internal const string InterruptedSendError = "发送过程多次中断，结果未知，已停止重试以免重复发送";

    /// <summary>Delivers up to <see cref="BatchSize"/> due messages and returns how many were picked up.</summary>
    public async Task<int> FlushAsync(CancellationToken ct)
    {
        ResolvedSmtpSettings resolved;
        EmailNotificationPolicy policy;
        MailRow[] pending;
        await using (var conn = await db.OpenAsync(ct))
        {
            policy = await EmailNotificationPolicy.LoadAsync(conn, null, ct);
            if (!policy.GlobalEnabled)
            {
                await CancelPendingAsync(conn, null, EmailNotificationPolicy.DisabledReason,
                    EmailNotificationPolicy.DisabledAuditReason, collaborationOnly: true, ct: ct);
                if (policies.Length == 0) return 0;
            }
            // Expiry runs whether or not SMTP is configured: a queue that can never be sent must not
            // deliver days-old notifications the moment somebody configures SMTP.
            await CancelExpiredPendingAsync(conn, ct);
            resolved = await settings.ResolveAsync(conn, null, ct);
            if (!resolved.Configured) return 0;
            if (BreakerOpen(resolved.Options)) return 0;
            await using var context = EfDb.Use(conn);
            var now = await DatabaseUtcNowAsync(context, ct);
            pending = await (
                from mail in context.EmailOutbox
                join recipient in context.Users on mail.RecipientUserId equals (ulong?)recipient.Id into recipients
                from recipient in recipients.DefaultIfEmpty()
                where mail.EventType != "STORAGE_WARNING"
                      && mail.SentAt == null
                      && ((mail.Status == MailStatuses.Pending
                           && (mail.NextAttemptAt == null || mail.NextAttemptAt <= now))
                          || (mail.Status == MailStatuses.Sending && mail.NextAttemptAt <= now))
                orderby mail.Id
                select new MailRow
                {
                    Id = mail.Id,
                    EventType = mail.EventType,
                    ProjectId = mail.ProjectId,
                    DedupeKey = mail.DedupeKey,
                    RecipientUserId = mail.RecipientUserId,
                    RecipientUserType = recipient == null ? null : recipient.UserType,
                    RecipientEmail = mail.RecipientEmail,
                    Subject = mail.Subject,
                    Body = mail.Body,
                    Status = mail.Status,
                    RetryCount = mail.RetryCount,
                    NextAttemptAt = mail.NextAttemptAt,
                    RecipientRealm = mail.RecipientRealm,
                    RecipientAccountId = mail.RecipientAccountId,
                    OemTransferId = mail.OemTransferId,
                    CopyOnly = mail.CopyOnly,
                }).Take(BatchSize).ToArrayAsync(ct);
            pending = await WithMessageMatesAsync(context, pending, now, ct);
        }
        // One SMTP connection (connect + authenticate) serves the whole batch instead of every message.
        var batch = smtp.OpenBatch();
        var unavailable = false;
        try
        {
            // Rows of one event with the same text are one message: its To recipients and Cc are sent together.
            foreach (var related in pending.GroupBy(MessageKey).Select(group => group.ToArray()))
            {
                var claimed = new List<(MailRow Mail, DateTime Lease)>();
                foreach (var mail in related)
                    if (await ClaimAsync(mail, ct) is { } lease) claimed.Add((mail, lease));
                var messages = claimed.GroupBy(item => (item.Mail.Subject, item.Mail.Body)).Select(group => group.ToArray()).ToArray();
                for (var index = 0; index < messages.Length; index++)
                {
                    // Connection, authentication, TLS, timeout and sender failures affect every message:
                    // stop the batch instead of burning each message's retry budget on the same outage.
                    if (await SendClaimedAsync(batch, resolved, messages[index], ct) != DeliveryOutcome.ServiceUnavailable) continue;
                    unavailable = true;
                    foreach (var unsent in messages.Skip(index + 1).SelectMany(group => group))
                        await ReleaseAsync(unsent.Mail, unsent.Lease, ct);
                    break;
                }
                if (unavailable) break;
            }
        }
        finally
        {
            var closed = await batch.CloseAsync();
            if (closed.DisconnectFailureType is not null)
                logger.LogWarning("SMTP batch connection cleanup failed ({ErrorType}); accepted messages stay sent.",
                    closed.DisconnectFailureType);
        }
        return unavailable ? 0 : pending.Length;
    }

    private const int MaximumMessageMates = 100;

    /// <summary>Rows that go in one message share the event, its project or transfer, the subject and the kind of links.</summary>
    /// Mail that belongs to neither a project nor a transfer (account notices and the like) is never merged.
    private static (string, ulong?, ulong?, string, bool, ulong?) MessageKey(MailRow mail) => (mail.EventType, mail.ProjectId, mail.OemTransferId, mail.Subject,
        MailLinks.IsInternalStaff(mail.RecipientUserType, mail.RecipientRealm, mail.OemTransferId),
        mail.ProjectId is null && mail.OemTransferId is null ? mail.Id : null);

    /// <summary>
    /// A flush takes the oldest due rows; the other recipients of the same messages are added even beyond the batch size,
    /// so a message is not split between two flushes.
    /// </summary>
    private static async Task<MailRow[]> WithMessageMatesAsync(YfDbContext context, MailRow[] pending, DateTime now, CancellationToken ct)
    {
        var projectIds = pending.Where(mail => mail.ProjectId is not null).Select(mail => mail.ProjectId!.Value).Distinct().ToArray();
        var transferIds = pending.Where(mail => mail.OemTransferId is not null).Select(mail => mail.OemTransferId!.Value).Distinct().ToArray();
        if (pending.Length == 0 || projectIds.Length + transferIds.Length == 0) return pending;
        var have = pending.Select(mail => mail.Id).ToHashSet();
        var keys = pending.Select(MessageKey).ToHashSet();
        var candidates = await (
            from mail in context.EmailOutbox
            join recipient in context.Users on mail.RecipientUserId equals (ulong?)recipient.Id into recipients
            from recipient in recipients.DefaultIfEmpty()
            where mail.EventType != "STORAGE_WARNING"
                  && mail.SentAt == null
                  && ((mail.ProjectId != null && Enumerable.Contains(projectIds, mail.ProjectId.Value))
                      || (mail.OemTransferId != null && Enumerable.Contains(transferIds, mail.OemTransferId.Value)))
                  && ((mail.Status == MailStatuses.Pending && (mail.NextAttemptAt == null || mail.NextAttemptAt <= now))
                      || (mail.Status == MailStatuses.Sending && mail.NextAttemptAt <= now))
            orderby mail.Id
            select new MailRow
            {
                Id = mail.Id,
                EventType = mail.EventType,
                ProjectId = mail.ProjectId,
                DedupeKey = mail.DedupeKey,
                RecipientUserId = mail.RecipientUserId,
                RecipientUserType = recipient == null ? null : recipient.UserType,
                RecipientEmail = mail.RecipientEmail,
                Subject = mail.Subject,
                Body = mail.Body,
                Status = mail.Status,
                RetryCount = mail.RetryCount,
                NextAttemptAt = mail.NextAttemptAt,
                RecipientRealm = mail.RecipientRealm,
                RecipientAccountId = mail.RecipientAccountId,
                OemTransferId = mail.OemTransferId,
                CopyOnly = mail.CopyOnly,
            }).Take(MaximumMessageMates + pending.Length).ToArrayAsync(ct);
        return pending.Concat(candidates.Where(mail => !have.Contains(mail.Id) && keys.Contains(MessageKey(mail)))).ToArray();
    }

    private enum DeliveryOutcome { Skipped, Completed, ServiceUnavailable }

    /// <summary>
    /// Takes the durable lease on one outbox row and re-checks it (merged text, recipient, policy). Returns the lease, or
    /// null when the row is not sent now (claimed elsewhere, cancelled or abandoned).
    /// </summary>
    private async Task<DateTime?> ClaimAsync(MailRow mail, CancellationToken ct)
    {
        DateTime lease;
        await using (var claimConnection = await db.OpenAsync(ct))
        {
            await using var claimTransaction = await AppDb.BeginTransactionAsync(claimConnection, ct);
            await using var claimContext = EfDb.Use(claimConnection, claimTransaction);
            var claimNow = await DatabaseUtcNowAsync(claimContext, ct);
            lease = claimNow.AddMinutes(10);
            var claimQuery = claimContext.EmailOutbox.Where(item =>
                item.Id == mail.Id
                && item.SentAt == null
                && item.Status == mail.Status
                && item.RetryCount == mail.RetryCount
                && (mail.NextAttemptAt == null
                    ? item.NextAttemptAt == null
                    : item.NextAttemptAt == mail.NextAttemptAt)
                && (item.NextAttemptAt == null || item.NextAttemptAt <= claimNow));
            // A SENDING row whose lease ran out was interrupted mid-send: the server may already have accepted it.
            // Each such re-claim counts as an attempt, so a crash loop cannot resend the same message forever.
            var interrupted = mail.Status == MailStatuses.Sending;
            if (interrupted && mail.RetryCount + 1 >= MaximumSendAttempts)
            {
                var abandoned = await claimQuery.ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, MailStatuses.Failed)
                    .SetProperty(item => item.RetryCount, item => item.RetryCount + 1)
                    .SetProperty(item => item.LastError, InterruptedSendError)
                    .SetProperty(item => item.NextAttemptAt, (DateTime?)null), ct);
                if (abandoned == 1)
                    await audit.WriteAsync(claimConnection, claimTransaction, null, AuditAction(mail.EventType, "EMAIL_FAILED"),
                        "email_outbox", mail.Id, new { eventType = mail.EventType, recipient = mail.RecipientEmail,
                            status = MailStatuses.Failed, retryCount = mail.RetryCount + 1, error = InterruptedSendError }, null, ct);
                await claimTransaction.CommitAsync(ct);
                return null;
            }
            var claimed = await claimQuery.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MailStatuses.Sending)
                .SetProperty(item => item.RetryCount, item => interrupted ? item.RetryCount + 1 : item.RetryCount)
                .SetProperty(item => item.DedupeKey,
                    item => item.EventType == CoalescedFileEvent || item.EventType == CoalescedMessageEvent ? null : item.DedupeKey)
                .SetProperty(item => item.NextAttemptAt, lease), ct);
            if (claimed != 1) return null;
            if (interrupted) mail.RetryCount++;
            var claimedMail = await claimContext.EmailOutbox.AsNoTracking()
                .Where(item => item.Id == mail.Id && item.Status == MailStatuses.Sending && item.NextAttemptAt == lease)
                .Select(item => new
                {
                    item.RecipientEmail,
                    item.Subject,
                    item.Body,
                    item.CopyOnly,
                })
                .SingleAsync(ct);
            // Enqueue and claim serialize on the outbox row. Reload after claiming so a file or
            // message appended immediately before this claim is included in this send.
            mail.RecipientEmail = claimedMail.RecipientEmail;
            mail.Subject = claimedMail.Subject;
            mail.Body = claimedMail.Body;
            mail.CopyOnly = claimedMail.CopyOnly;
            var owner = PolicyFor(mail.EventType);
            if (owner is not null)
            {
                if (!await AuthorizeExternalAsync(
                        owner, mail, lease, claimConnection, claimTransaction, claimContext, ct))
                {
                    await claimTransaction.CommitAsync(ct);
                    return null;
                }
            }
            else
            {
                var currentPolicy = await EmailNotificationPolicy.LoadAsync(claimConnection, claimTransaction, ct);
                var currentRecipient = mail.RecipientUserId is { } recipientId
                    ? await claimContext.Users
                        .Where(user => user.Id == recipientId && user.Status == AccountStatuses.Active)
                        .Select(user => new CurrentRecipient
                        {
                            UserType = user.UserType,
                            Email = user.Email,
                            // Supplier mail may go to an active contact of the account's supplier instead.
                            ContactAddress = user.UserType == UserTypes.Supplier && claimContext.SupplierContacts.Any(contact =>
                                contact.SupplierId == user.SupplierId && contact.Status == AccountStatuses.Active
                                && contact.Email == mail.RecipientEmail),
                        })
                        .SingleOrDefaultAsync(ct)
                    : null;
                var currentRecipientType = currentRecipient?.UserType ?? mail.RecipientUserType;
                var recipientAddressValid = mail.RecipientUserId is null
                    ? MailboxAddress.TryParse(mail.RecipientEmail, out _)
                    : currentRecipient is not null
                      && (currentRecipient.UserType == UserTypes.Supplier
                          ? currentRecipient.ContactAddress && MailboxAddress.TryParse(mail.RecipientEmail, out _)
                          : !string.IsNullOrWhiteSpace(currentRecipient.Email)
                            && string.Equals(currentRecipient.Email.Trim(), mail.RecipientEmail.Trim(), StringComparison.OrdinalIgnoreCase)
                            && MailboxAddress.TryParse(currentRecipient.Email, out _));
                var notificationAllowed = currentPolicy.Allows(mail.EventType, currentRecipientType);
                // Acceptance submission mail predates the single-gate flow; any row left in flight is stale.
                var retiredEvent = mail.EventType == RetiredAcceptanceEvent;
                var recipientAuthorized = !retiredEvent && notificationAllowed && recipientAddressValid && (mail.ProjectId is null || mail.RecipientUserId is null
                    ? mail.ProjectId is null && mail.RecipientUserId is null
                    : await ProjectNotificationService.IsCurrentProjectRecipientAsync(
                        claimConnection,
                        claimTransaction,
                        mail.ProjectId.Value,
                        mail.RecipientUserId.Value,
                        ct));
                if (!recipientAuthorized)
                {
                    var policyDisabled = !notificationAllowed;
                    var reason = retiredEvent
                        ? "验收流程已退役，通知已取消"
                        : policyDisabled
                        ? EmailNotificationPolicy.DisabledReason
                        : !recipientAddressValid
                            ? "收件账号或地址已失效"
                            : ProjectNotificationService.StaleProjectMailReason;
                    var cancelled = await claimContext.EmailOutbox.Where(item =>
                            item.Id == mail.Id
                            && item.Status == MailStatuses.Sending
                            && item.NextAttemptAt == lease)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(item => item.Status, MailStatuses.Cancelled)
                            .SetProperty(item => item.DedupeKey,
                                item => item.EventType == CoalescedFileEvent || item.EventType == CoalescedMessageEvent ? null : item.DedupeKey)
                            .SetProperty(item => item.NextAttemptAt, (DateTime?)null)
                            .SetProperty(item => item.LastError, reason), ct);
                    if (cancelled == 1)
                    {
                        await audit.WriteAsync(
                            claimConnection,
                            claimTransaction,
                            null,
                            "EMAIL_CANCELLED_STALE",
                            "email_outbox",
                            mail.Id,
                            new
                            {
                                eventType = mail.EventType,
                                status = MailStatuses.Cancelled,
                                reason = retiredEvent
                                    ? "PROJECT_ACCEPTANCE_RETIRED"
                                    : policyDisabled
                                    ? EmailNotificationPolicy.DisabledAuditReason
                                    : !recipientAddressValid
                                    ? "RECIPIENT_ADDRESS_STALE"
                                    : "PROJECT_RECIPIENT_UNAUTHORIZED",
                            },
                            null,
                            ct);
                    }
                    await claimTransaction.CommitAsync(ct);
                    return null;
                }
            }
            await claimTransaction.CommitAsync(ct);
        }
        return lease;
    }

    /// <summary>
    /// Sends the claimed rows of one message: rows with the same event and text go out as ONE message, the To rows as its
    /// recipients and the copy-only rows as its Cc. Every row then gets its own outcome, retry budget and audit entry.
    /// </summary>
    private async Task<DeliveryOutcome> SendClaimedAsync(
        ISmtpBatch batch, ResolvedSmtpSettings resolved, IReadOnlyList<(MailRow Mail, DateTime Lease)> group, CancellationToken ct)
    {
        var lead = group[0].Mail;
        // A message needs an addressee: when every To row dropped out, the copies are addressed instead.
        var toRows = group.Where(item => !item.Mail.CopyOnly).ToArray();
        var addressees = toRows.Length > 0 ? toRows : group.ToArray();
        var copies = toRows.Length > 0 ? group.Where(item => item.Mail.CopyOnly).ToArray() : [];
        // SMTP may take a minute. The durable lease protects these messages;
        // no pooled database connection is needed while waiting on the network.
        Exception? failure = null;
        IReadOnlyList<SmtpRejectedRecipient> rejected = [];
        var reconnects = 0;
        try
        {
            var envelope = new SmtpEnvelope(addressees[0].Mail.RecipientEmail, lead.Subject, MailLinks.ForRecipient(lead.Body, options,
                MailLinks.IsInternalStaff(lead.RecipientUserType, lead.RecipientRealm, lead.OemTransferId)),
                addressees.Skip(1).Select(item => item.Mail.RecipientEmail).ToArray(),
                copies.Select(item => item.Mail.RecipientEmail).ToArray());
            SmtpDeliveryResult delivery;
            while (true)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    delivery = await batch.SendAsync(resolved.Options, envelope, timeout.Token);
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && reconnects < ConnectRetryDelays.Length
                                           && IsFastConnectFailure(ex))
                {
                    var wait = ConnectRetryDelays[reconnects++];
                    logger.LogWarning(
                        "SMTP connection for outbox {OutboxId} failed ({Diagnostic}); reconnecting in {Delay} (attempt {Attempt}/{Maximum}).",
                        lead.Id, SmtpStage.Describe(ex), wait, reconnects, ConnectRetryDelays.Length);
                    await Task.Delay(wait, ct);
                }
            }
            if (reconnects > 0)
                logger.LogInformation("SMTP message {OutboxId} was delivered after {Reconnects} reconnect(s).", lead.Id, reconnects);
            if (delivery.DisconnectFailureType is not null)
                logger.LogWarning("SMTP message {OutboxId} was accepted, but connection cleanup failed ({ErrorType}).",
                    lead.Id, delivery.DisconnectFailureType);
            rejected = delivery.Rejected ?? [];
            ResetBreaker();
            foreach (var (mail, _) in group) ForgetUnavailable(mail.Id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            failure = ex;
        }

        string? failedStep = null;
        string? diagnosis = null;
        string? safeError = null;
        var kind = SmtpFailureKind.Transient;
        if (failure is not null)
        {
            safeError = failure is OperationCanceledException ? "SMTP 连接超时" : SanitizeError(failure.Message);
            failedStep = SmtpStage.Of(failure);
            diagnosis = DeliveryDiagnosis(failure, failedStep);
            kind = ClassifyFailure(failure);
            logger.LogWarning(
                "SMTP delivery for outbox {OutboxId} failed ({ErrorType}, {FailureKind}, {SafeError}); sanitized stack: {SanitizedStack}",
                lead.Id, failure.GetType().Name, kind, safeError, SanitizedExceptionTrace(failure));
        }

        TimeSpan? tripped = null; // the breaker opens once per failed message, not once per recipient
        var outcome = DeliveryOutcome.Completed;
        foreach (var (mail, lease) in group)
        {
            string status = MailStatuses.Sent;
            string? error = null;
            var retries = mail.RetryCount;
            TimeSpan? retryDelay = null;
            string? auditReason = null;
            var refusal = rejected.FirstOrDefault(item => string.Equals(item.Address, mail.RecipientEmail, StringComparison.OrdinalIgnoreCase));
            if (failure is null && refusal is not null)
            {
                // The server took the message for the others but refused this address.
                retries++;
                error = "收件地址被邮件服务器拒收";
                var terminal = refusal.Permanent || retries >= MaximumSendAttempts;
                status = terminal ? MailStatuses.Failed : MailStatuses.Pending;
                if (!terminal) retryDelay = TimeSpan.FromSeconds(30 * (1 << Math.Clamp(retries - 1, 0, 6)));
            }
            else if (failure is not null)
            {
                error = safeError;
                if (kind == SmtpFailureKind.ServiceUnavailable)
                {
                    var streak = RecordUnavailableFailure(mail.Id);
                    if (streak.Poisoned)
                    {
                        // SMTP worked for other messages in between, so this one keeps breaking the connection.
                        // Count it against its retries and stop, instead of letting it hold the queue head forever.
                        retries++;
                        status = MailStatuses.Failed;
                        error = PoisonedSendError;
                        auditReason = PoisonedAuditReason;
                        ForgetUnavailable(mail.Id);
                    }
                    else
                    {
                        // Not this message's fault (as far as we can tell): keep its retry budget and wait for the circuit breaker.
                        outcome = DeliveryOutcome.ServiceUnavailable;
                        auditReason = SmtpUnavailableAuditReason;
                        status = MailStatuses.Pending;
                        tripped ??= TripBreaker(resolved.Options);
                        retryDelay = tripped;
                        // A message that already failed this way is retried after the breaker closes and the messages
                        // behind it have had their turn, so they can show whether SMTP itself works.
                        if (streak.Repeated) retryDelay += BreakerInitialDelay;
                    }
                }
                else
                {
                    retries++;
                    var terminal = retries >= MaximumSendAttempts || kind == SmtpFailureKind.PermanentForMessage;
                    status = terminal ? MailStatuses.Failed : MailStatuses.Pending;
                    if (!terminal) retryDelay = TimeSpan.FromSeconds(30 * (1 << Math.Clamp(retries - 1, 0, 6)));
                }
            }
            await CompleteAsync(mail, lease, status, error, retries, retryDelay, auditReason, failedStep, diagnosis, reconnects, group.Count, ct);
        }
        return outcome;
    }

    /// <summary>Writes one row's outcome and audit entry.</summary>
    private async Task CompleteAsync(
        MailRow mail, DateTime lease, string status, string? error, int retries, TimeSpan? retryDelay,
        string? auditReason, string? failedStep, string? diagnosis, int reconnects, int messageSize, CancellationToken ct)
    {
        // Once SendAsync has returned, the SMTP server accepted the message. Persist that
        // outcome during a short window independent of host shutdown; a QUIT failure must
        // not turn a known delivery into a retry and send a duplicate message.
        using var completion = status == MailStatuses.Sent ? new CancellationTokenSource(TimeSpan.FromSeconds(15)) : null;
        var completionToken = completion?.Token ?? ct;
        await using var conn = await db.OpenAsync(completionToken);
        await using var tx = await AppDb.BeginTransactionAsync(conn, completionToken);
        await using var context = EfDb.Use(conn, tx);
        var completionNow = await DatabaseUtcNowAsync(context, completionToken);
        var nextAttemptAt = retryDelay is { } delay ? completionNow.Add(delay) : (DateTime?)null;
        var completionQuery = context.EmailOutbox.Where(item =>
            item.Id == mail.Id
            && item.Status == MailStatuses.Sending
            && item.NextAttemptAt == lease);
        var changed = status == MailStatuses.Sent
            ? await completionQuery.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, status)
                .SetProperty(item => item.RetryCount, retries)
                .SetProperty(item => item.LastError, error)
                .SetProperty(item => item.NextAttemptAt, (DateTime?)null)
                .SetProperty(item => item.SentAt, completionNow), completionToken)
            : await completionQuery.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, status)
                .SetProperty(item => item.RetryCount, retries)
                .SetProperty(item => item.LastError, error)
                .SetProperty(item => item.NextAttemptAt, nextAttemptAt), completionToken);
        if (changed == 1)
        {
            var action = AuditAction(mail.EventType,
                status == MailStatuses.Sent ? "EMAIL_SENT" : status == MailStatuses.Failed ? "EMAIL_FAILED" : "EMAIL_RETRY");
            var detail = new Dictionary<string, object?>
            {
                ["eventType"] = mail.EventType,
                ["recipient"] = mail.RecipientEmail,
                ["status"] = status,
                ["retryCount"] = retries,
                ["error"] = error,
            };
            if (messageSize > 1) detail["sharedMessageRecipients"] = messageSize;
            if (mail.CopyOnly) detail["copy"] = true;
            if (auditReason is not null) detail["reason"] = auditReason;
            if (failedStep is not null) detail["failedStep"] = failedStep;
            if (diagnosis is not null) detail["diagnosis"] = diagnosis;
            if (reconnects > 0) detail["reconnects"] = reconnects;
            if (status == MailStatuses.Pending && nextAttemptAt is { } next)
                detail["nextAttemptAt"] = DateTime.SpecifyKind(next, DateTimeKind.Utc);
            await audit.WriteAsync(conn, tx, null, action, "email_outbox", mail.Id, detail, null, completionToken);
        }
        await tx.CommitAsync(completionToken);
    }

    /// <summary>Gives a claimed row back to the queue unsent (the flush stopped before reaching it).</summary>
    private async Task ReleaseAsync(MailRow mail, DateTime lease, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var context = EfDb.Use(conn);
        var now = await DatabaseUtcNowAsync(context, ct);
        await context.EmailOutbox.Where(item => item.Id == mail.Id && item.Status == MailStatuses.Sending && item.NextAttemptAt == lease)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MailStatuses.Pending)
                .SetProperty(item => item.NextAttemptAt, now), ct);
    }

    private const string CoalescedFileEvent = "FILE_UPLOADED";
    private const string CoalescedMessageEvent = "MESSAGE_CREATED";
    private const string RetiredAcceptanceEvent = "PROJECT_SUBMITTED";

    internal enum SmtpFailureKind
    {
        /// <summary>Retry this message later (4xx, unknown errors); consumes one of its retries.</summary>
        Transient,
        /// <summary>This message can never be delivered (5xx for the recipient or the content, invalid recipient).</summary>
        PermanentForMessage,
        /// <summary>SMTP itself is unusable (connect, TLS, authentication, timeout, sender rejected).</summary>
        ServiceUnavailable,
    }

    internal static SmtpFailureKind ClassifyFailure(Exception error) => error switch
    {
        SmtpSenderAddressException => SmtpFailureKind.ServiceUnavailable,
        FormatException => SmtpFailureKind.PermanentForMessage,
        SmtpCommandException { ErrorCode: SmtpErrorCode.SenderNotAccepted or SmtpErrorCode.UnexpectedStatusCode }
            => SmtpFailureKind.ServiceUnavailable,
        SmtpCommandException command when (int)command.StatusCode >= 500 => SmtpFailureKind.PermanentForMessage,
        SmtpCommandException => SmtpFailureKind.Transient,
        MailKit.Security.AuthenticationException
            or SslHandshakeException
            or System.Security.Authentication.AuthenticationException
            or SmtpProtocolException
            or MailKit.ServiceNotConnectedException
            or MailKit.ServiceNotAuthenticatedException
            or SocketException
            or IOException
            or TimeoutException
            or OperationCanceledException => SmtpFailureKind.ServiceUnavailable,
        _ => SmtpFailureKind.Transient,
    };

    /// <summary>
    /// A connect/TLS failure that came back quickly (reset, refused, handshake error) and is worth an immediate
    /// reconnect. Timeouts are excluded: they already used the whole attempt budget. Login and send failures are
    /// excluded: a rejected login does not heal in seconds, and a send failure might follow partial delivery.
    /// </summary>
    internal static bool IsFastConnectFailure(Exception error)
    {
        if (SmtpStage.Of(error) != SmtpStage.Connect || ClassifyFailure(error) != SmtpFailureKind.ServiceUnavailable) return false;
        for (var current = error; current is not null; current = current.InnerException)
            if (current is OperationCanceledException or TimeoutException) return false;
        return true;
    }

    /// <summary>
    /// Administrator's "retry now": closes the breaker and makes every mail that is waiting because of an earlier
    /// failure due immediately, then wakes the worker. Untouched rows (e.g. a Robot notice inside its coalescing
    /// window) keep their schedule. Returns how many rows were brought forward.
    /// </summary>
    public async Task<MailRetryResponse> RetryNowAsync(CurrentUser actor, string? ip, CancellationToken ct)
    {
        int rescheduled;
        await using (var conn = await db.OpenAsync(ct))
        {
            await using var tx = await AppDb.BeginTransactionAsync(conn, ct);
            actor = await AccessService.LockActorAsync(conn, tx, actor, ct);
            AccessService.RequireInternal(actor);
            await AccessService.RequirePermissionAsync(conn, tx, actor, "mail:manage", ct);
            await AccessService.RequirePermissionAsync(conn, tx, actor, "mail:retry", ct);
            rescheduled = await BringWaitingMailForwardAsync(conn, tx, ct);
            await audit.WriteAsync(conn, tx, actor.Id, RetryNowAuditAction, "email_outbox", null,
                new { rescheduled, breakerDelaySeconds = (int)CurrentBreakerDelay.TotalSeconds }, ip, ct);
            await tx.CommitAsync(ct);
        }
        logger.LogInformation("Mail delivery retry requested by user {UserId}; {Count} waiting message(s) are due now.", actor.Id, rescheduled);
        ResumeDelivery();
        return new MailRetryResponse(rescheduled);
    }

    /// <summary>Makes PENDING mail that is waiting after a failed attempt due now; returns the row count.</summary>
    internal static async Task<int> BringWaitingMailForwardAsync(MySqlConnection conn, MySqlTransaction tx, CancellationToken ct)
    {
        await using var context = EfDb.Use(conn, tx);
        var now = await DatabaseUtcNowAsync(context, ct);
        return await context.EmailOutbox.Where(item =>
                item.Status == MailStatuses.Pending
                && item.SentAt == null
                && item.LastError != null
                && item.NextAttemptAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.NextAttemptAt, now), ct);
    }

    /// <summary>Closes the circuit breaker and wakes the worker.</summary>
    internal void ResumeDelivery()
    {
        // Not ResetBreaker(): a manual retry is not proof that SMTP works, so it must not advance the success
        // epoch that the per-message poison detection relies on.
        lock (breakerGate)
        {
            breakerDelay = TimeSpan.Zero;
            breakerOpenUntil = DateTimeOffset.MinValue;
        }
        Wake();
    }

    /// <summary>Lets the worker run a flush now instead of at its next tick.</summary>
    internal void Wake()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { /* a wake-up is already pending */ }
    }

    internal Task<bool> WaitForWakeAsync(TimeSpan timeout, CancellationToken ct) => wake.WaitAsync(timeout, ct);

    /// <summary>The current circuit-breaker pause (zero while SMTP is healthy).</summary>
    internal TimeSpan CurrentBreakerDelay
    {
        get { lock (breakerGate) return breakerDelay; }
    }

    private bool BreakerOpen(SmtpOptions smtpOptions)
    {
        var key = SettingsKey(smtpOptions);
        lock (breakerGate)
        {
            if (breakerSettingsKey != key)
            {
                // Changed SMTP settings deserve an immediate attempt.
                breakerDelay = TimeSpan.Zero;
                breakerOpenUntil = DateTimeOffset.MinValue;
                breakerSettingsKey = key;
                return false;
            }
            return time.GetUtcNow() < breakerOpenUntil;
        }
    }

    private TimeSpan TripBreaker(SmtpOptions smtpOptions)
    {
        var key = SettingsKey(smtpOptions);
        TimeSpan delay;
        lock (breakerGate)
        {
            if (breakerSettingsKey != key) breakerDelay = TimeSpan.Zero;
            breakerSettingsKey = key;
            breakerDelay = breakerDelay == TimeSpan.Zero ? BreakerInitialDelay
                : breakerDelay * 2 < BreakerMaximumDelay ? breakerDelay * 2 : BreakerMaximumDelay;
            breakerOpenUntil = time.GetUtcNow() + breakerDelay;
            delay = breakerDelay;
        }
        logger.LogWarning("SMTP unavailable; mail delivery paused for {Delay}.", delay);
        return delay;
    }

    private void ResetBreaker()
    {
        lock (breakerGate)
        {
            breakerDelay = TimeSpan.Zero;
            breakerOpenUntil = DateTimeOffset.MinValue;
            successEpoch++;
        }
    }

    private readonly record struct UnavailableStreak(int Count, long SuccessEpoch);

    /// <summary>
    /// Counts an unavailable-type failure (connection dropped, timeout, ...) against one message. Such failures
    /// normally spare the message's retries and trip the breaker, but a message that itself kills the connection
    /// is always the first due row and would keep the whole queue paused until it expires. A failure only adds to
    /// the run when another message was delivered since this message's previous failure (SMTP demonstrably works);
    /// during a real outage nothing is delivered, so no message is blamed for it.
    /// </summary>
    private (bool Poisoned, bool Repeated) RecordUnavailableFailure(ulong mailId)
    {
        lock (breakerGate)
        {
            if (unavailableStreaks.Count >= MaximumTrackedUnavailableMails) unavailableStreaks.Clear();
            var repeated = unavailableStreaks.TryGetValue(mailId, out var previous);
            var count = !repeated ? 1 : previous.SuccessEpoch != successEpoch ? previous.Count + 1 : previous.Count;
            unavailableStreaks[mailId] = new(count, successEpoch);
            return (count >= PoisonUnavailableAttempts, repeated);
        }
    }

    private void ForgetUnavailable(ulong mailId)
    {
        lock (breakerGate) unavailableStreaks.Remove(mailId);
    }

    private static string SettingsKey(SmtpOptions value) => string.Join('\n',
        value.Host, value.Port, value.Security, value.Username, value.From,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Password ?? ""))));

    internal const int CancellationBatchSize = 1000;

    /// <summary>
    /// Cancels PENDING rows older than <see cref="AppOptions.MailPendingTtlDays"/>. A cheap indexed probe
    /// (idx_outbox_status_created) runs at most once per <see cref="ExpirySweepInterval"/>; rows are locked
    /// only when something has actually expired.
    /// </summary>
    private async Task CancelExpiredPendingAsync(MySqlConnection conn, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcTicks;
        var due = Interlocked.Read(ref nextExpirySweepTicks);
        if (now < due || Interlocked.CompareExchange(ref nextExpirySweepTicks, now + ExpirySweepInterval.Ticks, due) != due)
            return;
        DateTime cutoff;
        await using (var context = EfDb.Use(conn))
        {
            cutoff = (await DatabaseUtcNowAsync(context, ct)).AddDays(-options.MailPendingTtlDays);
            if (!await context.EmailOutbox.AnyAsync(mail => mail.Status == MailStatuses.Pending
                    && mail.CreatedAt < cutoff && mail.SentAt == null && mail.EventType != "STORAGE_WARNING", ct))
                return;
        }
        var cancelled = await CancelPendingAsync(
            conn, cutoff, ExpiredPendingReason, ExpiredPendingAuditReason, collaborationOnly: false, ct: ct);
        if (cancelled > 0)
            logger.LogWarning("Cancelled {Count} outbox rows still pending after {Days} days.", cancelled, options.MailPendingTtlDays);
    }

    /// <summary>Cancels PENDING rows (all of them, or those created before <paramref name="createdBefore"/>).</summary>
    private async Task<int> CancelPendingAsync(
        MySqlConnection conn,
        DateTime? createdBefore,
        string lastError,
        string auditReason,
        bool collaborationOnly,
        CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            await using var tx = await AppDb.BeginTransactionAsync(conn, ct);
            await using var select = conn.CreateCommand();
            select.Transaction = tx;
            var policyFilter = collaborationOnly
                ? string.Concat(policies.Select((_, index) =>
                    $" AND LEFT(event_type,CHAR_LENGTH(@policyPrefix{index}))<>@policyPrefix{index}"))
                : string.Empty;
            select.CommandText = $"""
                SELECT id,event_type
                FROM email_outbox
                WHERE event_type<>'STORAGE_WARNING' AND sent_at IS NULL AND status='PENDING'
                  AND (@cutoff IS NULL OR created_at<@cutoff)
                  {policyFilter}
                ORDER BY id
                LIMIT {CancellationBatchSize}
                FOR UPDATE
                """;
            select.Parameters.AddWithValue("@cutoff", createdBefore is { } cutoff ? cutoff : DBNull.Value);
            if (collaborationOnly)
            {
                for (var index = 0; index < policies.Length; index++)
                    select.Parameters.AddWithValue($"@policyPrefix{index}", policies[index].EventTypePrefix);
            }
            var rows = new List<DisabledMailRow>(CancellationBatchSize);
            await using (var reader = await select.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                    rows.Add(new DisabledMailRow { Id = reader.GetUInt64(0), EventType = reader.GetString(1) });
            }
            if (rows.Count == 0)
            {
                await tx.CommitAsync(ct);
                break;
            }

            await using var itemContext = EfDb.Use(conn, tx);
            var ids = rows.Select(row => row.Id).ToArray();
            var changed = await itemContext.EmailOutbox.Where(mail =>
                    Enumerable.Contains(ids, mail.Id)
                    && mail.SentAt == null
                    && mail.Status == MailStatuses.Pending)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(mail => mail.Status, MailStatuses.Cancelled)
                    .SetProperty(mail => mail.DedupeKey,
                        mail => mail.EventType == CoalescedFileEvent || mail.EventType == CoalescedMessageEvent ? null : mail.DedupeKey)
                    .SetProperty(mail => mail.NextAttemptAt, (DateTime?)null)
                    .SetProperty(mail => mail.LastError, lastError), ct);
            if (changed != rows.Count)
                throw new InvalidOperationException("待发送邮件批量取消数量不一致");
            await audit.WriteBatchAsync(conn, tx, null,
                rows.Select(row => new AuditWrite(
                    AuditAction(row.EventType, "EMAIL_CANCELLED_STALE"),
                    "email_outbox",
                    row.Id,
                    new { eventType = row.EventType, status = MailStatuses.Cancelled, reason = auditReason }))
                    .ToArray(),
                null,
                ct);
            await tx.CommitAsync(ct);
            total += rows.Count;
            if (rows.Count < CancellationBatchSize) break;
        }
        return total;
    }

    /// <summary>Re-validates externally owned mail after it has been leased and before SMTP sees it.</summary>
    private async Task<bool> AuthorizeExternalAsync(
        IOutboxRecipientPolicy owner,
        MailRow mail,
        DateTime lease,
        MySqlConnection conn,
        MySqlTransaction tx,
        YfDbContext context,
        CancellationToken ct)
    {
        var decision = await owner.EvaluateAsync(conn, tx, new OutboxMailInfo(
            mail.Id,
            mail.EventType,
            mail.DedupeKey,
            mail.RecipientUserId,
            mail.RecipientEmail,
            mail.RecipientRealm,
            mail.RecipientAccountId,
            mail.OemTransferId), ct);
        if (decision.Allowed) return true;

        var cancelled = await context.EmailOutbox.Where(item =>
                item.Id == mail.Id
                && item.Status == MailStatuses.Sending
                && item.NextAttemptAt == lease)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MailStatuses.Cancelled)
                .SetProperty(item => item.NextAttemptAt, (DateTime?)null)
                .SetProperty(item => item.LastError, decision.Reason), ct);
        if (cancelled == 1)
        {
            await audit.WriteAsync(
                conn,
                tx,
                null,
                owner.AuditActionPrefix + "EMAIL_CANCELLED_STALE",
                "email_outbox",
                mail.Id,
                new { eventType = mail.EventType, status = MailStatuses.Cancelled, reason = decision.AuditReason },
                null,
                ct);
        }
        return false;
    }

    private sealed class DisabledMailRow { public ulong Id { get; init; } public string EventType { get; init; } = ""; }
    private static Task<DateTime> DatabaseUtcNowAsync(YfDbContext context, CancellationToken ct) =>
        DbClock.UtcNowAsync(context, ct, 0);

    internal static string SanitizedExceptionTrace(Exception error)
    {
        var output = new StringBuilder();
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (output.Length > 0) output.Append(" <- ");
            output.Append(current.GetType().FullName);
            var frames = new StackTrace(current, false).GetFrames();
            if (frames is null) continue;
            foreach (var frame in frames)
            {
                var method = frame.GetMethod();
                if (method is null) continue;
                output.Append(" at ")
                    .Append(method.DeclaringType?.FullName ?? "<unknown>")
                    .Append('.')
                    .Append(method.Name);
            }
        }
        return output.Length == 0 ? error.GetType().FullName ?? "Exception" : output.ToString();
    }

    internal static void LogWorkerFailure(ILogger logger, Exception error) =>
        logger.LogWarning(
            "Mail worker batch failed ({ErrorType}); queue retained for retry. Sanitized stack: {SanitizedStack}",
            error.GetType().Name,
            SanitizedExceptionTrace(error));

    private sealed class MailAuditRow
    {
        public ulong Id { get; init; }
        public string Action { get; init; } = string.Empty;
        public string? TargetType { get; init; }
        public string? TargetId { get; init; }
        public string? Detail { get; init; }
        public DateTime CreatedAt { get; init; }
    }

    private sealed class MailRow
    {
        public ulong Id { get; set; }
        public string EventType { get; set; } = "";
        public ulong? ProjectId { get; set; }
        public string? DedupeKey { get; set; }
        public ulong? RecipientUserId { get; set; }
        public string? RecipientUserType { get; set; }
        public string RecipientEmail { get; set; } = "";
        public string Subject { get; set; } = "";
        public string Body { get; set; } = "";
        public string Status { get; set; } = "";
        public int RetryCount { get; set; }
        public DateTime? NextAttemptAt { get; set; }
        public string? RecipientRealm { get; set; }
        public ulong? RecipientAccountId { get; set; }
        public ulong? OemTransferId { get; set; }
        public bool CopyOnly { get; set; }
    }
    private sealed class CurrentRecipient
    {
        public string UserType { get; init; } = "";
        public string Email { get; init; } = "";
        public bool ContactAddress { get; init; }
    }
}

/// <summary>The configured sender address is invalid: a configuration problem, not a problem of one message.</summary>
internal sealed class SmtpSenderAddressException() : FormatException("发件地址无效");

/// <summary>One message: <see cref="Recipient"/> and <see cref="MoreTo"/> are its To, <see cref="Cc"/> its copies.</summary>
internal sealed record SmtpEnvelope(
    string Recipient, string Subject, string Body, IReadOnlyList<string>? MoreTo = null, IReadOnlyList<string>? Cc = null);
/// <summary>An address the server refused while it took the message for the other recipients; 5xx refusals are permanent.</summary>
internal sealed record SmtpRejectedRecipient(string Address, bool Permanent);
internal sealed record SmtpDeliveryResult(string? DisconnectFailureType, IReadOnlyList<SmtpRejectedRecipient>? Rejected = null);

internal interface ISmtpDelivery
{
    Task<SmtpDeliveryResult> SendAsync(SmtpOptions options, SmtpEnvelope envelope, CancellationToken ct);

    /// <summary>A delivery scope for one flush. The default sends each message independently.</summary>
    ISmtpBatch OpenBatch() => new PassThroughSmtpBatch(this);
}

/// <summary>Messages sent through one batch may share a connection; a batch is used by a single flush only.</summary>
internal interface ISmtpBatch
{
    Task<SmtpDeliveryResult> SendAsync(SmtpOptions options, SmtpEnvelope envelope, CancellationToken ct);
    Task<SmtpDeliveryResult> CloseAsync();
}

internal sealed class PassThroughSmtpBatch(ISmtpDelivery delivery) : ISmtpBatch
{
    public Task<SmtpDeliveryResult> SendAsync(SmtpOptions options, SmtpEnvelope envelope, CancellationToken ct) =>
        delivery.SendAsync(options, envelope, ct);
    public Task<SmtpDeliveryResult> CloseAsync() => Task.FromResult(new SmtpDeliveryResult(null));
}

internal sealed class MailKitSmtpDelivery : ISmtpDelivery
{
    public async Task<SmtpDeliveryResult> SendAsync(
        SmtpOptions options,
        SmtpEnvelope envelope,
        CancellationToken ct)
    {
        var batch = new MailKitSmtpBatch();
        try { await batch.SendAsync(options, envelope, ct); }
        catch { await batch.CloseAsync(); throw; }
        return await batch.CloseAsync();
    }

    public ISmtpBatch OpenBatch() => new MailKitSmtpBatch();

    /// <summary>"Auto" uses implicit TLS on 465 and STARTTLS elsewhere.</summary>
    internal static SecureSocketOptions SocketOptionsFor(SmtpOptions options) => options.Security switch
    {
        "SslOnConnect" => SecureSocketOptions.SslOnConnect,
        "StartTls" => SecureSocketOptions.StartTls,
        _ => options.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
    };

    internal static MimeMessage BuildMessage(SmtpOptions options, SmtpEnvelope envelope)
    {
        if (!MailboxAddress.TryParse(options.From, out var from)
            && !MailboxAddress.TryParse(options.Username, out from))
            throw new SmtpSenderAddressException();
        if (!MailboxAddress.TryParse(envelope.Recipient, out var to))
            throw new FormatException("收件地址无效");

        var message = new MimeMessage();
        message.From.Add(from);
        message.To.Add(to);
        foreach (var address in envelope.MoreTo ?? [])
            message.To.Add(MailboxAddress.TryParse(address, out var more) ? more : throw new FormatException("收件地址无效"));
        foreach (var address in envelope.Cc ?? [])
            message.Cc.Add(MailboxAddress.TryParse(address, out var copy) ? copy : throw new FormatException("收件地址无效"));
        message.Subject = envelope.Subject;
        // Plain text stays the source of truth; the HTML alternative is rendered from it for richer clients.
        message.Body = new BodyBuilder { TextBody = envelope.Body, HtmlBody = MailHtml.Render(envelope.Subject, envelope.Body) }.ToMessageBody();
        return message;
    }

    internal static async Task<SmtpDeliveryResult> CompleteAcceptedDeliveryAsync(
        Func<CancellationToken, Task> disconnect)
    {
        try
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await disconnect(cleanup.Token);
            return new(null);
        }
        catch (Exception error)
        {
            return new(error.GetType().Name);
        }
    }
}

/// <summary>
/// Keeps one authenticated connection for the messages of a single flush. Any failure drops the
/// connection so the next message starts fresh; the connection is closed (QUIT) when the batch ends.
/// </summary>
/// <summary>
/// The SMTP step a delivery failed in, attached to the exception so callers can report it. The diagnostic never
/// contains credentials or the server's raw reply text: only exception types, socket error codes and SMTP status codes.
/// </summary>
internal static class SmtpStage
{
    internal const string Connect = "连接与加密";
    internal const string Authenticate = "登录";
    internal const string Send = "发送";
    private const string Key = "yf.smtp.stage";

    internal static bool Tag(Exception error, string stage)
    {
        if (!error.Data.Contains(Key)) error.Data[Key] = stage;
        return false;
    }

    internal static string? Of(Exception error) => error.Data[Key] as string;

    internal static string Describe(Exception error)
    {
        var parts = new List<string> { "stage=" + (Of(error) ?? "unknown") };
        var chain = new List<string>();
        for (var current = error; current is not null; current = current.InnerException)
        {
            var name = current.GetType().FullName ?? current.GetType().Name;
            if (current is System.Net.Sockets.SocketException socket) name += $"({socket.SocketErrorCode})";
            if (current is SmtpCommandException command) name += $"({(int)command.StatusCode}/{command.ErrorCode})";
            chain.Add(name);
            var enhanced = System.Text.RegularExpressions.Regex.Match(current.Message, @"\b[245]\.\d{1,3}\.\d{1,3}\b").Value;
            var basic = System.Text.RegularExpressions.Regex.Match(current.Message, @"\b[245]\d\d\b").Value;
            if (enhanced.Length > 0) parts.Add("enhanced=" + enhanced);
            else if (basic.Length > 0) parts.Add("smtp=" + basic);
        }
        parts.Insert(1, "type=" + string.Join(" <- ", chain));
        return string.Join("; ", parts.Distinct());
    }
}

/// <summary>Keeps sending when some recipients are refused (MailKit still fails when none is accepted).</summary>
internal sealed class RecipientTrackingSmtpClient : SmtpClient
{
    public List<SmtpRejectedRecipient> Rejected { get; } = [];

    protected override void OnRecipientNotAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response) =>
        Rejected.Add(new(mailbox.Address, (int)response.StatusCode >= 500));
}

internal sealed class MailKitSmtpBatch : ISmtpBatch
{
    private RecipientTrackingSmtpClient? client;
    private string? clientKey;

    public async Task<SmtpDeliveryResult> SendAsync(SmtpOptions options, SmtpEnvelope envelope, CancellationToken ct)
    {
        var message = MailKitSmtpDelivery.BuildMessage(options, envelope);
        var key = string.Join('\n', options.Host, options.Port, options.Security, options.Username, options.Password);
        var stage = SmtpStage.Send;
        try
        {
            if (client is null || clientKey != key || !client.IsConnected)
            {
                await CloseAsync();
                var fresh = new RecipientTrackingSmtpClient { Timeout = 60000 };
                try
                {
                    stage = SmtpStage.Connect;
                    await fresh.ConnectAsync(options.Host, options.Port, MailKitSmtpDelivery.SocketOptionsFor(options), ct);
                    stage = SmtpStage.Authenticate;
                    await fresh.AuthenticateAsync(options.Username, options.Password, ct);
                }
                catch
                {
                    fresh.Dispose();
                    throw;
                }
                client = fresh;
                clientKey = key;
            }
            stage = SmtpStage.Send;
            client.Rejected.Clear();
            await client.SendAsync(message, ct);
            return new(null, client.Rejected.ToArray());
        }
        // Only records which step failed on the exception; never catches.
        catch (Exception error) when (SmtpStage.Tag(error, stage)) { throw; }
        catch (SmtpCommandException) when (client is { IsConnected: true })
        {
            // A rejected recipient or message leaves the session usable (MailKit resets it).
            throw;
        }
        catch
        {
            Drop();
            throw;
        }
    }

    public async Task<SmtpDeliveryResult> CloseAsync()
    {
        var current = client;
        client = null;
        clientKey = null;
        if (current is null) return new(null);
        try
        {
            return current.IsConnected
                ? await MailKitSmtpDelivery.CompleteAcceptedDeliveryAsync(token => current.DisconnectAsync(true, token))
                : new(null);
        }
        finally { current.Dispose(); }
    }

    private void Drop()
    {
        client?.Dispose();
        client = null;
        clientKey = null;
    }
}

public sealed class MailWorker(MailService mail, AppOptions options, ILogger<MailWorker> logger) : BackgroundService
{
    // Drain a backlog within one tick instead of 10 messages per 30 seconds, but bound the work
    // so one tick cannot run indefinitely.
    internal const int MaximumBatchesPerTick = 30;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        var nextPurge = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                for (var round = 0; round < MaximumBatchesPerTick; round++)
                    if (await mail.FlushAsync(stoppingToken) < MailService.BatchSize) break;
                if (DateTime.UtcNow >= nextPurge)
                {
                    nextPurge = DateTime.UtcNow.AddHours(1);
                    await mail.PurgeFinishedAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                MailService.LogWorkerFailure(logger, ex);
            }
            // Every 30 seconds, or at once when an administrator asks to retry now.
            try { await mail.WaitForWakeAsync(TimeSpan.FromSeconds(30), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
