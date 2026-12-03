using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Outsource;

/// <summary>Builds the per-vendor contact sheet workbook in the Excel layout: 项目 | 内部窗口 | 内部主管 | 群聊名 | 串接工作 | 厂商窗口 | 厂商主管 | 备注.</summary>
internal static class OutsourceSheetExport
{
    internal sealed record Line(
        string Project, string InternalNote, string GroupChat, string Remark, int MergeUp,
        string InternalWindow, string InternalManager, string VendorWindow, string VendorManager, string VendorProject = "", string Handoff = "");

    /// <summary>The prefix that marks the 表头说明 row (the line right under the header); the import reads it back.</summary>
    internal const string HeaderNotePrefix = "表头说明：";

    private static readonly (string Field, int Column, Func<Line, string> Text)[] MergeColumns =
    [
        ("project", 0, l => l.Project),
        ("internalWindow", 1, l => l.InternalWindow),
        ("internalManager", 2, l => l.InternalManager),
        ("groupChat", 3, l => l.GroupChat),
        ("handoff", 4, l => l.Handoff),
        ("vendorWindow", 5, l => l.VendorWindow),
        ("vendorManager", 6, l => l.VendorManager),
        ("remark", 7, l => l.Remark),
        ("internalNote", 8, l => l.InternalNote),
        ("vendorProject", 9, l => l.VendorProject),
    ];

    internal static byte[] Build(string vendorName, string headerNote, IReadOnlyList<Line> lines, bool includeInternalNote)
    {
        string[] headers = includeInternalNote
            ? ["项目", "窗口", "主管", "群聊名", "串接工作", "窗口", "主管", "备注", "内部备注", "厂商项目名"]
            : ["项目", "窗口", "主管", "群聊名", "串接工作", "窗口", "主管", "备注"];
        var rows = new List<XlsxRow>(lines.Count + 1);
        var merges = new List<XlsxMerge>();
        var hasNote = !string.IsNullOrWhiteSpace(headerNote);
        if (hasNote)
        {
            var cells = new string?[headers.Length];
            cells[0] = HeaderNotePrefix + headerNote.Trim();
            rows.Add(new XlsxRow(cells));
            merges.Add(new XlsxMerge(2, 0, 2, headers.Length - 1));
        }
        var first = hasNote ? 3 : 2;
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            string?[] cells = [
                l.Project,
                l.InternalWindow,
                l.InternalManager,
                l.GroupChat,
                l.Handoff,
                l.VendorWindow,
                l.VendorManager,
                l.Remark,
            ];
            rows.Add(new XlsxRow(includeInternalNote ? [.. cells, l.InternalNote, l.VendorProject] : cells));
        }
        foreach (var (field, column, text) in MergeColumns)
        {
            if (column >= headers.Length) continue;
            var bit = ContactCells.Bit(field);
            var start = 0;
            for (var i = 1; i <= lines.Count; i++)
            {
                var continues = i < lines.Count && (lines[i].MergeUp & bit) != 0 && text(lines[i]) == text(lines[i - 1]);
                if (continues) continue;
                if (i - start > 1) merges.Add(new XlsxMerge(first + start, column, first + i - 1, column));
                start = i;
            }
        }
        double[] widths = includeInternalNote ? [14, 24, 24, 20, 56, 24, 24, 28, 28, 18] : [14, 24, 24, 20, 56, 24, 24, 28];
        return SimpleXlsx.Write(SheetName(vendorName), headers, rows, widths, merges, gridBorders: true,
            centeredColumns: new HashSet<int> { 0 });
    }

    internal static string SheetName(string vendorName)
    {
        var invalid = new[] { '\\', '/', '?', '*', '[', ']', ':' };
        var cleaned = new string(vendorName.Where(ch => !invalid.Contains(ch)).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "对接联络表";
        return cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }
}
