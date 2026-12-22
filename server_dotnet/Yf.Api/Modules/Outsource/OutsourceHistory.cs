using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.Outsource;

/// <summary>Field labels and writers for <c>outsource_item_changes</c>.</summary>
internal static class OutsourceHistory
{
    internal const string Edit = "EDIT";
    internal const string IpmsImport = "IPMS_IMPORT";
    internal const string IpmsScheduled = "IPMS_SCHEDULED";
    internal const string IpmsManual = "IPMS_MANUAL";
    /// <summary>BOM时间 / 发图 written by their Excel import.</summary>
    internal const string DateImport = "DATE_IMPORT";
    /// <summary>The work order itself being imported (its first history line).</summary>
    internal const string Import = "IMPORT";
    internal const string ImportedText = "新增工令";
    /// <summary>Filled in by the vendor in the portal; the change records the account and its signature.</summary>
    internal const string Vendor = "VENDOR";
    private const int MaximumValueLength = 500;

    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["outsourceDate"] = "外发日期", ["vendor"] = "外发厂商", ["remark"] = "备注", ["status"] = "状态",
        ["customer"] = "客户", ["machineModel"] = "机型", ["supervisor"] = "机构课别",
        ["mechanicalOwner"] = "机构执行人", ["electricalOwner"] = "电控执行人", ["workOrderIssuedOn"] = "工令下发",
        ["bomOn"] = "BOM时间", ["drawingReleasedOn"] = "发图", ["typeCode"] = "外发类型", ["quantity"] = "数量",
        ["latestDueDate"] = "最新交期", ["originalDueDate"] = "原始交期", ["ipmsDueDate"] = "IPMS客户交期", ["completed"] = "完成状态", ["sendStatus"] = "发送状态", ["imported"] = "导入",
        [OutsourceBuiltInFields.ElectricalHandoffKey] = OutsourceBuiltInFields.ElectricalHandoffLabel,
        [OutsourceBuiltInFields.FilesKey] = OutsourceBuiltInFields.FilesLabel,
        [OutsourceBuiltInFields.FunctionSpecKey] = OutsourceBuiltInFields.FunctionSpecLabel,
    };

    internal static string Label(string field) => Labels.GetValueOrDefault(field, field);

    internal static void Add(YfDbContext context, ulong itemId, IEnumerable<AuditChange> changes, string source, ulong? actorUserId,
        ulong? oemAccountId = null, string? signerName = null)
    {
        static string? Value(object? value) => value switch
        {
            null => null,
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() is { Length: > MaximumValueLength } text ? text[..MaximumValueLength] : value.ToString(),
        };
        context.OutsourceItemChanges.AddRange(changes.Select(change => new OutsourceItemChange
        {
            ItemId = itemId, Field = change.Field, OldValue = Value(change.Before), NewValue = Value(change.After),
            Source = source, ActorUserId = actorUserId, ActorOemAccountId = oemAccountId, SignerName = signerName,
        }));
    }
}

/// <summary>Writes custom field values: a null value deletes the row (empty), anything else replaces it.</summary>
internal static class OutsourceItemValues
{
    /// <summary>Several items at once; an item and field pair may appear only once. Saves the context, including pending history rows.</summary>
    internal static async Task WriteManyAsync(YfDbContext context, IReadOnlyCollection<(ulong ItemId, ulong FieldId, string? Value)> values, CancellationToken ct)
    {
        foreach (var field in values.GroupBy(x => x.FieldId))
        {
            var fieldId = field.Key;
            var itemIds = field.Select(x => x.ItemId).ToArray();
            await context.OutsourceItemValues.Where(x => x.FieldId == fieldId && itemIds.Contains(x.ItemId)).ExecuteDeleteAsync(ct);
        }
        context.OutsourceItemValues.AddRange(values.Where(x => x.Value is not null)
            .Select(x => new OutsourceItemValue { ItemId = x.ItemId, FieldId = x.FieldId, Value = x.Value! }));
        await context.SaveChangesAsync(ct);
    }
}
