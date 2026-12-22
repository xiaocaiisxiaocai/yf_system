using System.Globalization;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// The outsourcing-list columns, shared by the export, vendor mail bodies and attachments, and the "as last sent"
/// snapshot, so the same field is compared and highlighted everywhere.
/// </summary>
internal static class OutsourceChangeMarks
{
    /// <summary>
    /// Marks the columns that differ from the last mail to the item's current vendor (none before it was ever sent).
    /// Only the columns set to notify on change are compared: a column whose notice is off is never marked.
    /// </summary>
    internal static OutsourceItemResponse Marked(this OutsourceItemResponse response, OutsourceItem item, OutsourceFieldLayout layout)
    {
        var snapshot = LastNoticeValues(item);
        if (snapshot is null) return response;
        var noticeKeys = layout.NoticeKeys;
        return response with
        {
            ChangedFields = [.. OutsourceWorkbook.Changed(response, snapshot, [.. layout.MailWorkbookFields().Where(x => noticeKeys.Contains(x.Key))])],
        };
    }

    internal static Dictionary<string, string?>? LastNoticeValues(OutsourceItem item)
    {
        if (item.NotifiedVendorId != item.VendorId || item.LastSentSnapshot is not { } json) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string?>>(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }
}

internal static class OutsourceWorkbook
{
    internal enum Purpose { InternalExport, VendorExport, MailAttachment }

    /// <summary>Appended to the 工令 cell of an internal export when IPMS has no data for it yet.</summary>
    internal const string UnsyncedSuffix = "（待同步）";

    internal sealed record Field(string Key, string Header, double Width, Func<OutsourceItemResponse, string?> Value);

    /// <summary>Columns of the vendor mail body table.</summary>
    internal static readonly string[] MailBodyKeys = ["workOrderNo", "customer", "machineModel", "type", "quantity", "latestDueDate", "status", "remark"];

    internal static XlsxFill RowFill(string status) => status switch
    {
        OutsourceItemStatuses.Paused => XlsxFill.Red,
        OutsourceItemStatuses.Cancelled => XlsxFill.PaleYellow,
        _ => XlsxFill.Green,
    };

    /// <summary>Values of the vendor columns as mailed; stored per item and compared at the next send.</summary>
    internal static Dictionary<string, string?> Snapshot(OutsourceItemResponse item, IReadOnlyList<Field> fields) =>
        fields.ToDictionary(field => field.Key, field => field.Value(item), StringComparer.Ordinal);

    /// <summary>
    /// Stored by migration in place of the 机构课别 name that snapshots held before the column became 上级主管: no real baseline,
    /// so it never counts as a change and the next IPMS sync replaces it with the current supervisor.
    /// </summary>
    internal const string LegacyBaseline = "~legacy-section~";

    /// <summary>Keys whose value differs from the snapshot; empty when there is no snapshot.</summary>
    internal static IReadOnlySet<string> Changed(OutsourceItemResponse item, IReadOnlyDictionary<string, string?>? snapshot, IReadOnlyList<Field> fields)
    {
        if (snapshot is null) return new HashSet<string>(StringComparer.Ordinal);
        return fields.Where(field => !snapshot.TryGetValue(field.Key, out var before)
                || (before != field.Value(item) && before != LegacyBaseline))
            .Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
    }

    /// <param name="changed">Per item id, the changed field keys (yellow cells); null for none.</param>
    /// <param name="columns">The configured columns for the export or attachment.</param>
    /// <param name="purpose">Downloads number the filtered rows in order. Mail retains the stored serial number.</param>
    internal static byte[] Build(IReadOnlyList<OutsourceItemResponse> items, IReadOnlyDictionary<ulong, IReadOnlySet<string>>? changed,
        IReadOnlyList<Field> columns, Purpose purpose = Purpose.InternalExport)
    {
        var fields = columns.ToArray();
        var headers = new[] { "序号" }.Concat(fields.Select(field => field.Header)).ToArray();
        var widths = new[] { 6d }.Concat(fields.Select(field => field.Width)).ToArray();
        var rows = items.Select((item, index) =>
        {
            var keys = changed?.GetValueOrDefault(item.Id);
            var highlighted = keys is null ? null : fields.Select((field, column) => (field, column))
                .Where(x => keys.Contains(x.field.Key)).Select(x => x.column + 1).ToHashSet();
            var number = purpose == Purpose.MailAttachment ? item.SerialNo : (uint)(index + 1);
            // Internal downloads only: an open work order IPMS has no data for yet is gray and says so in its own cell,
            // as the orange dot in the list does. Vendors never see this internal state.
            var unsynced = purpose == Purpose.InternalExport && item.IpmsSyncedAt is null && !item.Closed;
            var cells = fields.Select(field => field.Value(item)).ToArray();
            Dictionary<int, XlsxFill>? own = null;
            if (unsynced)
            {
                var column = Array.FindIndex(fields, field => field.Key == "workOrderNo");
                if (column >= 0)
                {
                    cells[column] += UnsyncedSuffix;
                    own = new() { [column + 1] = XlsxFill.Gray };
                }
            }
            return new XlsxRow([number.ToString(CultureInfo.InvariantCulture), .. cells], RowFill(item.Status), highlighted, CellFills: own);
        }).ToArray();
        return SimpleXlsx.Write("外协清单", headers, rows, widths, table: true);
    }
}
