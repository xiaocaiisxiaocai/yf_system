using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.Outsource;

/// <summary>Type dictionary, vendor mapping and vendor names, loaded once per request to resolve items.</summary>
internal sealed class OutsourceReference
{
    private readonly Dictionary<string, (ulong Id, string Code, string Name)> types;
    private readonly HashSet<(ulong TypeId, ulong VendorId)> mapping;
    // The current work order and the original transfer may belong to different vendors.
    internal ulong[]? ArchiveVendors { get; private set; }
    internal void RestrictArchives(OutsourceVendorScope scope) => ArchiveVendors = scope.All ? null : scope.VendorIds;
    public IReadOnlyDictionary<ulong, string> VendorNames { get; }
    public IReadOnlySet<ulong> ActiveVendorIds { get; }
    /// <summary>Active vendors an administrator switched 转迅得电控 on for.</summary>
    private readonly HashSet<ulong> electricalHandoffVendorIds;
    /// <summary>客户全称 → 简称, keyed by <see cref="OutsourceSettingsService.CustomerKey"/>.</summary>
    private readonly Dictionary<string, string> customerShortNames;
    /// <summary>The same key → the full name as stored in the table.</summary>
    private readonly Dictionary<string, string> customerFullNames;
    /// <summary>The configured columns (外协清单契约 → 栏位设定).</summary>
    public OutsourceFieldLayout Layout { get; }
    /// <summary>Custom values for the items loaded in this request.</summary>
    private readonly Dictionary<ulong, Dictionary<string, string?>> values = [];
    /// <summary>功能规范书 names by work order for the items loaded in this request.</summary>
    private readonly Dictionary<string, string> specNames = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? archiveTime;

    // A retention deadline can pass between filtering, counting and rendering the archive indicator.
    public async Task<DateTime> ArchiveTimeAsync(YfDbContext db, CancellationToken ct) =>
        archiveTime ??= await DbClock.UtcNowAsync(db, ct, 3);

    private OutsourceReference(Dictionary<string, (ulong, string, string)> types, HashSet<(ulong, ulong)> mapping,
        Dictionary<ulong, string> vendorNames, HashSet<ulong> activeVendorIds, HashSet<ulong> electricalHandoffVendorIds,
        Dictionary<string, (string FullName, string ShortName)> customerShortNames, OutsourceFieldLayout layout)
    {
        this.types = types; this.mapping = mapping; VendorNames = vendorNames; ActiveVendorIds = activeVendorIds; this.electricalHandoffVendorIds = electricalHandoffVendorIds; Layout = layout;
        this.customerShortNames = customerShortNames.ToDictionary(x => x.Key, x => x.Value.ShortName, StringComparer.Ordinal);
        customerFullNames = customerShortNames.ToDictionary(x => x.Key, x => x.Value.FullName, StringComparer.Ordinal);
    }

    public string[] CustomersWithShortNameContaining(string keyword) =>
        customerFullNames.Where(x => customerShortNames[x.Key].Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Value).ToArray();

    /// <summary>The short name the list shows for a customer; the full name when the table has none.</summary>
    public string? CustomerShown(string? fullName) =>
        !string.IsNullOrWhiteSpace(fullName) && customerShortNames.TryGetValue(OutsourceSettingsService.CustomerKey(fullName), out var shortName)
            ? shortName : fullName;

    public static async Task<OutsourceReference> LoadAsync(YfDbContext context, CancellationToken ct, bool lockImportFields = false)
    {
        // Only active types match; a disabled type behaves like an unknown one until it is re-enabled.
        var types = await context.OutsourceTypes.AsNoTracking().Where(x => x.Status == AccountStatuses.Active)
            .Select(x => new { x.Id, x.Code, x.Name }).ToArrayAsync(ct);
        var mapping = await context.OutsourceTypeVendors.AsNoTracking().Select(x => new { x.TypeId, x.VendorId }).ToArrayAsync(ct);
        var vendors = await context.OemCompanies.AsNoTracking().Select(x => new { x.Id, x.Name, x.Status, x.AllowElectricalHandoff }).ToArrayAsync(ct);
        var aliases = await context.OutsourceCustomerAliases.AsNoTracking().Select(x => new { x.FullName, x.ShortName }).ToArrayAsync(ct);
        var layout = await OutsourceFieldLayout.LoadAsync(context, ct, lockForImport: lockImportFields);
        return new(types.ToDictionary(x => Normalize(x.Code)!, x => (x.Id, x.Code, x.Name)),
            mapping.Select(x => (x.TypeId, x.VendorId)).ToHashSet(),
            vendors.ToDictionary(x => x.Id, x => x.Name),
            vendors.Where(x => x.Status == AccountStatuses.Active).Select(x => x.Id).ToHashSet(),
            vendors.Where(x => x.Status == AccountStatuses.Active && x.AllowElectricalHandoff).Select(x => x.Id).ToHashSet(),
            aliases.GroupBy(x => OutsourceSettingsService.CustomerKey(x.FullName))
                .ToDictionary(x => x.Key, x => (x.First().FullName, x.First().ShortName), StringComparer.Ordinal), layout);
    }

    /// <summary>Batch-loads the stored custom fields for a set of items.</summary>
    public async Task LoadValuesAsync(YfDbContext context, IReadOnlyCollection<OutsourceItem> items, CancellationToken ct)
    {
        var missing = items.Where(item => !values.ContainsKey(item.Id)).ToArray();
        if (missing.Length == 0) return;
        foreach (var item in missing) values[item.Id] = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (workOrderNo, name) in await OutsourceFunctionSpecService.NamesAsync(context, missing.Select(x => x.WorkOrderNo), ct))
            specNames[workOrderNo] = name;
        var keys = Layout.Everything.Where(x => x.BuiltIn is null).ToDictionary(x => x.Field.Id, x => x.Key);
        if (keys.Count == 0) return;
        var ids = missing.Select(item => item.Id).ToArray();
        var rows = await context.OutsourceItemValues.AsNoTracking().Where(x => ids.Contains(x.ItemId)).ToArrayAsync(ct);
        foreach (var row in rows)
        {
            if (keys.TryGetValue(row.FieldId, out var key)) values[row.ItemId][key] = row.Value;
        }
    }

    /// <summary>Drops loaded values after a write, so the next <see cref="LoadValuesAsync"/> reads them again.</summary>
    public void ForgetValues(IEnumerable<ulong> itemIds)
    {
        foreach (var id in itemIds) values.Remove(id);
    }

    /// <summary>The stored custom values of a loaded item by field key.</summary>
    public IReadOnlyDictionary<string, string?> ValuesOf(ulong itemId) =>
        values.TryGetValue(itemId, out var found) ? found : new Dictionary<string, string?>(StringComparer.Ordinal);

    /// <summary>The active custom values the list shows, by field key.</summary>
    private Dictionary<string, string?> ActiveValuesOf(ulong itemId)
    {
        var stored = ValuesOf(itemId);
        return Layout.Columns.Where(x => x.BuiltIn is null)
            .ToDictionary(x => x.Key, x => stored.GetValueOrDefault(x.Key), StringComparer.Ordinal);
    }

    /// <summary>IPMS may report "OEMA" or "OEMA【进料+制造】"; both resolve to the dictionary code.</summary>
    internal static string? Normalize(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        var bracket = value.IndexOf('【', StringComparison.Ordinal);
        if (bracket > 0) value = value[..bracket].Trim();
        return value.ToUpperInvariant();
    }

    public (ulong Id, string Code, string Name)? Find(string? raw) =>
        Normalize(raw) is { } key && types.TryGetValue(key, out var type) ? type : null;

    public bool AllowsElectricalHandoff(ulong vendorId) => electricalHandoffVendorIds.Contains(vendorId);

    /// <summary>The vendors with the 转迅得电控 switch on (an array so an EF filter can translate Contains).</summary>
    public ulong[] HandoffVendorIds => [.. electricalHandoffVendorIds];

    public string Match(string? rawType, ulong vendorId) => Find(rawType) is not { } type
        ? OutsourceMatchStates.UnknownType
        : mapping.Contains((type.Id, vendorId)) ? OutsourceMatchStates.Ok : OutsourceMatchStates.VendorMismatch;

    public string? Label(string? rawType) => Find(rawType) is { } type
        ? OutsourceSettingsService.Label(type.Code, type.Name) : rawType?.Trim();

    public string? CodeOf(ulong typeId) => types.Values.Where(x => x.Id == typeId).Select(x => x.Code).FirstOrDefault();

    /// <summary>
    /// Responses for the list screens. An item never mailed to its current vendor has nothing to compare with, so the
    /// fields purchasing edited by hand are marked instead; once it is mailed, the comparison with that mail takes over.
    /// </summary>
    public async Task<OutsourceItemResponse[]> JsonMarkedAsync(YfDbContext context, IReadOnlyList<OutsourceItem> items, string[] grants, CancellationToken ct)
    {
        await LoadValuesAsync(context, items, ct);
        var responses = items.Select(Json).ToArray();
        // Who imported and who last edited each row, by name.
        var userIds = items.SelectMany(x => new[] { x.CreatedBy, x.ModifiedBy }).OfType<ulong>().Distinct().ToArray();
        var names = userIds.Length == 0 ? [] : await context.Users.AsNoTracking().Where(x => userIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.RealName, ct);
        var byId = items.ToDictionary(x => x.Id);
        var counts = grants.Contains(OutsourcePermissions.FileView)
            ? await OutsourceFiles.CountsAsync(context, byId.Keys, null, ct, archiveTime, ArchiveVendors) : [];
        var showSpec = OutsourceFieldLayout.CanRead(OutsourceBuiltInFields.FunctionSpecKey, grants);
        responses = responses.Select(response => response with
        {
            FunctionSpec = showSpec ? response.FunctionSpec : null,
            ImportedBy = byId[response.Id].CreatedBy is { } importer ? names.GetValueOrDefault(importer) : null,
            ModifiedBy = byId[response.Id].ModifiedBy is { } editor ? names.GetValueOrDefault(editor) : null,
            FileCount = counts.GetValueOrDefault(response.Id).FileCount,
            PurgedFileCount = counts.GetValueOrDefault(response.Id).PurgedFileCount,
        }).ToArray();
        var unsent = items.Where(x => x.NotifiedVendorId != x.VendorId || x.LastSentSnapshot is null).Select(x => x.Id).ToArray();
        if (unsent.Length == 0) return responses;
        var edits = await context.OutsourceItemChanges.AsNoTracking()
            // Changes made by hand mark the cell: list edits and the BOM时间/发图 import (not IPMS syncs).
            .Where(x => unsent.Contains(x.ItemId) && (x.Source == OutsourceHistory.Edit || x.Source == OutsourceHistory.DateImport))
            .Select(x => new { x.Id, x.ItemId, x.Field, x.NewValue }).ToArrayAsync(ct);
        // A sender's "no notice needed" is a new baseline: only edits made after it are marked.
        var skipped = edits.Where(x => x.Field == "sendStatus" && x.NewValue == OutsourceItemService.SkipNoticeLabel)
            .GroupBy(x => x.ItemId).ToDictionary(x => x.Key, x => x.Max(change => change.Id));
        // As for mailed items, only columns set to notify on change are marked.
        var noticeKeys = Layout.NoticeKeys;
        var edited = edits.Where(x => x.Field is not ("sendStatus" or "completed") && x.Id > skipped.GetValueOrDefault(x.ItemId))
            .Select(x => new { x.ItemId, Key = OutsourceItemService.ColumnKey(x.Field) })
            .Where(x => noticeKeys.Contains(x.Key))
            .ToLookup(x => x.ItemId, x => x.Key);
        return responses.Select(response => edited[response.Id].Any()
            ? response with { ChangedFields = [.. edited[response.Id].Distinct()] } : response).ToArray();
    }

    public OutsourceItemResponse Json(OutsourceItem item) =>
        Describe(item, ActiveValuesOf(item.Id)).Marked(item, Layout);

    public OutsourceItemResponse Describe(OutsourceItem item, IReadOnlyDictionary<string, string?> custom) => new(
        item.Id, item.SerialNo, item.WorkOrderNo, item.OutsourceDate, item.VendorId, VendorNames.GetValueOrDefault(item.VendorId) ?? "",
        CustomerShown(item.Customer), item.MachineModel, item.Supervisor, item.MechanicalOwner, item.ElectricalOwner,
        item.WorkOrderIssuedOn, item.BomOn, item.DrawingReleasedOn,
        item.TypeCode, Find(item.TypeCode)?.Id, Label(item.TypeCode), item.Quantity, item.OriginalDueDate, item.LatestDueDate,
        item.Remark, item.Status, item.SendStatus, Match(item.TypeCode, item.VendorId), item.ClosedAt is not null,
        item.IpmsSyncedAt, item.UpdatedAt, item.ElectricalHandoff,
        item.ElectricalHandoffAt is { } handoffAt ? DateTime.SpecifyKind(handoffAt, DateTimeKind.Utc) : null, item.ElectricalHandoffSigner,
        null, null, CreatedAtOf(item), null, item.ModifiedAt, item.Customer,
        custom, HandoffNotOpened: !AllowsElectricalHandoff(item.VendorId), FunctionSpec: specNames.GetValueOrDefault(item.WorkOrderNo));

    private static DateTime? CreatedAtOf(OutsourceItem item) => item.CreatedBy is null ? null : item.CreatedAt;
}
