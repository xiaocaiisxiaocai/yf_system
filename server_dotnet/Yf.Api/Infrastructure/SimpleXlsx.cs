using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Yf.Api.Infrastructure;

/// <summary>Background fill of a whole row or a single cell.</summary>
public enum XlsxFill
{
    None = 0,
    Red = 2,
    Gray = 3,
    Yellow = 4,
    Green = 6,
    PaleYellow = 7,
}

/// <summary>One data row: text cells, an optional row fill, cells that get the highlight fill, and cells with a fill of their own (a highlight wins).</summary>
public sealed record XlsxRow(IReadOnlyList<string?> Cells, XlsxFill RowFill = XlsxFill.None,
    IReadOnlySet<int>? HighlightedCells = null, XlsxFill HighlightFill = XlsxFill.Yellow,
    IReadOnlyDictionary<int, XlsxFill>? CellFills = null);

/// <summary>A rectangular merge range in the worksheet (1-based rows, 0-based columns).</summary>
public sealed record XlsxMerge(int StartRow, int StartColumn, int EndRow, int EndColumn);

/// <summary>
/// Writes a single-sheet .xlsx with text cells, a bold header and solid fills, using only the framework's zip
/// support. Every value is written as an inline string, so nothing is ever evaluated as a formula.
/// </summary>
public static class SimpleXlsx
{
    private const double TableHeaderHeight = 32;

    // Style index = fill index for data cells (cellXfs 0..4); header is cellXfs 5.
    private const int HeaderStyle = 5;

    public static byte[] Write(string sheetName, IReadOnlyList<string> headers, IReadOnlyList<XlsxRow> rows,
        IReadOnlyList<double>? columnWidths = null, IReadOnlyList<XlsxMerge>? merges = null,
        bool gridBorders = false, IReadOnlySet<int>? centeredColumns = null, bool table = false)
    {
        if (string.IsNullOrWhiteSpace(sheetName) || sheetName.Length > 31) throw new ArgumentException("Invalid sheet name.", nameof(sheetName));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>
                """);
            Add(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>
                """);
            Add(zip, "xl/workbook.xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="{Escape(sheetName)}" sheetId="1" r:id="rId1"/></sheets></workbook>
                """);
            Add(zip, "xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>
                """);
            Add(zip, "xl/styles.xml", gridBorders
                ? """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><color rgb="FF1E40AF"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFE8F1FF"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="2"><border/><border><left style="thin"><color rgb="FFCBD5E1"/></left><right style="thin"><color rgb="FFCBD5E1"/></right><top style="thin"><color rgb="FFCBD5E1"/></top><bottom style="thin"><color rgb="FFCBD5E1"/></bottom></border></borders><cellStyleXfs count="1"><xf/></cellStyleXfs><cellXfs count="3"><xf fontId="0" borderId="1" applyBorder="1" applyAlignment="1"><alignment vertical="center" wrapText="1"/></xf><xf fontId="0" borderId="1" applyBorder="1" applyAlignment="1"><alignment horizontal="center" vertical="center" wrapText="1"/></xf><xf fontId="1" fillId="2" borderId="1" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="center" vertical="center" wrapText="1"/></xf></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>
                    """
                : """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="7"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFFFE0E0"/><bgColor indexed="64"/></patternFill></fill><fill><patternFill patternType="solid"><fgColor rgb="FFD9D9D9"/><bgColor indexed="64"/></patternFill></fill><fill><patternFill patternType="solid"><fgColor rgb="FFFFFF00"/><bgColor indexed="64"/></patternFill></fill><fill><patternFill patternType="solid"><fgColor rgb="FFE6F4EA"/><bgColor indexed="64"/></patternFill></fill><fill><patternFill patternType="solid"><fgColor rgb="FFFFF7D1"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="2"><border/><border><left style="thin"><color rgb="FF808080"/></left><right style="thin"><color rgb="FF808080"/></right><top style="thin"><color rgb="FF808080"/></top><bottom style="thin"><color rgb="FF808080"/></bottom></border></borders><cellStyleXfs count="1"><xf/></cellStyleXfs><cellXfs count="8"><xf fillId="0"/><xf fillId="1"/><xf fillId="2" applyFill="1"/><xf fillId="3" applyFill="1"/><xf fillId="4" applyFill="1"/><xf fontId="1" applyFont="1"/><xf fillId="5" applyFill="1"/><xf fillId="6" applyFill="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>
                    """.Replace("<xf fontId=\"1\" applyFont=\"1\"/>", table ? "<xf fontId=\"1\" borderId=\"1\" applyFont=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>" : "<xf fontId=\"1\" applyFont=\"1\"/>")
                    .Replace("<xf fillId=", table ? "<xf borderId=\"1\" applyBorder=\"1\" fillId=" : "<xf fillId=")
                    .Replace("<cellXfs count=\"8\">", table ? "<cellXfs count=\"9\">" : "<cellXfs count=\"8\">")
                    // Style 0 is the sheet default, so it stays borderless; bordered plain cells use style 8.
                    .Replace("<xf borderId=\"1\" applyBorder=\"1\" fillId=\"0\"/>", "<xf fillId=\"0\"/>")
                    .Replace("</cellXfs>", table ? "<xf borderId=\"1\" applyBorder=\"1\" fillId=\"0\"/></cellXfs>" : "</cellXfs>"));
            Add(zip, "xl/worksheets/sheet1.xml", Sheet(headers, rows, columnWidths, merges, gridBorders, centeredColumns, table));
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// One worksheet inside a workbook written by <see cref="WriteMany"/>. <paramref name="HeaderRows"/> counts the header plus the
    /// first rows of <paramref name="Rows"/> that are styled and frozen as headers too; <paramref name="CenteredColumns"/>, when set,
    /// replaces the workbook-wide centered columns for this sheet.
    /// </summary>
    public sealed record XlsxSheet(
        string Name,
        IReadOnlyList<string> Headers,
        IReadOnlyList<XlsxRow> Rows,
        IReadOnlyList<double>? Widths = null,
        IReadOnlyList<XlsxMerge>? Merges = null,
        int HeaderRows = 1,
        IReadOnlySet<int>? CenteredColumns = null);

    public static byte[] WriteMany(IReadOnlyList<XlsxSheet> sheets, bool gridBorders = false, IReadOnlySet<int>? centeredColumns = null)
    {
        if (sheets.Count == 0) throw new ArgumentException("A workbook needs at least one sheet.", nameof(sheets));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var overrides = new StringBuilder();
            var workbookSheets = new StringBuilder();
            var relationships = new StringBuilder();
            for (var i = 0; i < sheets.Count; i++)
            {
                var id = i + 1;
                overrides.Append($"""<Override PartName="/xl/worksheets/sheet{id}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>""");
                workbookSheets.Append($"""<sheet name="{Escape(sheets[i].Name)}" sheetId="{id}" r:id="rId{id}"/>""");
                relationships.Append($"""<Relationship Id="rId{id}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{id}.xml"/>""");
                Add(zip, $"xl/worksheets/sheet{id}.xml", Sheet(sheets[i].Headers, sheets[i].Rows, sheets[i].Widths, sheets[i].Merges, gridBorders,
                    sheets[i].CenteredColumns ?? centeredColumns, headerRows: Math.Clamp(sheets[i].HeaderRows, 1, sheets[i].Rows.Count + 1)));
            }
            relationships.Append($"""<Relationship Id="rId{sheets.Count + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>""");
            Add(zip, "[Content_Types].xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>{overrides}<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>
                """);
            Add(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>
                """);
            Add(zip, "xl/workbook.xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>{workbookSheets}</sheets></workbook>
                """);
            Add(zip, "xl/_rels/workbook.xml.rels", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{relationships}</Relationships>
                """);
            Add(zip, "xl/styles.xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><color rgb="FF1E40AF"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFE8F1FF"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="2"><border/><border><left style="thin"><color rgb="FFCBD5E1"/></left><right style="thin"><color rgb="FFCBD5E1"/></right><top style="thin"><color rgb="FFCBD5E1"/></top><bottom style="thin"><color rgb="FFCBD5E1"/></bottom></border></borders><cellStyleXfs count="1"><xf/></cellStyleXfs><cellXfs count="3"><xf fontId="0" borderId="1" applyBorder="1" applyAlignment="1"><alignment vertical="center" wrapText="1"/></xf><xf fontId="0" borderId="1" applyBorder="1" applyAlignment="1"><alignment horizontal="center" vertical="center" wrapText="1"/></xf><xf fontId="1" fillId="2" borderId="1" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="center" vertical="center" wrapText="1"/></xf></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>
                """);
        }
        return buffer.ToArray();
    }

    private static string Sheet(IReadOnlyList<string> headers, IReadOnlyList<XlsxRow> rows,
        IReadOnlyList<double>? widths, IReadOnlyList<XlsxMerge>? merges, bool gridBorders, IReadOnlySet<int>? centeredColumns, bool table = false,
        int headerRows = 1)
    {
        var xml = new StringBuilder();
        xml.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        xml.Append(System.FormattableString.Invariant(
            $"""<sheetViews><sheetView workbookViewId="0"><pane ySplit="{headerRows}" topLeftCell="A{headerRows + 1}" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>"""));
        if (widths is { Count: > 0 })
        {
            xml.Append("<cols>");
            for (var i = 0; i < widths.Count; i++)
                xml.Append(System.FormattableString.Invariant($"""<col min="{i + 1}" max="{i + 1}" width="{widths[i]:0.##}" customWidth="1"/>"""));
            xml.Append("</cols>");
        }
        xml.Append("<sheetData>");
        AppendRow(xml, 1, headers, _ => gridBorders ? 2 : HeaderStyle, table ? TableHeaderHeight : null);
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (index < headerRows - 1)
            {
                AppendRow(xml, index + 2, row.Cells, _ => gridBorders ? 2 : HeaderStyle);
                continue;
            }
            AppendRow(xml, index + 2, row.Cells, column => gridBorders
                ? (centeredColumns?.Contains(column) == true ? 1 : 0)
                : (row.HighlightedCells?.Contains(column) == true ? (int)row.HighlightFill
                    : row.CellFills?.TryGetValue(column, out var own) == true ? (int)own : (int)row.RowFill), plainStyle: table ? 8 : 0);
        }
        xml.Append("</sheetData>");
        if (table && headers.Count > 0)
            xml.Append("<autoFilter ref=\"A1:").Append(ColumnName(headers.Count - 1)).Append(Math.Max(rows.Count + 1, 1)).Append("\"/>");
        if (merges is { Count: > 0 })
        {
            xml.Append("<mergeCells count=\"").Append(merges.Count).Append("\">");
            foreach (var merge in merges)
            {
                if (merge.EndRow < merge.StartRow || merge.EndColumn < merge.StartColumn) continue;
                var from = ColumnName(merge.StartColumn) + merge.StartRow;
                var to = ColumnName(merge.EndColumn) + merge.EndRow;
                xml.Append("<mergeCell ref=\"").Append(from).Append(':').Append(to).Append("\"/>");
            }
            xml.Append("</mergeCells>");
        }
        xml.Append("</worksheet>");
        return xml.ToString();
    }

    private static void AppendRow(StringBuilder xml, int rowNumber, IReadOnlyList<string?> cells, Func<int, int> style, double? height = null, int plainStyle = 0)
    {
        xml.Append("<row r=\"").Append(rowNumber).Append('"');
        if (height is { } ht) xml.Append(System.FormattableString.Invariant($" ht=\"{ht:0.##}\" customHeight=\"1\""));
        xml.Append('>');
        for (var column = 0; column < cells.Count; column++)
        {
            var reference = ColumnName(column) + rowNumber;
            var styleIndex = style(column);
            if (styleIndex == 0 && plainStyle != 0) styleIndex = plainStyle;
            xml.Append("<c r=\"").Append(reference).Append('"');
            if (styleIndex != 0) xml.Append(" s=\"").Append(styleIndex).Append('"');
            var value = cells[column];
            if (string.IsNullOrEmpty(value)) { xml.Append("/>"); continue; }
            xml.Append(" t=\"inlineStr\"><is><t xml:space=\"preserve\">").Append(Escape(value)).Append("</t></is></c>");
        }
        xml.Append("</row>");
    }

    internal static string ColumnName(int index)
    {
        var name = "";
        for (index++; index > 0; index = (index - 1) / 26) name = (char)('A' + (index - 1) % 26) + name;
        return name;
    }

    private static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            // Characters XML 1.0 cannot carry are dropped instead of producing a file Excel refuses to open.
            if (!XmlConvert.IsXmlChar((char)Math.Min(rune.Value, 0xFFFF)) && rune.Value <= 0xFFFF) continue;
            switch (rune.Value)
            {
                case '&': builder.Append("&amp;"); break;
                case '<': builder.Append("&lt;"); break;
                case '>': builder.Append("&gt;"); break;
                case '"': builder.Append("&quot;"); break;
                default: builder.Append(rune.ToString()); break;
            }
        }
        return builder.ToString();
    }

    private static void Add(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(content.Trim());
        stream.Write(bytes);
    }
}
