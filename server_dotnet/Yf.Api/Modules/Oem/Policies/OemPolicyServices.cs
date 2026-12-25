using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Data;
using Yf.Api.Modules.Oem.Transfers;

namespace Yf.Api.Modules.Oem.Policies;

public sealed record RetentionTemplateCreate(string Name, string Mode, uint? ReleaseTtlMinutes, uint? ReceiptGraceMinutes);
public sealed record RetentionTemplateUpdate(string Name, string Mode, uint? ReleaseTtlMinutes, uint? ReceiptGraceMinutes, string Status, ulong? Version);
public sealed record OemRetentionImpactResponse(int Transfers, int Files, int ImmediatelyDue);
public sealed record OemSettingItem(string Key, string? Value);
public sealed record OemSettingsUpdate(OemSettingItem[] Items);

/// <summary>
/// Administrator-defined deletion policies. Exactly one template is effective for every
/// transfer: saving it replaces the snapshot of all pending and released transfers and
/// recomputes their expiry (<see cref="ApplyToExistingTransfersAsync"/>). Templates are
/// never physically deleted, only disabled.
/// </summary>
public sealed class OemRetentionTemplateService(IDbContextFactory<YfDbContext> dbFactory, OemAuditWriter audit)
{
    public async Task<IReadOnlyList<OemRetentionTemplateResponse>> ListAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.RetentionTemplateManage, ct);
        var rows = await uow.Db.OemRetentionTemplates.AsNoTracking().OrderBy(item => item.Id).ToArrayAsync(ct);
        return rows.Select(Json).ToArray();
    }

    /// <summary>The one effective template. The lowest id wins if legacy data contains multiple active rows.</summary>
    public async Task<IReadOnlyList<OemRetentionTemplateResponse>> OptionsAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        if (current is InternalOemActor && !await OemAuthorizer.HasAsync(uow, current, OemPermissions.TransferCreate, ct)
            && !await OemAuthorizer.HasAsync(uow, current, OemPermissions.TransferView, ct))
            throw ApiException.Forbidden();
        var template = await EffectiveActiveAsync(uow.Db, ct);
        return new[] { Json(template) };
    }

    /// <summary>The editor changes the active policy in place. Use a read-only context and the same
    /// expiry calculation as the eventual write. No audit, template or transfer mutation is persisted.</summary>
    public async Task<OemRetentionImpactResponse> PreviewAsync(OemActor actor, RetentionTemplateCreate request, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.RetentionTemplateManage, ct);
        RetentionStrategies.For(request.Mode).Validate(request.ReleaseTtlMinutes, request.ReceiptGraceMinutes);
        var currentId = await uow.Db.OemRetentionTemplates.AsNoTracking().Where(item => item.Status == OemStatus.Active)
            .OrderBy(item => item.Id).Select(item => item.Id).FirstOrDefaultAsync(ct);
        return await CalculateImpactAsync(uow, currentId,
            new RetentionSnapshot(request.Mode, request.ReleaseTtlMinutes, request.ReceiptGraceMinutes), ct);
    }

    public async Task<OemRetentionTemplateResponse> CreateAsync(OemActor actor, RetentionTemplateCreate request, CancellationToken ct)
    {
        var name = OemValidation.RequiredText(request.Name, "策略名称", 64);
        RetentionStrategies.For(request.Mode).Validate(request.ReleaseTtlMinutes, request.ReceiptGraceMinutes);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.RetentionTemplateManage, ct);
        var all = await LockAllAsync(uow, ct);
        if (all.Any(item => item.Name == name)) throw ApiException.Conflict("策略名称已存在");
        var deactivated = DisableAll(all.Where(item => item.Status == OemStatus.Active), uow.Now);
        var template = new OemRetentionTemplate
        {
            Name = name, Mode = request.Mode, ReleaseTtlMinutes = request.ReleaseTtlMinutes, ReceiptGraceMinutes = request.ReceiptGraceMinutes,
            Status = OemStatus.Active, ConcurrencyVersion = 0, CreatedBy = current.User.Id, CreatedAt = uow.Now, UpdatedAt = uow.Now,
        };
        uow.Db.OemRetentionTemplates.Add(template);
        await uow.Db.SaveChangesAsync(ct);
        var applied = await ApplyToExistingTransfersAsync(uow, ct);
        await audit.WriteAsync(uow, current, "OEM_RETENTION_TEMPLATE_CREATE", "oem_retention_template", template.Id,
            new { targetName = name, template.Mode, template.ReleaseTtlMinutes, template.ReceiptGraceMinutes, deactivatedTemplateIds = deactivated, applied.Transfers, applied.Files, applied.ImmediatelyDue }, ct);
        await uow.CommitAsync(ct);
        return Json(template);
    }

    public async Task<OemRetentionTemplateResponse> UpdateAsync(OemActor actor, ulong id, RetentionTemplateUpdate request, CancellationToken ct)
    {
        var name = OemValidation.RequiredText(request.Name, "策略名称", 64);
        var status = OemStatus.Normalize(request.Status);
        var version = OemValidation.ExpectedVersion(request.Version);
        RetentionStrategies.For(request.Mode).Validate(request.ReleaseTtlMinutes, request.ReceiptGraceMinutes);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.RetentionTemplateManage, ct);
        // Lock the whole (small) table so single-active and at-least-one-active cannot be raced.
        var all = await LockAllAsync(uow, ct);
        var template = all.SingleOrDefault(item => item.Id == id) ?? throw ApiException.NotFound();
        OemValidation.MatchVersion(template.ConcurrencyVersion, version);
        if (all.Any(item => item.Name == name && item.Id != id)) throw ApiException.Conflict("策略名称已存在");
        if (status == OemStatus.Disabled && !all.Any(item => item.Id != id && item.Status == OemStatus.Active))
            throw ApiException.BadRequest("至少需要保留一个启用的删除策略");
        var changes = AuditChange.OnlyChanged(
            new AuditChange("name", "策略名称", template.Name, name),
            new AuditChange("mode", "删除模式", template.Mode, request.Mode),
            new AuditChange("releaseTtlMinutes", "发布后期限（分钟）", template.ReleaseTtlMinutes, request.ReleaseTtlMinutes),
            new AuditChange("receiptGraceMinutes", "接收宽限期（分钟）", template.ReceiptGraceMinutes, request.ReceiptGraceMinutes),
            new AuditChange("status", "状态", template.Status, status));
        template.Name = name;
        template.Mode = request.Mode;
        template.ReleaseTtlMinutes = request.ReleaseTtlMinutes;
        template.ReceiptGraceMinutes = request.ReceiptGraceMinutes;
        template.Status = status;
        template.ConcurrencyVersion++;
        template.UpdatedAt = uow.Now;
        ulong[] deactivated;
        if (status == OemStatus.Active)
        {
            deactivated = DisableAll(all.Where(item => item.Id != id && item.Status == OemStatus.Active), uow.Now);
        }
        else
        {
            var effective = all.Where(item => item.Id != id && item.Status == OemStatus.Active).OrderBy(item => item.Id).First();
            deactivated = DisableAll(all.Where(item => item.Id != effective.Id && item.Status == OemStatus.Active), uow.Now);
        }
        await uow.Db.SaveChangesAsync(ct);
        var applied = await ApplyToExistingTransfersAsync(uow, ct);
        await audit.WriteAsync(uow, current, "OEM_RETENTION_TEMPLATE_UPDATE", "oem_retention_template", id,
            new { targetName = name, changes, deactivatedTemplateIds = deactivated, applied.Transfers, applied.Files, applied.ImmediatelyDue }, ct);
        await uow.CommitAsync(ct);
        return Json(template);
    }

    internal static async Task<OemRetentionTemplate> EffectiveActiveAsync(YfDbContext db, CancellationToken ct) =>
        await db.OemRetentionTemplates.Where(item => item.Status == OemStatus.Active).OrderBy(item => item.Id).FirstOrDefaultAsync(ct)
        ?? throw ApiException.BadRequest("未配置启用的删除策略，请联系管理员");

    /// <summary>
    /// Makes the effective policy apply to every transfer that still has files to keep or delete, not only to later ones:
    /// the snapshot on SEALED and RELEASED transfers is replaced, and for RELEASED transfers the expiry and each stored
    /// file's purge time are recomputed from the release time and the first receipt. Transfers whose files are all purged
    /// keep the policy they ended under. Files with another purge reason (blocked, rejected, removed...) and files already
    /// being purged are left alone. A shorter period can therefore make existing files overdue at once, and the purge
    /// worker then deletes them. Runs inside the management transaction, which already serialises with every OEM business
    /// transaction and the purge worker; every write waits for it, so the rows are updated by set and never loaded.
    /// </summary>
    private static async Task<OemRetentionImpactResponse> ApplyToExistingTransfersAsync(OemUnitOfWork uow, CancellationToken ct)
    {
        var effective = await EffectiveActiveAsync(uow.Db, ct);
        var snapshot = new RetentionSnapshot(effective.Mode, effective.ReleaseTtlMinutes, effective.ReceiptGraceMinutes);
        // One statement covers the whole history, so the default 30 seconds could fail the save for good on a large one.
        uow.Db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        var now = uow.Now;
        var files = OutdatedFiles(uow.Db, snapshot);
        // Counted first: afterwards nothing is outdated any more.
        var immediatelyDue = await CountImmediatelyDueAsync(files, now, ct);
        var changedFiles = await files.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.File.PurgeDueAt, row => row.Due)
            .SetProperty(row => row.File.PurgeReason, row => row.Due == null ? null : PurgeReasons.Retention)
            .SetProperty(row => row.File.ConcurrencyVersion, row => row.File.ConcurrencyVersion + 1)
            .SetProperty(row => row.File.UpdatedAt, now), ct);
        var changedTransfers = await OutdatedTransfers(uow.Db, effective.Id, snapshot).ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.Transfer.RetentionTemplateId, effective.Id)
            .SetProperty(row => row.Transfer.RetentionMode, snapshot.Mode)
            .SetProperty(row => row.Transfer.ReleaseTtlMinutes, snapshot.ReleaseTtlMinutes)
            .SetProperty(row => row.Transfer.ReceiptGraceMinutes, snapshot.ReceiptGraceMinutes)
            .SetProperty(row => row.Transfer.ExpiresAt, row => row.ExpiresAt)
            .SetProperty(row => row.Transfer.ConcurrencyVersion, row => row.Transfer.ConcurrencyVersion + 1)
            .SetProperty(row => row.Transfer.UpdatedAt, now), ct);
        return new(changedTransfers, changedFiles, immediatelyDue);
    }

    /// <summary>What saving would change, from the same two queries the save updates through.</summary>
    private static async Task<OemRetentionImpactResponse> CalculateImpactAsync(
        OemUnitOfWork uow, ulong templateId, RetentionSnapshot snapshot, CancellationToken ct)
    {
        var files = OutdatedFiles(uow.Db, snapshot);
        return new(
            await OutdatedTransfers(uow.Db, templateId, snapshot).CountAsync(ct),
            await files.CountAsync(ct),
            await CountImmediatelyDueAsync(files, uow.Now, ct));
    }

    private static Task<int> CountImmediatelyDueAsync(IQueryable<OutdatedFile> files, DateTime now, CancellationToken ct) =>
        files.CountAsync(row => row.Due <= now && (row.File.PurgeDueAt == null || row.File.PurgeDueAt > now), ct);

    /// <summary>Submitted or released transfers with at least one file that is not purged. PURGED is terminal, so a skipped transfer never needs the policy again.</summary>
    private static IQueryable<OemTransfer> InForce(YfDbContext db)
    {
        var purged = false; // A parameter, so the listing index can seek on it (see OemTransferReader.InTab).
        return db.OemTransfers.Where(transfer => transfer.FilesPurged == purged && transfer.RetentionMode != null
            && (transfer.LifecycleStatus == TransferLifecycle.Sealed || transfer.LifecycleStatus == TransferLifecycle.Released));
    }

    internal static IQueryable<OutdatedTransfer> OutdatedTransfers(YfDbContext db, ulong templateId, RetentionSnapshot snapshot)
    {
        var (mode, ttl, grace) = snapshot;
        var hasTtl = ttl is not null;
        double ttlMinutes = ttl ?? 0;
        return InForce(db)
            .Select(transfer => new OutdatedTransfer
            {
                Transfer = transfer,
                ExpiresAt = transfer.LifecycleStatus != TransferLifecycle.Released || transfer.ReleasedAt == null ? transfer.ExpiresAt
                    : hasTtl ? transfer.ReleasedAt.Value.AddMinutes(ttlMinutes) : null,
            })
            .Where(row => row.Transfer.RetentionTemplateId != templateId || row.Transfer.RetentionMode != mode
                || row.Transfer.ReleaseTtlMinutes != ttl || row.Transfer.ReceiptGraceMinutes != grace
                || row.Transfer.ExpiresAt != row.ExpiresAt);
    }

    /// <summary>
    /// Stored files of released transfers whose purge time differs from what the policy gives them. The SQL form of
    /// <see cref="IRetentionStrategy"/>: a mode only sets the durations it uses, so for every mode the purge time is the
    /// earlier of "release + period" and "first receipt + grace", each absent when its duration or start is.
    /// </summary>
    internal static IQueryable<OutdatedFile> OutdatedFiles(YfDbContext db, RetentionSnapshot snapshot)
    {
        var hasTtl = snapshot.ReleaseTtlMinutes is not null;
        double ttlMinutes = snapshot.ReleaseTtlMinutes ?? 0;
        var hasGrace = snapshot.ReceiptGraceMinutes is not null;
        double graceMinutes = snapshot.ReceiptGraceMinutes ?? 0;
        return db.OemTransferFiles
            .Where(file => (file.PayloadStatus == PayloadStatuses.Quarantined || file.PayloadStatus == PayloadStatuses.Available)
                && (file.PurgeReason == null || file.PurgeReason == PurgeReasons.Retention))
            .Join(InForce(db).Where(transfer => transfer.LifecycleStatus == TransferLifecycle.Released && transfer.ReleasedAt != null),
                file => file.TransferId, transfer => transfer.Id, (file, transfer) => new
                {
                    File = file,
                    ByRelease = hasTtl ? transfer.ReleasedAt!.Value.AddMinutes(ttlMinutes) : (DateTime?)null,
                    ByReceipt = hasGrace && file.FirstRecipientDownloadAt != null
                        ? file.FirstRecipientDownloadAt.Value.AddMinutes(graceMinutes) : (DateTime?)null,
                })
            .Select(row => new OutdatedFile
            {
                File = row.File,
                Due = row.ByRelease == null ? row.ByReceipt
                    : row.ByReceipt == null || row.ByRelease < row.ByReceipt ? row.ByRelease : row.ByReceipt,
            })
            .Where(row => row.File.PurgeDueAt != row.Due
                || (row.Due == null ? row.File.PurgeReason != null : row.File.PurgeReason == null));
    }

    internal sealed class OutdatedTransfer
    {
        public required OemTransfer Transfer { get; init; }
        public DateTime? ExpiresAt { get; init; }
    }

    internal sealed class OutdatedFile
    {
        public required OemTransferFile File { get; init; }
        public DateTime? Due { get; init; }
    }

    private static Task<OemRetentionTemplate[]> LockAllAsync(OemUnitOfWork uow, CancellationToken ct) =>
        uow.Db.OemRetentionTemplates.FromSqlRaw("SELECT * FROM oem_retention_templates FOR UPDATE").ToArrayAsync(ct);

    private static ulong[] DisableAll(IEnumerable<OemRetentionTemplate> templates, DateTime now)
    {
        var rows = templates.ToArray();
        foreach (var template in rows)
        {
            template.Status = OemStatus.Disabled;
            template.ConcurrencyVersion++;
            template.UpdatedAt = now;
        }
        return rows.Select(item => item.Id).ToArray();
    }

    private static OemRetentionTemplateResponse Json(OemRetentionTemplate template) => new(
        template.Id, template.Name, template.Mode, template.ReleaseTtlMinutes, template.ReceiptGraceMinutes, template.Status,
        template.ConcurrencyVersion, Describe(template.Mode, template.ReleaseTtlMinutes, template.ReceiptGraceMinutes),
        template.CreatedAt, template.UpdatedAt);

    /// <summary>Plain-language behaviour shown to senders, including the "kept until someone downloads" caveat.</summary>
    public static string Describe(string mode, uint? releaseTtl, uint? receiptGrace) => mode switch
    {
        RetentionModes.Keep => "不自动删除",
        RetentionModes.AfterRelease => $"发布 {Duration(releaseTtl)} 后删除",
        RetentionModes.AfterFirstReceipt => $"首次下载 {Duration(receiptGrace)} 后删除；无人下载时不会自动删除",
        RetentionModes.FirstReceiptOrDeadline => $"首次下载 {Duration(receiptGrace)} 后删除，最迟发布 {Duration(releaseTtl)} 后删除",
        _ => mode,
    };

    private static string Duration(uint? minutes) => minutes switch
    {
        null => "-",
        var value when value % (24 * 60) == 0 => $"{value / (24 * 60)} 天",
        var value when value % 60 == 0 => $"{value / 60} 小时",
        var value => $"{value} 分钟",
    };
}

/// <summary>
/// Admin pages for the `oem.*` parameters. The same service serves the file policy
/// page and the notification page; each page only reads and writes its own group.
/// </summary>
public sealed class OemSettingsService(IDbContextFactory<YfDbContext> dbFactory, OemAuditWriter audit)
{
    public Task<IReadOnlyList<OemSettingResponse>> GetAsync(OemActor actor, OemSettingGroup group, CancellationToken ct) => ReadAsync(actor, group, ct);

    public async Task<IReadOnlyList<OemSettingResponse>> UpdateAsync(OemActor actor, OemSettingGroup group, OemSettingsUpdate request, CancellationToken ct)
    {
        if (group == OemSettingGroup.System) throw ApiException.Forbidden();
        if (request.Items is null || request.Items.Length is < 1 or > 100) throw ApiException.BadRequest("参数必须为 1–100 个项目");
        var normalized = request.Items.Select(item =>
        {
            var key = item?.Key?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!OemSettingCatalog.TryGet(key, out var definition) || definition.Group != group) throw ApiException.BadRequest($"未知参数：{key}");
            return (definition, value: definition.Normalize(item!.Value));
        }).ToArray();
        if (normalized.Select(item => item.definition.Key).Distinct(StringComparer.Ordinal).Count() != normalized.Length)
            throw ApiException.BadRequest("参数不能重复");
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, PermissionFor(group), ct);
        foreach (var (definition, _) in normalized)
            definition.EnsureUpdateAllowed();
        var changes = new List<AuditChange>();
        foreach (var (definition, value) in normalized)
        {
            var config = await uow.Db.SystemConfigs.SingleOrDefaultAsync(item => item.CfgKey == definition.Key, ct);
            if (config is null)
            {
                config = new Infrastructure.Entities.SystemConfig { CfgKey = definition.Key, Description = definition.Label };
                uow.Db.SystemConfigs.Add(config);
            }
            if (config.CfgValue != value) changes.Add(new AuditChange(definition.Key, definition.Label, config.CfgValue, value));
            config.CfgValue = value;
            config.UpdatedAt = uow.Now;
        }
        await uow.Db.SaveChangesAsync(ct);
        if (changes.Count > 0)
            await audit.WriteAsync(uow, current, "OEM_SETTINGS_UPDATE", "oem_settings", null,
                new { group = group.ToString(), changes = AuditChange.OnlyChanged(changes.ToArray()) }, ct);
        await uow.CommitAsync(ct);
        return await ReadAsync(actor, group, ct);
    }

    private async Task<IReadOnlyList<OemSettingResponse>> ReadAsync(OemActor actor, OemSettingGroup group, CancellationToken ct)
    {
        if (group == OemSettingGroup.System) throw ApiException.Forbidden();
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        await OemAuthorizer.RequireInternalAsync(uow, actor, PermissionFor(group), ct);
        var settings = await OemSettings.LoadAsync(uow.Db, ct);
        return OemSettingCatalog.All.Where(item => item.Group == group).Select(item =>
        {
            var value = settings.Raw(item.Key);
            return new OemSettingResponse(
                item.Key, item.Label, item.Kind.ToString().ToLowerInvariant(), value,
                Min: item.Kind == OemSettingKind.Integer ? item.Min : null,
                Max: item.Kind == OemSettingKind.Integer ? item.Max : null,
                ReadOnly: item.IsReadOnly(),
                UnsupportedReason: item.UnsupportedReason,
                Hint: null);
        }).ToArray();
    }

    private static string PermissionFor(OemSettingGroup group) => group == OemSettingGroup.Notify
        ? OemPermissions.NotifyManage
        : OemPermissions.FilePolicyManage;
}
