using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Builds the contact sheet workbooks: the old single-table layout (项目 | 内部窗口 | 内部主管 | 群聊名 | 串接工作 | 厂商窗口 | 厂商主管 | 备注)
/// and, for departments, one worksheet each with every people cell split into 姓名 | 联系方式.
/// </summary>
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

    /// <summary>Titles under every people column: the person's name, and their contact lines (电话/邮箱/微信/…), one per Excel row.</summary>
    internal const string PeopleNameHeader = "姓名";
    internal const string PeopleContactHeader = "联系方式";

    /// <summary>Sheet rows 1–3 are headers (side titles, column names, 姓名/联系方式); row 4 is the 表头说明 line; data starts on row 5.</summary>
    private const int HeaderRowCount = 3;
    private const int FirstDataRow = 5;
    private const double ProjectWidth = 30, TextWidth = 22, NameWidth = 12, ContactWidth = 30, SpacerWidth = 3;

    /// <summary>Where a sheet column lands in Excel: people columns take two Excel columns (name, contact lines), the others one.</summary>
    private sealed record Slot(OutsourceContactColumnResponse Column, int Start, bool People, bool Project, double Width, bool Vendor);

    private sealed record Person(List<string> NameLines, List<string> Contacts)
    {
        public int Height => Math.Max(1, Math.Max(NameLines.Count, Contacts.Count));
    }

    private static readonly System.Text.RegularExpressions.Regex ContactField = new(@"^(电话|邮箱|微信)\s*[:：]");
    private static readonly System.Text.RegularExpressions.Regex OtherContact = new(@"^[^\s:：]{1,10}\s*[:：]\s*\S");
    private static readonly System.Text.RegularExpressions.Regex PersonBreak = new(@"\n\s*\n");

    /// <summary>
    /// One department in the layout people read on the page: each people cell is split into 姓名 | 联系方式 with one contact line per
    /// Excel row, so a contact row becomes a block of as many Excel rows as its tallest cell needs. Text cells fill their block
    /// (merged down it, and across blocks where the sheet merges them); the project cell never spans two blocks, so the import can
    /// tell blocks apart by the first Excel row that has a project.
    /// </summary>
    private static SimpleXlsx.XlsxSheet DepartmentSheet(string name, OutsourceContactDepartmentResponse department, bool preferVendorProject)
    {
        var internalSlots = Slots(department.InternalColumns, 0, vendor: false);
        var internalWidth = internalSlots.Length == 0 ? 0 : internalSlots[^1].Start + (internalSlots[^1].People ? 2 : 1);
        var vendorStart = internalWidth + 1;
        var vendorSlots = Slots(department.VendorColumns, vendorStart, vendor: true);
        var width = vendorSlots.Length == 0 ? vendorStart : vendorSlots[^1].Start + (vendorSlots[^1].People ? 2 : 1);
        var slots = internalSlots.Concat(vendorSlots).ToArray();
        var rows = department.Rows;

        string CellText(int row, Slot slot)
        {
            var text = rows[row].Cells.SingleOrDefault(c => c.ColumnId == slot.Column.Id)?.Text ?? "";
            if (!preferVendorProject || !slot.Project) return text;
            var vendorProject = department.VendorColumns.FirstOrDefault(c => c.Kind == "vendorProject");
            var vendorText = vendorProject is null ? "" : rows[row].Cells.SingleOrDefault(c => c.ColumnId == vendorProject.Id)?.Text ?? "";
            return vendorText.Length > 0 ? vendorText : text;
        }
        OutsourceContactCellResponse? CellAt(int row, Slot slot) =>
            row < rows.Length ? rows[row].Cells.SingleOrDefault(c => c.ColumnId == slot.Column.Id) : null;

        var titles = new string[width];
        titles[0] = department.InternalTitle;
        if (vendorSlots.Length > 0) titles[vendorStart] = department.VendorTitle;
        var names = new string?[width];
        var subtitles = new string?[width];
        var note = new string?[width];
        note[0] = HeaderNotePrefix + department.HeaderNote.Trim();
        if (vendorSlots.Length > 0) note[vendorStart] = HeaderNotePrefix + department.VendorHeaderNote.Trim();
        var merges = new List<XlsxMerge>();
        void Merge(int fromRow, int fromColumn, int toRow, int toColumn)
        {
            if (toRow > fromRow || toColumn > fromColumn) merges.Add(new XlsxMerge(fromRow, fromColumn, toRow, toColumn));
        }
        Merge(1, 0, 1, internalWidth - 1);
        Merge(4, 0, 4, internalWidth - 1);
        if (vendorSlots.Length > 0)
        {
            Merge(1, vendorStart, 1, width - 1);
            Merge(4, vendorStart, 4, width - 1);
        }
        foreach (var slot in slots)
        {
            names[slot.Start] = slot.Column.Name;
            if (slot.People)
            {
                subtitles[slot.Start] = PeopleNameHeader;
                subtitles[slot.Start + 1] = PeopleContactHeader;
                Merge(2, slot.Start, 2, slot.Start + 1);
            }
            else Merge(2, slot.Start, 3, slot.Start);
        }

        // Text cells: the anchor of each merged rectangle, found as on the page (merged-up below, merged-left to the right), except
        // that a rectangle never reaches into a people column and the project cell never spans two contact rows.
        var covered = new bool[rows.Length, slots.Length];
        var anchors = new List<(int Row, int Slot, int RowSpan, int SlotSpan)>();
        for (var r = 0; r < rows.Length; r++)
            for (var s = 0; s < slots.Length; s++)
            {
                if (slots[s].People || covered[r, s]) continue;
                var slotSpan = 1;
                while (s + slotSpan < slots.Length && !slots[s + slotSpan].People && SameSide(slots[s], slots[s + slotSpan])
                    && !covered[r, s + slotSpan] && CellAt(r, slots[s + slotSpan]) is { MergeLeft: true, MergeUp: false })
                    slotSpan++;
                var rowSpan = 1;
                while (!slots[s].Project && r + rowSpan < rows.Length && CellAt(r + rowSpan, slots[s]) is { MergeUp: true, MergeLeft: false })
                    rowSpan++;
                for (var y = r; y < r + rowSpan; y++)
                    for (var x = s; x < s + slotSpan; x++) covered[y, x] = true;
                anchors.Add((r, s, rowSpan, slotSpan));
            }

        var people = new List<Person>[rows.Length, slots.Length];
        var heights = new int[rows.Length];
        for (var r = 0; r < rows.Length; r++)
        {
            heights[r] = 1;
            for (var s = 0; s < slots.Length; s++)
            {
                if (!slots[s].People) continue;
                people[r, s] = ParsePeople(CellText(r, slots[s]));
                heights[r] = Math.Max(heights[r], people[r, s].Sum(p => p.Height));
            }
        }
        // A merged cell does not grow its rows in Excel, so a block is tall enough for the text cells that sit inside it alone.
        foreach (var (r, s, rowSpan, slotSpan) in anchors.Where(a => a.RowSpan == 1))
            heights[r] = Math.Max(heights[r], TextLines(CellText(r, slots[s]), Enumerable.Range(s, slotSpan).Sum(x => slots[x].Width)));

        var blockStart = new int[rows.Length];
        var next = FirstDataRow;
        for (var r = 0; r < rows.Length; r++)
        {
            blockStart[r] = next;
            next += heights[r];
        }
        var cells = new string?[next - FirstDataRow][];
        for (var i = 0; i < cells.Length; i++) cells[i] = new string?[width];
        void Put(int sheetRow, int column, string? text) => cells[sheetRow - FirstDataRow][column] = text;

        foreach (var (r, s, rowSpan, slotSpan) in anchors)
        {
            var first = blockStart[r];
            var last = blockStart[r + rowSpan - 1] + heights[r + rowSpan - 1] - 1;
            Put(first, slots[s].Start, CellText(r, slots[s]));
            Merge(first, slots[s].Start, last, slots[s + slotSpan - 1].Start);
        }
        for (var r = 0; r < rows.Length; r++)
        {
            var end = blockStart[r] + heights[r] - 1;
            for (var s = 0; s < slots.Length; s++)
            {
                if (!slots[s].People) continue;
                var nameColumn = slots[s].Start;
                var persons = people[r, s];
                if (persons.Count == 0)
                {
                    Merge(blockStart[r], nameColumn, end, nameColumn);
                    Merge(blockStart[r], nameColumn + 1, end, nameColumn + 1);
                    continue;
                }
                var y = blockStart[r];
                for (var p = 0; p < persons.Count; p++)
                {
                    var person = persons[p];
                    var personEnd = p == persons.Count - 1 ? end : y + person.Height - 1;
                    Put(y, nameColumn, string.Join('\n', person.NameLines));
                    Merge(y, nameColumn, personEnd, nameColumn);
                    for (var line = 0; line < person.Contacts.Count; line++) Put(y + line, nameColumn + 1, person.Contacts[line]);
                    Merge(y + person.Contacts.Count, nameColumn + 1, personEnd, nameColumn + 1);
                    y = personEnd + 1;
                }
            }
        }

        var sheetRows = new List<XlsxRow> { new(names), new(subtitles), new(note) };
        sheetRows.AddRange(cells.Select(line => new XlsxRow(line)));
        var widths = new double[width];
        Array.Fill(widths, SpacerWidth);
        foreach (var slot in slots)
        {
            widths[slot.Start] = slot.People ? NameWidth : slot.Width;
            if (slot.People) widths[slot.Start + 1] = ContactWidth;
        }
        var centered = slots.Where(slot => slot.People || slot.Project || slot.Column.Kind == "vendorProject").Select(slot => slot.Start).ToHashSet();
        return new SimpleXlsx.XlsxSheet(name, titles, sheetRows, widths, merges, HeaderRowCount, centered);
    }

    private static Slot[] Slots(OutsourceContactColumnResponse[] columns, int start, bool vendor)
    {
        var slots = new Slot[columns.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            var column = columns[i];
            var people = column.Kind == "people";
            var project = column.Kind == "project";
            slots[i] = new Slot(column, start, people, project,
                people ? NameWidth + ContactWidth : project || column.Kind == "vendorProject" ? ProjectWidth : TextWidth, vendor);
            start += people ? 2 : 1;
        }
        return slots;
    }

    private static bool SameSide(Slot a, Slot b) => a.Vendor == b.Vendor;

    /// <summary>
    /// A people cell as the page reads it: a name line (with any title lines under it), then 电话：/邮箱：/微信： and other
    /// 「标签：内容」 lines; people are separated by a blank line, or start again when a plain line follows someone's contact lines.
    /// Contact lines keep their stored order and text.
    /// </summary>
    private static List<Person> ParsePeople(string text)
    {
        var people = new List<Person>();
        foreach (var block in PersonBreak.Split(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')))
        {
            Person? current = null;
            var hasContact = false;
            foreach (var line in block.Split('\n').SelectMany(part => part.Split('\t')).Select(part => part.Trim()).Where(part => part.Length > 0))
            {
                var field = ContactField.IsMatch(line);
                if (!field && current is not null && OtherContact.IsMatch(line))
                {
                    hasContact = true;
                    current.Contacts.Add(line);
                    continue;
                }
                if (!field)
                {
                    if (current is not null && !hasContact) { current.NameLines.Add(line); continue; }
                    current = new Person([line], []);
                    people.Add(current);
                    hasContact = false;
                    continue;
                }
                if (current is null)
                {
                    current = new Person([], []);
                    people.Add(current);
                }
                hasContact = true;
                current.Contacts.Add(line);
            }
        }
        return people;
    }

    /// <summary>Rough number of wrapped lines a text needs in a column of the given width (CJK characters count double).</summary>
    private static int TextLines(string text, double width)
    {
        if (text.Length == 0) return 1;
        var perLine = Math.Max(1, width - 1);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Sum(line => Math.Max(1, (int)Math.Ceiling(line.Sum(ch => ch >= 0x2E80 ? 2 : 1) / perLine)));
    }
}
