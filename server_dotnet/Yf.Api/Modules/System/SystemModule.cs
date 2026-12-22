using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.SystemManagement;

public static class SystemModule
{
    public static IServiceCollection AddSystemModule(this IServiceCollection services)
        => services.AddSingleton<SystemService>().AddSingleton<SmtpSettingsService>().AddSingleton<SmtpTestService>().AddSingleton<MailService>().AddHostedService<MailWorker>()
            .AddHostedService<AuditRetentionService>().AddHostedService<OperationalRetentionService>()
            .AddSingleton<StorageMigrationSignal>().AddSingleton<StorageLocationService>().AddSingleton<StorageMigrationWorker>()
            .AddSingleton<IHostedService>(provider => provider.GetRequiredService<StorageMigrationWorker>())
            .AddSingleton<IMysqldumpRunner, MysqldumpProcessRunner>().AddSingleton<DatabaseBackupService>()
            .AddSingleton<IOutboxRecipientPolicy, DatabaseBackupMailPolicy>().AddHostedService<DatabaseBackupWorker>();

    public static IEndpointRouteBuilder MapSystemModule(this IEndpointRouteBuilder endpoints)
    {
        var config = endpoints.MapGroup("/api/v1/admin/system");
        config.AddEndpointFilter(async (context, next) =>
        {
            var db = context.HttpContext.RequestServices.GetRequiredService<AppDb>();
            AccessService.RequireInternal(AccessService.GetCurrent(context.HttpContext));
            await using (var conn = await db.OpenAsync(context.HttpContext.RequestAborted))
                // 邮件服务器、测试、重试与发送记录单独用 mail:manage；其余系统参数仍是 config:manage。
                await AccessService.RequirePermissionAsync(conn, null, AccessService.GetCurrent(context.HttpContext),
                    context.HttpContext.Request.Path.Value?.Contains("/system/mail-", StringComparison.OrdinalIgnoreCase) == true
                        ? "mail:manage" : "config:manage", context.HttpContext.RequestAborted);
            return await next(context);
        });
        config.MapGet("/configs", (HttpContext ctx, SystemService service, CancellationToken ct) =>
            service.ListConfigsAsync(ct, AccessService.GetCurrent(ctx)));
        config.MapPut("/configs", async (ConfigBatch body, HttpContext ctx, SystemService service, CancellationToken ct) =>
        {
            await service.UpdateConfigsAsync(body, AccessService.GetCurrent(ctx), ct,
                ClientIp.Resolve(ctx, ctx.RequestServices.GetRequiredService<AppOptions>()));
            return EmptyResponse.Instance;
        });
        config.MapGet("/mail-status", async (HttpContext ctx, AppDb db, MailService service, CancellationToken ct) =>
        {
            var scope = ctx.Request.Query["scope"].FirstOrDefault() ?? "collaboration";
            if (scope is "oem" or "all")
            {
                await using var connection = await db.OpenAsync(ct);
                await AccessService.RequirePermissionAsync(connection, null, AccessService.GetCurrent(ctx), "oem:notify_manage", ct);
            }
            return await service.StatusAsync(ct, scope);
        }).Produces<MailStatusResponse>();
        config.MapGet("/mail-logs", async (HttpContext ctx, AppDb db, MailService service, CancellationToken ct) =>
        {
            var scope = ctx.Request.Query["scope"].FirstOrDefault() ?? "collaboration";
            if (scope is "oem" or "all")
            {
                await using var connection = await db.OpenAsync(ct);
                await AccessService.RequirePermissionAsync(connection, null, AccessService.GetCurrent(ctx), "oem:notify_manage", ct);
            }
            return await service.LogsAsync(scope, ctx.Request.Query["result"].FirstOrDefault() ?? "all",
                QueryValues.OptionalUInt64(ctx.Request, "page") ?? 1, QueryValues.OptionalUInt64(ctx.Request, "pageSize") ?? QueryValues.DefaultPageSize, ct);
        }).Produces<PageResponse<MailAuditEntry>>();
        config.MapPost("/mail-retry", (HttpContext ctx, MailService service, CancellationToken ct) =>
            service.RetryNowAsync(AccessService.GetCurrent(ctx),
                ClientIp.Resolve(ctx, ctx.RequestServices.GetRequiredService<AppOptions>()), ct)).Produces<MailRetryResponse>();
        config.MapPost("/mail-settings/test",(SmtpTestRequest body, HttpContext ctx, SmtpTestService service, CancellationToken ct) =>
            service.TestAsync(body, AccessService.GetCurrent(ctx), ct)).Produces<SmtpTestResponse>();
        config.MapPost("/mail-settings/diagnose", (HttpContext ctx, SmtpTestService service, CancellationToken ct) =>
            service.DiagnoseAsync(AccessService.GetCurrent(ctx), ct)).Produces<SmtpDiagnosisResponse>();
        config.MapGet("/mail-settings", (SmtpSettingsService service, CancellationToken ct) => service.GetAsync(ct));
        config.MapPut("/mail-settings", (SmtpSettingsUpdate body, HttpContext ctx, SmtpSettingsService service, CancellationToken ct) =>
            service.SaveAsync(body, AccessService.GetCurrent(ctx), ct, ClientIp.Resolve(ctx, ctx.RequestServices.GetRequiredService<AppOptions>())));
        var logs = endpoints.MapGroup("/api/v1/admin/audit-logs");
        logs.AddEndpointFilter(async (context, next) =>
        {
            var db = context.HttpContext.RequestServices.GetRequiredService<AppDb>();
            AccessService.RequireInternal(AccessService.GetCurrent(context.HttpContext));
            await using (var conn = await db.OpenAsync(context.HttpContext.RequestAborted))
                await AccessService.RequirePermissionAsync(conn, null, AccessService.GetCurrent(context.HttpContext), "log:view", context.HttpContext.RequestAborted);
            return await next(context);
        });
        logs.MapGet("", (HttpContext ctx, SystemService service, CancellationToken ct) => service.ListLogsAsync(ctx.Request, ct));
        var storage = endpoints.MapGroup("/api/v1/admin/storage-locations");
        storage.AddEndpointFilter(async (context, next) =>
        {
            var db = context.HttpContext.RequestServices.GetRequiredService<AppDb>();
            AccessService.RequireInternal(AccessService.GetCurrent(context.HttpContext));
            await using (var conn = await db.OpenAsync(context.HttpContext.RequestAborted))
                await AccessService.RequirePermissionAsync(conn, null, AccessService.GetCurrent(context.HttpContext),
                    StorageLocationService.ViewPermission, context.HttpContext.RequestAborted);
            return await next(context);
        });
        storage.MapGet("", ([FromServices] StorageLocationService service, CancellationToken ct) => service.ListAsync(ct));
        storage.MapPost("/{kind}/migrate", (string kind, StorageMigrationRequest body, HttpContext ctx, [FromServices] StorageLocationService service, CancellationToken ct) =>
            service.MigrateAsync(AccessService.GetCurrent(ctx), kind, body, ClientIp.Resolve(ctx, ctx.RequestServices.GetRequiredService<AppOptions>()), ct));
        storage.MapPost("/{kind}/cancel", (string kind, HttpContext ctx, [FromServices] StorageLocationService service, CancellationToken ct) =>
            service.CancelAsync(AccessService.GetCurrent(ctx), kind, ClientIp.Resolve(ctx, ctx.RequestServices.GetRequiredService<AppOptions>()), ct));
        storage.MapPost("/{kind}/retry", (string kind, HttpContext ctx, [FromServices] StorageLocationService service, CancellationToken ct) =>
            service.RetryAsync(AccessService.GetCurrent(ctx), kind, ClientIp.Resolve(ctx, ctx.RequestServices.GetRequiredService<AppOptions>()), ct));
        var backup = endpoints.MapGroup("/api/v1/admin/database-backup");
        backup.AddEndpointFilter(async (context, next) =>
        {
            var db = context.HttpContext.RequestServices.GetRequiredService<AppDb>();
            AccessService.RequireInternal(AccessService.GetCurrent(context.HttpContext));
            await using (var conn = await db.OpenAsync(context.HttpContext.RequestAborted))
                await AccessService.RequirePermissionAsync(conn, null, AccessService.GetCurrent(context.HttpContext),
                    DatabaseBackupService.ViewPermission, context.HttpContext.RequestAborted);
            return await next(context);
        });
        backup.MapGet("", ([FromServices] DatabaseBackupService service, CancellationToken ct) => service.StatusAsync(ct))
            .Produces<DatabaseBackupStatusResponse>();
        backup.MapPut("/settings", (DatabaseBackupSettingsUpdate body, HttpContext ctx, [FromServices] DatabaseBackupService service, CancellationToken ct) =>
            service.SaveSettingsAsync(AccessService.GetCurrent(ctx), body, ClientIp.Resolve(ctx, ctx.RequestServices.GetRequiredService<AppOptions>()), ct))
            .Produces<DatabaseBackupStatusResponse>();
        backup.MapPost("/run", (HttpContext ctx, [FromServices] DatabaseBackupService service, CancellationToken ct) =>
            service.StartManualAsync(AccessService.GetCurrent(ctx), ClientIp.Resolve(ctx, ctx.RequestServices.GetRequiredService<AppOptions>()), ct))
            .Produces<DatabaseBackupRunResponse>();
        return endpoints;
    }
}

public sealed record ConfigItem(string Key, string? Value);
public sealed record ConfigBatch(ConfigItem[] Items);

public sealed class SystemService(AppDb db, AuditService audit, AppOptions? options = null)
{
    // 10,001 is a sentinel: clients display it as "10000+", never as an exact total.
    internal const int MaximumReportedAuditTotal = 10_001;
    internal const int MaximumKeywordRangeDays = 31;

    public async Task<SystemConfigResponse[]> ListConfigsAsync(CancellationToken ct, CurrentUser? actor = null)
    {
        await using var conn = await db.OpenAsync(ct);
        var includeMail = actor is not null && await AccessService.HasPermissionAsync(conn, null, actor.Id, "mail:manage", ct);
        await using var context = EfDb.Use(conn);
        var hidden = new[] { "security.management_lock", "security.identity_revision", "mail.smtp", "storage.warn_percent" };
        return await context.SystemConfigs.Where(config => !Enumerable.Contains(hidden, config.CfgKey)
                && !config.CfgKey.StartsWith(AuditScopes.OemConfigPrefix)
                && (includeMail || !config.CfgKey.StartsWith("notify.")))
            .OrderBy(config => config.CfgKey)
            .Select(config => new SystemConfigResponse(config.CfgKey, config.CfgValue, config.Description, config.UpdatedAt))
            .ToArrayAsync(ct);
    }

    public static string? NormalizeConfig(string key, string? input)
    {
        key = key.Trim().ToLowerInvariant();
        if (key.Length == 0 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw ApiException.BadRequest("系统参数名称无效");
        var value = input?.Trim();
        if (key is "security.management_lock" or "security.identity_revision" or "mail.smtp") throw ApiException.BadRequest("请使用对应的专用配置入口");
        if (key.StartsWith(AuditScopes.OemConfigPrefix, StringComparison.Ordinal))
            throw ApiException.BadRequest($"未知系统参数：{key}");
        if (key == "storage.warn_percent") throw ApiException.BadRequest("存储告警阈值已停用");
        if (RuntimeSettings.NetworkLabel(key) is not null) return RuntimeSettings.NormalizeNetworkSetting(key, value);
        (long min, long max)? range = key switch
        {
            "upload.max_file_size" => (1048576, 21474836480),
            "upload.chunk_size" => (262144, 67108864),
            EmailNotificationPolicy.DueRemindDaysBeforeKey => (EmailNotificationPolicy.MinimumDueRemindDaysBefore,
                EmailNotificationPolicy.MaximumDueRemindDaysBefore),
            _ when RuntimeSettings.Find(key) is { } setting => (setting.Minimum, setting.Maximum),
            _ => null
        };
        if (range is { } bounds)
        {
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < bounds.min || number > bounds.max)
                throw ApiException.BadRequest($"参数 {key} 超出允许范围");
            return number.ToString(CultureInfo.InvariantCulture);
        }
        if (EmailNotificationPolicy.Keys.Contains(key, StringComparer.Ordinal))
        {
            if (value == "1") return "true";
            if (value == "0") return "false";
            if (!bool.TryParse(value, out var enabled))
                throw ApiException.BadRequest($"{ConfigLabel(key)}必须为 true 或 false");
            return enabled ? "true" : "false";
        }
        if (key == "upload.allowed_exts")
        {
            var parts = (value ?? "").Split(',').Select(x => x.Trim().ToLowerInvariant()).ToArray();
            if (parts.Length == 0 || parts.Any(x => x.Length is < 1 or > 16 || x.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
                throw ApiException.BadRequest("文件扩展名参数无效");
            // 发给供应商的资料必须含动作流程 Excel 与 STEP/压缩文件（上传资料要求契约），白名单缺少任一类会让内部上传全部失败。
            if (!parts.Any(part => Yf.Api.Modules.Files.UploadMaterialRules.ModelFileExtensions.Contains(part, StringComparer.Ordinal))
                || !parts.Any(part => Yf.Api.Modules.Files.UploadMaterialRules.SpreadsheetFileExtensions.Contains(part, StringComparer.Ordinal)))
                throw ApiException.BadRequest("允许的文件类型必须包含 Excel（xls/xlsx/xlsm/xlsb），以及 step/stp 或压缩文件（zip/rar/7z）");
            return string.Join(',', parts.Distinct().Order(StringComparer.Ordinal));
        }
        return value;
    }

    public async Task UpdateConfigsAsync(ConfigBatch body, CurrentUser actor, CancellationToken ct, string? ip = null)
    {
        if (body.Items is null || body.Items.Length is < 1 or > 100 || body.Items.Any(x => x is null || string.IsNullOrWhiteSpace(x.Key)))
            throw ApiException.BadRequest("参数必须为 1–100 个不重复的项目");
        var normalized = body.Items.Select(x => new ConfigItem(x.Key.Trim().ToLowerInvariant(), NormalizeConfig(x.Key, x.Value))).ToArray();
        if (normalized.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != normalized.Length)
            throw ApiException.BadRequest("参数必须为 1–100 个不重复的项目");
        await using var conn = await db.OpenAsync(ct);
        await using var tx = await AppDb.BeginTransactionAsync(conn, ct);
        await AccessService.LockManagementAsync(conn, tx, ct);
        actor = await AccessService.RecheckActorAsync(conn, tx, actor, ct);
        AccessService.RequireInternal(actor);
        await AccessService.RequirePermissionAsync(conn, tx, actor, "config:manage", ct);
        if (normalized.Any(item => item.Key.StartsWith("notify.", StringComparison.Ordinal)))
            await AccessService.RequirePermissionAsync(conn, tx, actor, "mail:manage", ct);
        await using var context = EfDb.Use(conn, tx);
        var updatedAt = await DbClock.UtcNowAsync(context, ct);
        var changes = new List<AuditChange>();
        foreach (var item in normalized)
        {
            var config = await context.SystemConfigs.SingleOrDefaultAsync(config => config.CfgKey == item.Key, ct)
                ?? throw ApiException.BadRequest($"未知系统参数：{item.Key}");
            var previous = config.CfgValue;
            if (previous != item.Value)
            {
                var safe = EmailNotificationPolicy.Keys.Contains(item.Key, StringComparer.Ordinal)
                    || item.Key is "upload.max_file_size" or "upload.chunk_size" or "upload.allowed_exts"
                        or EmailNotificationPolicy.DueRemindDaysBeforeKey
                    || RuntimeSettings.Find(item.Key) is not null
                    || RuntimeSettings.NetworkLabel(item.Key) is not null;
                changes.Add(new AuditChange(item.Key, ConfigLabel(item.Key), safe ? previous : "未展示", safe ? item.Value : "已更新"));
            }
            config.CfgValue = item.Value;
            config.UpdatedAt = updatedAt;
        }
        await context.SaveChangesAsync(ct);
        await audit.WriteAsync(conn, tx, actor.Id, "CONFIG_UPDATE", "system_config", null, new { keys = normalized.Select(x => x.Key), changes }, ip, ct);
        await tx.CommitAsync(ct);
        // Retention and upload-quota settings take effect at once: their consumers read the in-memory options.
        if (options is not null)
            foreach (var item in normalized) RuntimeSettings.Apply(options, item.Key, item.Value);
    }

    public async Task<PageResponse<AuditLogResponse>> ListLogsAsync(HttpRequest request, CancellationToken ct)
    {
        var (page, size, offset) = QueryValues.Page(request);
        var category = request.Query["category"].ToString().Trim();
        string[]? categoryActions = null;
        if (category.Length > 0 && !Categories.TryGetValue(category, out categoryActions))
            throw ApiException.BadRequest("日志分类参数无效");
        await using var conn = await db.OpenAsync(ct);
        await using var context = EfDb.Use(conn);
        var query = context.AuditLogs.AsNoTracking().Where(AuditScopes.IsCollaborationRow);
        var action = request.Query["action"].ToString().Trim();
        var targetType = request.Query["targetType"].ToString().Trim();
        var targetId = request.Query["targetId"].ToString().Trim();
        if (action.Length > 0) query = query.Where(log => log.Action == action);
        if (targetType.Length > 0) query = query.Where(log => log.TargetType == targetType);
        if (targetId.Length > 0) query = query.Where(log => log.TargetId == targetId);
        DateTime? start = null;
        DateTime? end = null;
        foreach (var name in new[] { "start", "end" })
        {
            if (string.IsNullOrWhiteSpace(request.Query[name])) continue;
            if (!DateTimeOffset.TryParse(request.Query[name], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                throw ApiException.BadRequest("日期参数无效");
            if (name == "start") start = at.UtcDateTime;
            else end = at.UtcDateTime;
        }
        var keyword = request.Query["keyword"].ToString().Trim();
        if (keyword.Length > 0)
        {
            var now = await DbClock.UtcNowAsync(context, ct, 3);
            var effectiveEnd = end ?? now;
            var effectiveStart = start ?? effectiveEnd.AddDays(-30);
            if (effectiveEnd < effectiveStart)
                throw ApiException.BadRequest("关键字搜索的结束时间不能早于开始时间");
            if (effectiveEnd - effectiveStart > TimeSpan.FromDays(MaximumKeywordRangeDays))
                throw ApiException.BadRequest("关键字搜索时间范围不能超过 31 天，请缩小时间范围");
            query = query.Where(log => log.CreatedAt >= effectiveStart && log.CreatedAt <= effectiveEnd);
            var pattern = QueryValues.ContainsPattern(keyword);
            query = query.Where(log =>
                log.EmployeeNo != null && EF.Functions.Like(log.EmployeeNo, pattern, QueryValues.LikeEscape)
                || EF.Functions.Like(log.Action, pattern, QueryValues.LikeEscape)
                || log.TargetType != null && EF.Functions.Like(log.TargetType, pattern, QueryValues.LikeEscape)
                || log.TargetId != null && EF.Functions.Like(log.TargetId, pattern, QueryValues.LikeEscape)
                || log.Detail != null && EF.Functions.Like(
                    EF.Functions.Collate(EF.Functions.JsonUnquote(log.Detail), "utf8mb4_unicode_ci"),
                    pattern,
                    QueryValues.LikeEscape)
                || context.Users.Any(user => user.Id == log.UserId && EF.Functions.Like(user.RealName, pattern, QueryValues.LikeEscape)));
        }
        var employeeNo = request.Query["employeeNo"].ToString().Trim();
        if (employeeNo.Length > 0)
        {
            var pattern = QueryValues.ContainsPattern(employeeNo);
            query = query.Where(log => log.EmployeeNo != null && EF.Functions.Like(log.EmployeeNo, pattern, QueryValues.LikeEscape));
        }
        if (keyword.Length == 0)
        {
            if (start is { } startAt) query = query.Where(log => log.CreatedAt >= startAt);
            if (end is { } endAt) query = query.Where(log => log.CreatedAt <= endAt);
        }
        if (categoryActions is not null)
            query = query.Where(log => Enumerable.Contains(categoryActions, log.Action));
        var total = (ulong)await query.Take(MaximumReportedAuditTotal).LongCountAsync(ct);
        var rows = await query.OrderByDescending(log => log.CreatedAt).ThenByDescending(log => log.Id).Select(log => new AuditRow
        {
            Id = log.Id, UserId = log.UserId, EmployeeNo = log.EmployeeNo,
            CurrentActorName = context.Users.Where(user => user.Id == log.UserId).Select(user => user.RealName).FirstOrDefault(),
            // Every new audit record stores its target-name snapshot in Detail.auditContext.
            // Keeping the projection snapshot-only avoids cross-table string casts and preserves history.
            CurrentTargetName = null,
            Action = log.Action, TargetType = log.TargetType, TargetId = log.TargetId, Detail = log.Detail,
            Ip = log.Ip, CreatedAt = log.CreatedAt,
        }).Page(offset, size).ToArrayAsync(ct);
        return new(rows.Select(x => x.ToResponse()).ToArray(), total, page, size);
    }

    private static string ConfigLabel(string key) => key switch
    {
        "notify.enabled" => "邮件通知",
        "notify.internal.enabled" => "内部员工邮件通知",
        "notify.supplier.enabled" => "外部企业邮件通知",
        "notify.event.message_created" => "新留言邮件提醒",
        "notify.event.file_uploaded" => "新文件邮件提醒",
        "notify.event.project_started" => "开始项目邮件提醒",
        "notify.event.project_terminated" => "终止项目邮件提醒",
        "notify.event.project_restarted" => "重新开始项目邮件提醒",
        "notify.event.project_reopened" => "重开项目邮件提醒",
        "notify.event.project_material_reviewed" => "资料确认邮件提醒",
        "notify.event.project_due_soon" => "即将到期邮件提醒",
        "notify.event.project_overdue" => "已逾期邮件提醒",
        "notify.due.internal.enabled" => "到期提醒发给负责人",
        "notify.due.supplier.enabled" => "到期提醒发给厂商",
        "notify.due.remind_days_before" => "到期提前提醒天数",
        _ when RuntimeSettings.Find(key) is { } setting => setting.Label,
        _ when RuntimeSettings.NetworkLabel(key) is { } label => label,
        "upload.max_file_size" => "单文件大小上限",
        "upload.chunk_size" => "上传分片大小",
        "upload.allowed_exts" => "允许的文件类型",
        _ => key,
    };

    internal static readonly Dictionary<string, string[]> Categories = new(StringComparer.Ordinal)
    {
        ["AUTH"] = "LOGIN LOGIN_FAILED LOGIN_LOCKED LOGOUT PASSWORD_CHANGE PASSWORD_CHANGE_FAILED PROFILE_UPDATE".Split(' '),
        ["PROJECT"] = "PROJECT_GROUP_CREATE PROJECT_GROUP_UPDATE PROJECT_GROUP_TRANSFER PROJECT_GROUP_STATUS_AUTO PROJECT_GROUP_DELETE PROJECT_CREATE PROJECT_COPY PROJECT_UPDATE PROJECT_START PROJECT_SUBMIT PROJECT_CONFIRM PROJECT_REJECT PROJECT_WITHDRAW PROJECT_MATERIAL_APPROVE PROJECT_MATERIAL_RETURN PROJECT_ACCEPTANCE_MIGRATE PROJECT_ACCEPTANCE_NOTIFICATIONS_MIGRATE PROJECT_TERMINATE PROJECT_RESTART PROJECT_REOPEN PROJECT_MEMBERS PROJECT_DELETE".Split(' '),
        ["FILE"] = "FILE_UPLOAD FILE_DOWNLOAD FILE_DOWNLOAD_END FILE_BATCH_DOWNLOAD FILE_BATCH_DOWNLOAD_END FILE_PREVIEW FILE_DELETE FILE_WITHDRAW FILE_RESTORE UPLOAD_ABORT".Split(' '),
        ["MESSAGE"] = "MESSAGE_CREATE MESSAGE_DELETE MESSAGE_WITHDRAW MESSAGE_RESTORE MESSAGE_READ".Split(' '),
        ["ANNOUNCEMENT"] = ["ANNOUNCEMENT_PUBLISH", "ANNOUNCEMENT_PIN", "ANNOUNCEMENT_UNPIN", "ANNOUNCEMENT_WITHDRAW", "ANNOUNCEMENT_ORDER", "ANNOUNCEMENT_DRAFT_DELETE", "ANNOUNCEMENT_DELETE"],
        ["ORG"] = "USER_CREATE USER_UPDATE USER_STATUS USER_RESET_PASSWORD USER_ASSIGN_ROLE USER_ASSIGN_ROLES USER_PERMISSION_OVERRIDE DEPT_CREATE DEPT_UPDATE DEPT_STATUS DEPT_LEADER_CHANGE DEPT_DELETE USER_DELETE ROLE_CREATE ROLE_UPDATE ROLE_STATUS ROLE_ASSIGN_PERMS ROLE_DELETE USER_DATA_SCOPE USER_OUTSOURCE_VENDOR_SCOPE ROLE_DATA_SCOPE".Split(' '),
        ["SUPPLIER"] = "SUPPLIER_CREATE SUPPLIER_UPDATE SUPPLIER_STATUS SUPPLIER_DELETE SUPPLIER_ACCOUNT_CREATE SUPPLIER_ACCOUNT_UPDATE SUPPLIER_ACCOUNT_STATUS SUPPLIER_ACCOUNT_RESET_PASSWORD SUPPLIER_ACCOUNT_DELETE SUPPLIER_CONTACT_CREATE SUPPLIER_CONTACT_UPDATE SUPPLIER_CONTACT_STATUS".Split(' '),
        ["OUTSOURCE"] = "OUTSOURCE_TYPE_CREATE OUTSOURCE_TYPE_UPDATE OUTSOURCE_TYPE_STATUS OUTSOURCE_TYPE_VENDORS OUTSOURCE_DEFAULT_CC OUTSOURCE_VENDOR_EMAIL_CREATE OUTSOURCE_VENDOR_EMAIL_UPDATE OUTSOURCE_VENDOR_EMAIL_DELETE OUTSOURCE_VENDOR_EMAIL_IMPORT OUTSOURCE_CUSTOMER_SYNC OUTSOURCE_CUSTOMER_ALIAS OUTSOURCE_ITEM_IMPORT OUTSOURCE_ITEM_DATE_IMPORT OUTSOURCE_ITEM_UPDATE OUTSOURCE_ITEM_DELETE OUTSOURCE_ITEM_COMPLETE OUTSOURCE_ITEM_REOPEN OUTSOURCE_ITEM_SKIP_NOTICE OUTSOURCE_ITEM_REVERT_TO_SENT OUTSOURCE_FIELD_UPDATE OUTSOURCE_NOTICE_RELEASE OUTSOURCE_FIELD_STATUS OUTSOURCE_FIELD_ORDER OUTSOURCE_IPMS_SYNC OUTSOURCE_SYNC_TIME OUTSOURCE_SYNC_SCHEDULE OUTSOURCE_MES_MIRROR OUTSOURCE_MES_MIRROR_SETTINGS OUTSOURCE_MES_MIRROR_SCHEDULE OUTSOURCE_MAIL_SEND OUTSOURCE_MAIL_RETRY OUTSOURCE_MAIL_SENT OUTSOURCE_MAIL_FAILED OUTSOURCE_NOTICE OUTSOURCE_CONTACT_DEPARTMENT OUTSOURCE_CONTACT_SHEET OUTSOURCE_CONTACT_ROW_EDIT OUTSOURCE_CONTACT_VISIBILITY OUTSOURCE_CONTACT_COLUMN OUTSOURCE_CONTACT_PERSON OUTSOURCE_CONTACT_HANDOVER OUTSOURCE_CONTACT_IMPORT OUTSOURCE_EXPORT OUTSOURCE_CONTACT_EXPORT OUTSOURCE_MAIL_ATTACHMENT_DOWNLOAD OUTSOURCE_MAIL_CONTENT_PURGE".Split(' '),
        ["SYSTEM"] = "CONFIG_UPDATE STORAGE_PATH_SET STORAGE_MIGRATION_START STORAGE_MIGRATION_CANCEL STORAGE_MIGRATION_RETRY STORAGE_MIGRATION_COMPLETE STORAGE_MIGRATION_FAILED DATABASE_BACKUP_SETTINGS DATABASE_BACKUP_OK DATABASE_BACKUP_FAILED PROJECT_DICTIONARY_CREATE PROJECT_DICTIONARY_UPDATE PROJECT_DICTIONARY_DELETE ROBOT_PART_CREATE ROBOT_PART_UPDATE ROBOT_PART_DELETE AUDIT_LOG_DELETE AUDIT_LOG_RETENTION EMAIL_SENT EMAIL_FAILED EMAIL_RETRY EMAIL_SKIPPED_MISSING_EMAIL EMAIL_CANCELLED_STALE EMAIL_TEST_STARTED EMAIL_TEST_SENT EMAIL_TEST_FAILED EMAIL_TEST_UNKNOWN EMAIL_TEST_DIAGNOSE EMAIL_RETRY_NOW".Split(' ')
    };
}

public sealed class AuditRow
{
    public ulong Id { get; set; }
    public ulong? UserId { get; set; }
    public string? EmployeeNo { get; set; }
    public string? CurrentActorName { get; set; }
    public string? CurrentTargetName { get; set; }
    public string Action { get; set; } = "";
    public string? TargetType { get; set; }
    public string? TargetId { get; set; }
    public string? Detail { get; set; }
    public string? Ip { get; set; }
    public DateTime CreatedAt { get; set; }
    public AuditLogResponse ToResponse()
    {
        var detail = Detail is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(Detail);
        string? Snapshot(string field) => detail is { ValueKind: JsonValueKind.Object } value
            && value.TryGetProperty("auditContext", out var context) && context.ValueKind == JsonValueKind.Object
            && context.TryGetProperty(field, out var name) && name.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(name.GetString()) ? name.GetString() : null;
        var actorSnapshot = Snapshot("actorName");
        var targetSnapshot = Snapshot("targetName");
        return new AuditLogResponse(
            Id, UserId, EmployeeNo, Action, TargetType, TargetId, detail, Ip, CreatedAt,
            actorSnapshot ?? CurrentActorName,
            targetSnapshot ?? CurrentTargetName,
            actorSnapshot is not null ? "snapshot" : CurrentActorName is not null ? "current" : "unknown",
            targetSnapshot is not null ? "snapshot" : CurrentTargetName is not null ? "current" : "unknown");
    }
}
