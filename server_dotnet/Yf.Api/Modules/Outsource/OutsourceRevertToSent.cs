using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Admin;

namespace Yf.Api.Modules.Outsource;

/// <summary>Items to restore to how they were when last sent (外协清单契约 → 回退到上次发送).</summary>
public sealed record OutsourceRevertToSentRequest(OutsourceItemVersion[]? Items);

/// <summary>
/// Everything stored for one item at the moment it became 已发送: kept in <c>outsource_items.last_sent_state</c> by every
/// send and every 无需通知 decision, and put back by <see cref="OutsourceItemService.RevertToSentAsync"/>.
/// </summary>
internal sealed class OutsourceRevertState
{
    public string? OutsourceDate { get; set; }
    public string? Remark { get; set; }
    public string? Status { get; set; }
    public string? TypeCode { get; set; }
    public int? Quantity { get; set; }
    public string? Customer { get; set; }
    public string? MachineModel { get; set; }
    public string? Supervisor { get; set; }
    public string? MechanicalOwner { get; set; }
    public string? ElectricalOwner { get; set; }
    public string? WorkOrderIssuedOn { get; set; }
    public string? BomOn { get; set; }
    public string? DrawingReleasedOn { get; set; }
    public string? OriginalDueDate { get; set; }
    public string? LatestDueDate { get; set; }
    public string? IpmsDueDate { get; set; }
    /// <summary>Stored custom values by field id.</summary>
    public Dictionary<ulong, string> Custom { get; set; } = [];
    public SpecState? Spec { get; set; }

    internal sealed class SpecState
    {
        public string SpecificationId { get; set; } = "";
        public string? SpecificationName { get; set; }
        public string WorkId { get; set; } = "";
        public string LabelJson { get; set; } = "";
        public bool Approved { get; set; }
        public string Fingerprint { get; set; } = "";
        public List<SpecFileState> Files { get; set; } = [];
    }

    internal sealed class SpecFileState
    {
        public int Sort { get; set; }
        public string FileName { get; set; } = "";
        public string Url { get; set; } = "";
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static string? Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The serialized state of each item, read inside the caller's transaction.</summary>
    internal static async Task<Dictionary<ulong, string>> CaptureAsync(YfDbContext context, IReadOnlyCollection<OutsourceItem> items, CancellationToken ct)
    {
        var ids = items.Select(x => x.Id).ToArray();
        var orders = items.Select(x => x.WorkOrderNo).ToArray();
        var values = (await context.OutsourceItemValues.AsNoTracking().Where(x => ids.Contains(x.ItemId)).ToArrayAsync(ct))
            .ToLookup(x => x.ItemId);
        var specs = await context.MesFunctionSpecs.AsNoTracking().Where(x => orders.Contains(x.WorkOrderNo)).ToDictionaryAsync(x => x.WorkOrderNo, ct);
        var files = (await context.MesFunctionSpecFiles.AsNoTracking().Where(x => orders.Contains(x.WorkOrderNo)).ToArrayAsync(ct))
            .ToLookup(x => x.WorkOrderNo);
        return items.ToDictionary(item => item.Id, item => JsonSerializer.Serialize(new OutsourceRevertState
        {
            OutsourceDate = Date(item.OutsourceDate), Remark = item.Remark, Status = item.Status, TypeCode = item.TypeCode,
            Quantity = item.Quantity, Customer = item.Customer, MachineModel = item.MachineModel, Supervisor = item.Supervisor,
            MechanicalOwner = item.MechanicalOwner, ElectricalOwner = item.ElectricalOwner,
            WorkOrderIssuedOn = Date(item.WorkOrderIssuedOn), BomOn = Date(item.BomOn), DrawingReleasedOn = Date(item.DrawingReleasedOn),
            OriginalDueDate = Date(item.OriginalDueDate), LatestDueDate = Date(item.LatestDueDate), IpmsDueDate = Date(item.IpmsDueDate),
            Custom = values[item.Id].ToDictionary(x => x.FieldId, x => x.Value),
            Spec = specs.TryGetValue(item.WorkOrderNo, out var spec) ? new SpecState
            {
                SpecificationId = spec.SpecificationId, SpecificationName = spec.SpecificationName, WorkId = spec.WorkId,
                LabelJson = spec.LabelJson, Approved = spec.Approved, Fingerprint = spec.Fingerprint,
                Files = files[item.WorkOrderNo].OrderBy(x => x.Sort)
                    .Select(x => new SpecFileState { Sort = x.Sort, FileName = x.FileName, Url = x.Url }).ToList(),
            } : null,
        }, Json));
    }

    internal static OutsourceRevertState? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<OutsourceRevertState>(json, Json); }
        catch (JsonException) { return null; }
    }

    internal static DateOnly? ParseDate(string? text) =>
        text is null ? null
        : DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
        : throw ApiException.Conflict($"无法还原日期「{text}」，请联系管理员");
}

public sealed partial class OutsourceItemService
{
    /// <summary>History value of the 发送状态 line a revert writes.</summary>
    internal const string RevertLabel = "回退到上次发送";

    /// <summary>
    /// Puts items back to how they were when they were last sent (or last marked 无需通知 after a send): every stored column,
    /// the custom values and the 功能规范书 version, then the item is 已发送 to the vendor that received that mail. The
    /// next IPMS sync still applies as usual. Items sent before the full state was kept are rebuilt from the change history.
    /// </summary>
    public async Task<OutsourceBatchResponse> RevertToSentAsync(CurrentUser actor, OutsourceRevertToSentRequest request, CancellationToken ct)
    {
        var versions = ValidateBatch(request.Items);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.View, OutsourcePermissions.RevertToSent);
        var locked = await LockAsync(context, actor.Id, versions, ct);
        foreach (var item in locked)
        {
            if (item.ClosedAt is not null) throw ApiException.Conflict($"工令 {item.WorkOrderNo} 已完成，不能回退");
            if (item.SendStatus is not (OutsourceSendStatuses.Sent or OutsourceSendStatuses.PendingNotice)
                || item.NotifiedVendorId is null || item.LastSentSnapshot is null)
                throw ApiException.Conflict($"工令 {item.WorkOrderNo} 没有已发送的状态可回退");
        }
        // A revert ends as "sent", which an item whose last notice failed has never been.
        var undelivered = await OutsourceMailWorker.UndeliveredItems(context, [.. locked.Select(x => x.Id)]).ToArrayAsync(ct);
        if (locked.FirstOrDefault(x => undelivered.Contains(x.Id)) is { } unreached)
            throw ApiException.Conflict($"工令 {unreached.WorkOrderNo} 上次发送失败，厂商没有收到，不能回退，请重新发送");
        var reference = await OutsourceReference.LoadAsync(context, ct);
        if (locked.FirstOrDefault(x => !reference.ActiveVendorIds.Contains(x.NotifiedVendorId!.Value)) is { } stopped)
            throw ApiException.Conflict($"工令 {stopped.WorkOrderNo} 上次发送的厂商已停用，不能回退");
        var scope = await OutsourceVendorScope.LoadAsync(context, actor.Id, ct);
        foreach (var item in locked) scope.Require(item.NotifiedVendorId);
        await reference.LoadValuesAsync(context, locked, ct);
        var layout = reference.Layout;
        var modifiedAt = await DbClock.UtcNowAsync(context, ct, 3);

        // Read once for the whole batch; a work order number is unique, so no two items share a specification.
        var ids = locked.Select(x => x.Id).ToArray();
        var orders = locked.Select(x => x.WorkOrderNo).ToArray();
        var storedValues = (await context.OutsourceItemValues.AsNoTracking().Where(x => ids.Contains(x.ItemId)).ToArrayAsync(ct)).ToLookup(x => x.ItemId);
        var specs = (await context.MesFunctionSpecs.AsNoTracking().Where(x => orders.Contains(x.WorkOrderNo)).ToArrayAsync(ct))
            .ToDictionary(x => x.WorkOrderNo, StringComparer.OrdinalIgnoreCase);
        var specFiles = (await context.MesFunctionSpecFiles.AsNoTracking().Where(x => orders.Contains(x.WorkOrderNo)).ToArrayAsync(ct))
            .ToLookup(x => x.WorkOrderNo, StringComparer.OrdinalIgnoreCase);
        var states = new Dictionary<ulong, OutsourceRevertState>(locked.Count);
        foreach (var item in locked)
            states[item.Id] = OutsourceRevertState.Parse(item.LastSentState) ?? await RebuildFromHistoryAsync(context, item, reference, ct);
        var replacedSpecs = locked.Where(x => SpecDiffers(specs.GetValueOrDefault(x.WorkOrderNo), specFiles[x.WorkOrderNo], states[x.Id].Spec))
            .Select(x => x.WorkOrderNo).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await context.OutsourceItemValues.Where(x => ids.Contains(x.ItemId)).ExecuteDeleteAsync(ct);
        if (replacedSpecs.Count > 0)
        {
            var replaced = replacedSpecs.ToArray();
            await context.MesFunctionSpecFiles.Where(x => replaced.Contains(x.WorkOrderNo)).ExecuteDeleteAsync(ct);
            await context.MesFunctionSpecs.Where(x => replaced.Contains(x.WorkOrderNo)).ExecuteDeleteAsync(ct);
        }
        var audits = new List<AuditWrite>(locked.Count);

        foreach (var chunk in locked.Chunk(RowsPerWrite))
        {
            foreach (var before in chunk)
            {
                var state = states[before.Id];
                var restoredVendor = before.NotifiedVendorId!.Value;
                var date = OutsourceRevertState.ParseDate(state.OutsourceDate) ?? before.OutsourceDate;
                var latestDue = OutsourceRevertState.ParseDate(state.LatestDueDate);
                var status = OutsourceItemStatuses.IsValid(state.Status) ? state.Status! : before.Status;
                var typeCode = state.TypeCode;
                var changes = AuditChange.OnlyChanged(
                    new AuditChange("outsourceDate", "外发日期", Text(before.OutsourceDate), Text(date)),
                    new AuditChange("vendor", "外发厂商", reference.VendorNames.GetValueOrDefault(before.VendorId), reference.VendorNames.GetValueOrDefault(restoredVendor)),
                    new AuditChange("typeCode", "外发类型", reference.Label(before.TypeCode), reference.Label(typeCode)),
                    new AuditChange("remark", "备注", before.Remark, state.Remark),
                    new AuditChange("status", "状态", OutsourceItemStatuses.Label(before.Status), OutsourceItemStatuses.Label(status)),
                    new AuditChange("customer", "客户", before.Customer, state.Customer),
                    new AuditChange("machineModel", "机型", before.MachineModel, state.MachineModel),
                    new AuditChange("supervisor", "机构课别", before.Supervisor, state.Supervisor),
                    new AuditChange("mechanicalOwner", "机构执行人", before.MechanicalOwner, state.MechanicalOwner),
                    new AuditChange("electricalOwner", "电控执行人", before.ElectricalOwner, state.ElectricalOwner),
                    new AuditChange("quantity", "数量", before.Quantity, state.Quantity),
                    new AuditChange("workOrderIssuedOn", "工令下发", Day(before.WorkOrderIssuedOn), state.WorkOrderIssuedOn),
                    new AuditChange("bomOn", "BOM时间", Day(before.BomOn), state.BomOn),
                    new AuditChange("drawingReleasedOn", "发图", Day(before.DrawingReleasedOn), state.DrawingReleasedOn),
                    new AuditChange("originalDueDate", "原始交期", Day(before.OriginalDueDate), state.OriginalDueDate),
                    new AuditChange("latestDueDate", "最新交期", Day(before.LatestDueDate), state.LatestDueDate),
                    new AuditChange("ipmsDueDate", "IPMS客户交期", Day(before.IpmsDueDate), state.IpmsDueDate));

                var customChanges = CustomValueChanges(layout, storedValues[before.Id], state.Custom);
                context.OutsourceItemValues.AddRange(state.Custom.Select(x => new OutsourceItemValue { ItemId = before.Id, FieldId = x.Key, Value = x.Value }));
                AuditChange[] specChange = replacedSpecs.Contains(before.WorkOrderNo)
                    ? RestoreSpec(context, before.WorkOrderNo, specs.GetValueOrDefault(before.WorkOrderNo), specFiles[before.WorkOrderNo].ToArray(), state.Spec, modifiedAt)
                    : [];
                AuditChange[] all =
                [
                    .. changes, .. customChanges, .. specChange,
                    new("sendStatus", "发送状态", OutsourceSendStatuses.Label(before.SendStatus), RevertLabel),
                ];
                OutsourceHistory.Add(context, before.Id, all, OutsourceHistory.Edit, actor.Id);
                audits.Add(new("OUTSOURCE_ITEM_REVERT_TO_SENT", "outsource_item", before.Id, new
                {
                    targetName = before.WorkOrderNo, changes = all,
                    sendStatus = OutsourceSendStatuses.Sent,
                    fromHistory = before.LastSentState is null ? true : (bool?)null,
                    batch = versions.Length > 1 ? versions.Length : (int?)null,
                }));

                context.OutsourceItems.Attach(before);
                before.OutsourceDate = date;
                before.VendorId = restoredVendor;
                before.TypeCode = typeCode;
                before.Remark = state.Remark;
                before.Status = status;
                before.Customer = state.Customer;
                before.MachineModel = state.MachineModel;
                before.Supervisor = state.Supervisor;
                before.MechanicalOwner = state.MechanicalOwner;
                before.ElectricalOwner = state.ElectricalOwner;
                before.Quantity = state.Quantity;
                before.WorkOrderIssuedOn = OutsourceRevertState.ParseDate(state.WorkOrderIssuedOn);
                before.BomOn = OutsourceRevertState.ParseDate(state.BomOn);
                before.DrawingReleasedOn = OutsourceRevertState.ParseDate(state.DrawingReleasedOn);
                before.OriginalDueDate = OutsourceRevertState.ParseDate(state.OriginalDueDate);
                before.LatestDueDate = latestDue;
                before.IpmsDueDate = OutsourceRevertState.ParseDate(state.IpmsDueDate);
                before.SendStatus = OutsourceSendStatuses.Sent;
                before.ModifiedBy = actor.Id;
                before.ModifiedAt = modifiedAt;
            }
            await context.SaveChangesAsync(ct);
        }
        await audit.WriteBatchAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id, audits, null, ct);
        var updated = await context.OutsourceItems.AsNoTracking().Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        var fresh = await OutsourceReference.LoadAsync(context, ct);
        fresh.RestrictArchives(await OutsourceVendorScope.LoadAsync(context, actor.Id, ct));
        var grants = await AccessService.PermissionCodesAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id, ct);
        await transaction.CommitAsync(ct);
        var order = versions.Select((x, index) => (x.Id, index)).ToDictionary(x => x.Id, x => x.index);
        return new(await fresh.JsonMarkedAsync(context, updated.OrderBy(x => order[x.Id]).ToArray(), grants, ct));
    }

    private static AuditChange[] CustomValueChanges(OutsourceFieldLayout layout, IEnumerable<OutsourceItemValue> current,
        IReadOnlyDictionary<ulong, string> wanted)
    {
        var stored = current.ToDictionary(x => x.FieldId, x => x.Value);
        return layout.Everything.Where(x => x.BuiltIn is null && stored.GetValueOrDefault(x.Field.Id) != wanted.GetValueOrDefault(x.Field.Id))
            .Select(x => new AuditChange(x.Key, x.Label,
                OutsourceFieldValues.Display(x.Field.DataType, stored.GetValueOrDefault(x.Field.Id)),
                OutsourceFieldValues.Display(x.Field.DataType, wanted.GetValueOrDefault(x.Field.Id)))).ToArray();
    }

    /// <summary>Whether the 功能规范书 listing is another version than the one kept with the last send.</summary>
    private static bool SpecDiffers(MesFunctionSpec? current, IEnumerable<MesFunctionSpecFile> files, OutsourceRevertState.SpecState? wanted)
    {
        if (current is null || wanted is null) return current is not null || wanted is not null;
        return wanted.Fingerprint != current.Fingerprint || wanted.SpecificationId != current.SpecificationId || wanted.WorkId != current.WorkId
            || !files.Select(x => x.Url).Order().SequenceEqual(wanted.Files.Select(x => x.Url).Order());
    }

    /// <summary>
    /// Puts the 功能规范书 listing back: the replaced version is archived with its cached files, as a sync does, and the
    /// restored one fetches its files again on the next open. A null state means the work order had none when it was sent.
    /// The caller has already deleted the replaced rows and saves the context.
    /// </summary>
    private static AuditChange[] RestoreSpec(YfDbContext context, string workOrderNo, MesFunctionSpec? current,
        MesFunctionSpecFile[] currentFiles, OutsourceRevertState.SpecState? wanted, DateTime now)
    {
        if (current is not null) OutsourceFunctionSpecService.Archive(context, current, currentFiles, now);
        if (wanted is not null)
        {
            context.MesFunctionSpecs.Add(new MesFunctionSpec
            {
                WorkOrderNo = workOrderNo, SpecificationId = wanted.SpecificationId, SpecificationName = wanted.SpecificationName,
                WorkId = wanted.WorkId, LabelJson = wanted.LabelJson, Approved = wanted.Approved, Fingerprint = wanted.Fingerprint,
                FetchedAt = now,
            });
            context.MesFunctionSpecFiles.AddRange(wanted.Files.Select(file => new MesFunctionSpecFile
            {
                WorkOrderNo = workOrderNo, Sort = file.Sort, FileName = file.FileName, Url = file.Url,
            }));
        }
        return [new AuditChange(OutsourceBuiltInFields.FunctionSpecKey, OutsourceBuiltInFields.FunctionSpecLabel,
            current?.SpecificationName, wanted?.SpecificationName)];
    }

    /// <summary>
    /// For items sent before the full state was kept: start from today's values and undo, newest first, every recorded
    /// change made after the last send (or the last 无需通知 after it). Changes the history cannot undo (a value cut at
    /// 500 characters, columns it never recorded) stay as they are.
    /// </summary>
    private static async Task<OutsourceRevertState> RebuildFromHistoryAsync(YfDbContext context, OutsourceItem item,
        OutsourceReference reference, CancellationToken ct)
    {
        var skipped = await context.OutsourceItemChanges.AsNoTracking()
            .Where(x => x.ItemId == item.Id && x.Field == "sendStatus" && x.NewValue == SkipNoticeLabel)
            .OrderByDescending(x => x.ChangedAt).Select(x => (DateTime?)x.ChangedAt).FirstOrDefaultAsync(ct);
        var since = new[] { item.LastSentAt, skipped }.Where(x => x is not null).Select(x => x!.Value).DefaultIfEmpty(DateTime.MinValue).Max();
        var changes = await context.OutsourceItemChanges.AsNoTracking()
            .Where(x => x.ItemId == item.Id && x.ChangedAt > since)
            .OrderByDescending(x => x.ChangedAt).ThenByDescending(x => x.Id).ToArrayAsync(ct);

        var captured = await OutsourceRevertState.CaptureAsync(context, [item], ct);
        var state = OutsourceRevertState.Parse(captured[item.Id])!;
        var customKeys = reference.Layout.Everything.Where(x => x.BuiltIn is null).ToDictionary(x => x.Key, x => x.Field);
        foreach (var change in changes)
        {
            var key = change.Field.StartsWith("fallback:", StringComparison.Ordinal) ? change.Field["fallback:".Length..] : change.Field;
            var old = change.OldValue;
            switch (key)
            {
                case "outsourceDate": state.OutsourceDate = old ?? state.OutsourceDate; break;
                case "remark": state.Remark = old; break;
                case "status": state.Status = StatusCode(old) ?? state.Status; break;
                case "typeCode": state.TypeCode = old is null ? null : OutsourceReference.Normalize(old); break;
                case "quantity": state.Quantity = int.TryParse(old, NumberStyles.Integer, CultureInfo.InvariantCulture, out var quantity) ? quantity : null; break;
                case "customer": state.Customer = old; break;
                case "machineModel": state.MachineModel = old; break;
                case "supervisor": state.Supervisor = old; break;
                case "mechanicalOwner": state.MechanicalOwner = old; break;
                case "electricalOwner": state.ElectricalOwner = old; break;
                case "workOrderIssuedOn": state.WorkOrderIssuedOn = old; break;
                case "bomOn": state.BomOn = old; break;
                case "drawingReleasedOn": state.DrawingReleasedOn = old; break;
                case "originalDueDate": state.OriginalDueDate = old; break;
                case "latestDueDate": state.LatestDueDate = old; break;
                case "ipmsDueDate": state.IpmsDueDate = old; break;
                default:
                    if (customKeys.TryGetValue(key, out var field))
                    {
                        var raw = field.DataType == OutsourceFieldTypes.Boolean ? old switch { "是" => "true", "否" => "false", _ => old } : old;
                        if (string.IsNullOrEmpty(raw)) state.Custom.Remove(field.Id); else state.Custom[field.Id] = raw;
                    }
                    break;
            }
        }
        // A specification replaced after the send comes back from the earliest archived version.
        var revision = await context.MesFunctionSpecRevisions.AsNoTracking()
            .Where(x => x.WorkOrderNo == item.WorkOrderNo && x.ArchivedAt > since).OrderBy(x => x.ArchivedAt).FirstOrDefaultAsync(ct);
        if (revision is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(revision.Snapshot);
                if (document.RootElement.TryGetProperty("Spec", out var spec) && spec.ValueKind == JsonValueKind.Object)
                {
                    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    state.Spec = spec.Deserialize<OutsourceRevertState.SpecState>(options);
                    if (state.Spec is not null && document.RootElement.TryGetProperty("Files", out var files) && files.ValueKind == JsonValueKind.Array)
                        state.Spec.Files = files.Deserialize<List<OutsourceRevertState.SpecFileState>>(options) ?? [];
                }
            }
            catch (JsonException) { /* an unreadable archive leaves the current version in place */ }
        }
        return state;
    }

    private static string? Day(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? StatusCode(string? label) =>
        new[] { OutsourceItemStatuses.Normal, OutsourceItemStatuses.Paused, OutsourceItemStatuses.Cancelled }
            .FirstOrDefault(code => OutsourceItemStatuses.Label(code) == label);
}
