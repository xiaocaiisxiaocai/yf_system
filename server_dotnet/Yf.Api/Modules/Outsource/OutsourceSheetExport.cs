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

    internal static string[] SheetNames(IReadOnlyList<string> names)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new string[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var cleaned = SheetName(names[i]);
            var candidate = cleaned;
            var n = 2;
            while (!used.Add(candidate))
            {
                var suffix = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var stem = cleaned.Length + suffix.Length > 31 ? cleaned[..(31 - suffix.Length)] : cleaned;
                candidate = stem + suffix;
                n++;
            }
            result[i] = candidate;
        }
        return result;
    }

    internal static byte[] BuildDepartments(OutsourceVendorSheetResponse sheet, bool preferVendorProject = false)
    {
        var departments = sheet.Departments;
        if (departments.Length == 0)
            return SimpleXlsx.WriteMany([new SimpleXlsx.XlsxSheet(SheetName(sheet.VendorName), ["对接联络表"], [])], gridBorders: true);
        var names = SheetNames(departments.Select(d => d.Name).ToArray());
        var pages = new SimpleXlsx.XlsxSheet[departments.Length];
        for (var i = 0; i < departments.Length; i++)
            pages[i] = DepartmentSheet(names[i], departments[i], preferVendorProject);
        return SimpleXlsx.WriteMany(pages, gridBorders: true);
    }

    private static SimpleXlsx.XlsxSheet DepartmentSheet(string name, OutsourceContactDepartmentResponse department, bool preferVendorProject)
    {
        var internalColumns = department.InternalColumns;
        var vendorColumns = department.VendorColumns;
        var width = internalColumns.Length + 1 + vendorColumns.Length;
        var titles = new string[width];
        titles[0] = department.InternalTitle;
        if (vendorColumns.Length > 0) titles[internalColumns.Length + 1] = department.VendorTitle;
        var names = new string?[width];
        for (var i = 0; i < internalColumns.Length; i++) names[i] = internalColumns[i].Name;
        for (var i = 0; i < vendorColumns.Length; i++) names[internalColumns.Length + 1 + i] = vendorColumns[i].Name;
        var note = new string?[width];
        note[0] = HeaderNotePrefix + department.HeaderNote.Trim();
        if (vendorColumns.Length > 0) note[internalColumns.Length + 1] = HeaderNotePrefix + department.VendorHeaderNote.Trim();
        var rows = new List<XlsxRow> { new(names), new(note) };
        foreach (var row in department.Rows)
        {
            var cells = new string?[width];
            for (var i = 0; i < internalColumns.Length; i++)
            {
                var text = row.Cells.SingleOrDefault(c => c.ColumnId == internalColumns[i].Id)?.Text ?? "";
                if (preferVendorProject && internalColumns[i].Kind == "project")
                {
                    var vendorProject = vendorColumns.FirstOrDefault(c => c.Kind == "vendorProject");
                    var vendorText = vendorProject is null ? "" : row.Cells.SingleOrDefault(c => c.ColumnId == vendorProject.Id)?.Text ?? "";
                    if (vendorText.Length > 0) text = vendorText;
                }
                cells[i] = text;
            }
            for (var i = 0; i < vendorColumns.Length; i++)
                cells[internalColumns.Length + 1 + i] = row.Cells.SingleOrDefault(c => c.ColumnId == vendorColumns[i].Id)?.Text ?? "";
            rows.Add(new XlsxRow(cells));
        }
        var merges = new List<XlsxMerge>();
        if (internalColumns.Length > 1) merges.Add(new XlsxMerge(1, 0, 1, internalColumns.Length - 1));
        if (vendorColumns.Length > 1) merges.Add(new XlsxMerge(1, internalColumns.Length + 1, 1, width - 1));
        AddCellMerges(merges, department.Rows, internalColumns, 0);
        AddCellMerges(merges, department.Rows, vendorColumns, internalColumns.Length + 1);
        return new SimpleXlsx.XlsxSheet(name, titles, rows, null, merges);
    }

    /// <summary>
    /// Merged rectangles of one side. A cell marked merged-up/merged-left belongs to the anchor above/left of it; the anchor's span is
    /// the run of such marks below it (merged-up only) and to its right (merged-left only). Data rows start at sheet row 4
    /// (header, column names and the note line come first).
    /// </summary>
    private static void AddCellMerges(List<XlsxMerge> merges, OutsourceContactDepartmentRowResponse[] rows, OutsourceContactColumnResponse[] columns, int firstColumn)
    {
        OutsourceContactCellResponse? CellAt(int row, int column) =>
            row < rows.Length && column < columns.Length ? rows[row].Cells.SingleOrDefault(c => c.ColumnId == columns[column].Id) : null;
        for (var r = 0; r < rows.Length; r++)
            for (var c = 0; c < columns.Length; c++)
            {
                var anchor = CellAt(r, c);
                if (anchor is null || anchor.MergeUp || anchor.MergeLeft) continue;
                var rowSpan = 1;
                while (CellAt(r + rowSpan, c) is { MergeUp: true, MergeLeft: false }) rowSpan++;
                var columnSpan = 1;
                while (CellAt(r, c + columnSpan) is { MergeLeft: true, MergeUp: false }) columnSpan++;
                if (rowSpan > 1 || columnSpan > 1) merges.Add(new XlsxMerge(4 + r, firstColumn + c, 4 + r + rowSpan - 1, firstColumn + c + columnSpan - 1));
            }
    }
}
