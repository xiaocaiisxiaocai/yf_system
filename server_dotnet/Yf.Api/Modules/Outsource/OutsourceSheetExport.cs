using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Outsource;

/// <summary>Builds the per-vendor contact sheet workbook in the Excel layout: 项目 | 内部窗口 | 内部主管 | 群聊名 | 串接工作 | 厂商窗口 | 厂商主管 | 备注.</summary>
internal static class OutsourceSheetExport
{
    internal sealed record Person(string Name, string Phone, string? Email, string? Wechat);

    internal sealed record Line(
        string Project, string InternalNote, string GroupChat, string Remark,
        Person[] InternalWindow, Person[] InternalManager, Person[] VendorWindow, Person[] VendorManager);

    internal static byte[] Build(string vendorName, string handoff, IReadOnlyList<Line> lines, bool includeInternalNote)
    {
        string[] headers = includeInternalNote
            ? ["项目", "窗口", "主管", "群聊名", "串接工作", "窗口", "主管", "备注", "内部备注"]
            : ["项目", "窗口", "主管", "群聊名", "串接工作", "窗口", "主管", "备注"];
        var rows = new List<XlsxRow>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            string?[] cells = [
                l.Project,
                Render(l.InternalWindow),
                Render(l.InternalManager),
                l.GroupChat,
                i == 0 ? handoff : null,
                Render(l.VendorWindow),
                Render(l.VendorManager),
                l.Remark,
            ];
            rows.Add(new XlsxRow(includeInternalNote ? [.. cells, l.InternalNote] : cells));
        }
        var merges = lines.Count > 1 ? [new XlsxMerge(2, 4, lines.Count + 1, 4)] : Array.Empty<XlsxMerge>();
        double[] widths = includeInternalNote ? [14, 24, 24, 20, 56, 24, 24, 28, 28] : [14, 24, 24, 20, 56, 24, 24, 28];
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

    internal static string Render(IEnumerable<Person> people) =>
        string.Join("\n\n", people.Select(p =>
        {
            var lines = new List<string> { p.Name };
            if (!string.IsNullOrWhiteSpace(p.Phone)) lines.Add("电话：" + p.Phone);
            if (!string.IsNullOrWhiteSpace(p.Email)) lines.Add("邮箱：" + p.Email);
            if (!string.IsNullOrWhiteSpace(p.Wechat)) lines.Add("微信：" + p.Wechat);
            return string.Join("\n", lines);
        }));
}
