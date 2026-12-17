using System.Data;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

public sealed partial class OutsourceContactService
{
    private const int MaximumCellEdits = 600;

    /// <summary>
    /// Saves cell changes from the spreadsheet view in one transaction. Every cell takes the text as typed (the people cells hold
    /// one block per person). Every row involved needs its current version.
    /// </summary>
    public Task<OutsourceVendorSheetResponse> ApplyCellsAsync(
        CurrentUser actor, ulong vendorId, OutsourceCellEditRequest request, CancellationToken ct)
    {
        var edits = ValidateCellEdits(request.Edits);
        return WriteSheetAsync(actor, vendorId, (context, current, scope) =>
            ApplyCellsCoreAsync(context, current, scope, vendorId, edits, true, ct), ct);
    }

    private static OutsourceCellEdit[] ValidateCellEdits(OutsourceCellEdit[]? requested)
    {
        var edits = requested ?? [];
        if (edits.Length == 0) throw ApiException.BadRequest("没有要保存的修改");
        if (edits.Length > MaximumCellEdits) throw ApiException.BadRequest($"一次最多修改 {MaximumCellEdits} 个单元格");
        foreach (var edit in edits) ValidateCellEdit(edit);
        if (edits.GroupBy(e => (e.RowId, e.ColumnId, e.Field)).Any(g => g.Count() > 1))
            throw ApiException.BadRequest("同一个单元格不能在一次保存中修改两次");
        return edits;
    }

    /// <summary>
    /// Applies validated cell edits inside the caller's transaction. Without <paramref name="checkVersions"/> (a batch save that
    /// already compared its base versions) the rows' <see cref="OutsourceCellEdit.ExpectedVersion"/> is ignored.
    /// </summary>
    private async Task ApplyCellsCoreAsync(
        YfDbContext context, CurrentUser actor, ContactScope scope, ulong vendorId, OutsourceCellEdit[] edits, bool checkVersions, CancellationToken ct)
    {
        await RequireVendorAsync(context, vendorId, ct);
        var rows = await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} ORDER BY sort_no, id FOR UPDATE")
            .ToListAsync(ct);
        var byId = rows.ToDictionary(r => r.Id);
        var departmentOrg = await context.OutsourceContactDepartments.AsNoTracking()
            .Where(d => d.VendorId == vendorId).ToDictionaryAsync(d => d.Id, d => d.OrgId, ct);
        var expected = new Dictionary<ulong, uint>();
        foreach (var edit in edits)
        {
            if (!byId.TryGetValue(edit.RowId, out var row)) throw ApiException.VersionConflict(VersionConflictMessage);
            scope.Require(row.DepartmentId is ulong rowDepartment ? departmentOrg.GetValueOrDefault(rowDepartment) : null);
            if (!checkVersions) { expected[edit.RowId] = row.Version; continue; }
            if (expected.TryGetValue(edit.RowId, out var seen) && seen != edit.ExpectedVersion)
                throw ApiException.BadRequest("同一行的修改必须使用同一个行版本");
            expected[edit.RowId] = edit.ExpectedVersion;
            if (row.Version != edit.ExpectedVersion) throw ApiException.VersionConflict(VersionConflictMessage);
        }

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var columnEdits = edits.Where(e => e.ColumnId is not null).ToArray();
        var columns = columnEdits.Length == 0
            ? new Dictionary<ulong, OutsourceContactColumn>()
            : await context.OutsourceContactColumns.Where(c => columnEdits.Select(e => e.ColumnId!.Value).Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var departmentIds = columns.Values.Select(c => c.DepartmentId).Distinct().ToArray();
        var departmentVendor = departmentIds.Length == 0
            ? new Dictionary<ulong, ulong>()
            : await context.OutsourceContactDepartments.Where(d => departmentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.VendorId, ct);

        var sideColumns = new Dictionary<(ulong DepartmentId, string Side), List<OutsourceContactColumn>>();
        foreach (var edit in edits.Where(e => e.ColumnId is null))
            if (edit.Text is not null) SetText(byId[edit.RowId], edit.Field!, edit.Text);
        foreach (var edit in columnEdits)
        {
            if (!columns.TryGetValue(edit.ColumnId!.Value, out var column) || departmentVendor.GetValueOrDefault(column.DepartmentId) != vendorId)
                throw ApiException.VersionConflict(VersionConflictMessage);
            var row = byId[edit.RowId];
            if (row.DepartmentId != column.DepartmentId) throw ApiException.VersionConflict(VersionConflictMessage);
            var cell = await EnsureColumnCellAsync(context, row.Id, column.Id, ct);
            if (edit.MergeLeft is { } mergeLeft)
            {
                if (mergeLeft) await RequireMergeableLeftAsync(context, column, sideColumns, ct);
                cell.MergeLeft = mergeLeft ? 1 : 0;
            }
            if (edit.Text is null) continue;
            cell.Text = NormalizeCell(column, edit.Text);
            if (column.Kind == "project") row.Project = cell.Text;
        }

        // Merge marks last: they depend on the final text of the row above.
        foreach (var edit in edits.Where(e => e.ColumnId is null))
        {
            var row = byId[edit.RowId];
            var field = edit.Field!;
            var index = rows.IndexOf(row);
            var bit = ContactCells.Bit(field);
            bool merged;
            if (edit.Merge is { } explicitMerge) merged = explicitMerge && index > 0;
            else if (edit.Text is not null)
                merged = index > 0 && (ContactCells.AutoMergeBits & bit) != 0 && GetText(row, field).Length > 0
                    && string.Equals(GetText(row, field), GetText(rows[index - 1], field), StringComparison.Ordinal);
            else continue;
            row.MergeUp = merged ? row.MergeUp | bit : row.MergeUp & ~bit;
        }
        foreach (var edit in columnEdits)
        {
            var column = columns[edit.ColumnId!.Value];
            var row = byId[edit.RowId];
            var sameDepartment = rows.Where(r => r.DepartmentId == row.DepartmentId).ToList();
            var index = sameDepartment.FindIndex(r => r.Id == row.Id);
            var cell = context.OutsourceContactCells.Local.Single(c => c.RowId == row.Id && c.ColumnId == column.Id);
            bool merged;
            if (edit.Merge is { } explicitMerge) merged = explicitMerge && index > 0;
            else if (edit.Text is not null && column.Kind is "text" or "project" or "vendorProject")
            {
                // A cell that is part of a left/right merge keeps the shape its marks describe; only the explicit merge flags change it.
                if (cell.MergeLeft != 0 || await RightNeighborMergedLeftAsync(context, row.Id, column, sideColumns, ct)) continue;
                var above = index > 0 ? sameDepartment[index - 1] : null;
                var aboveText = above is null ? "" : context.OutsourceContactCells.Local.SingleOrDefault(c => c.RowId == above.Id && c.ColumnId == column.Id)?.Text
                    ?? await context.OutsourceContactCells.Where(c => c.RowId == above.Id && c.ColumnId == column.Id).Select(c => c.Text).SingleOrDefaultAsync(ct)
                    ?? "";
                merged = cell.Text.Length > 0 && string.Equals(cell.Text, aboveText, StringComparison.Ordinal);
            }
            else continue;
            cell.MergeUp = merged ? 1 : 0;
        }

        foreach (var rowId in expected.Keys)
        {
            var row = byId[rowId];
            if (row.Project.Length == 0) throw ApiException.BadRequest("项目不能为空");
            row.Version += 1;
            row.UpdatedBy = actor.Id;
            row.UpdatedAt = now;
        }
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "oem_company", vendorId,
            new { targetName = "联络表单元格", operation = "CELLS", rows = expected.Count, cells = edits.Length }, ct);
    }

    public Task<OutsourceVendorSheetResponse> CreateDepartmentRowAsync(
        CurrentUser actor, ulong vendorId, ulong departmentId, OutsourceDepartmentRowCreate request, CancellationToken ct)
    {
        var project = ValidateProject(request.Project ?? "");
        return WriteSheetAsync(actor, vendorId, (context, current, scope) =>
            CreateDepartmentRowCoreAsync(context, current, scope, vendorId, departmentId, project, ct), ct);
    }

    private async Task<OutsourceVendorContactRow> CreateDepartmentRowCoreAsync(
        YfDbContext context, CurrentUser actor, ContactScope scope, ulong vendorId, ulong departmentId, string project, CancellationToken ct)
    {
        var department = await LockDepartmentAsync(context, vendorId, departmentId, ct);
        scope.Require(department.OrgId);
        var count = await context.OutsourceVendorContactRows.CountAsync(r => r.VendorId == vendorId, ct);
        if (count >= MaximumRowsPerSheet) throw ApiException.BadRequest($"每家厂商最多 {MaximumRowsPerSheet} 行联络行");
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var sort = await context.OutsourceVendorContactRows.Where(r => r.VendorId == vendorId).Select(r => (int?)r.SortNo).MaxAsync(ct) ?? 0;
        var row = new OutsourceVendorContactRow
        {
            VendorId = vendorId, DepartmentId = department.Id, SortNo = sort + 10, Project = project,
            InternalNote = "", InternalWindow = "", InternalManager = "", VendorWindow = "", VendorManager = "",
            VendorProject = "", Handoff = "", GroupChat = "", Remark = "", Version = 1,
            UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
        };
        context.OutsourceVendorContactRows.Add(row);
        await context.SaveChangesAsync(ct);
        var columns = await context.OutsourceContactColumns.Where(c => c.DepartmentId == department.Id).ToListAsync(ct);
        foreach (var column in columns)
            context.OutsourceContactCells.Add(new OutsourceContactCell
            {
                RowId = row.Id,
                ColumnId = column.Id,
                Text = column.Kind == "project" ? project : "",
            });
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "oem_company", vendorId,
            new { departmentId, rowId = row.Id, operation = "CREATE" }, ct);
        return row;
    }

    private static async Task<List<OutsourceContactColumn>> SideColumnsAsync(
        YfDbContext context, OutsourceContactColumn column, Dictionary<(ulong DepartmentId, string Side), List<OutsourceContactColumn>> cache, CancellationToken ct)
    {
        if (cache.TryGetValue((column.DepartmentId, column.Side), out var cached)) return cached;
        var list = await context.OutsourceContactColumns.AsNoTracking()
            .Where(c => c.DepartmentId == column.DepartmentId && c.Side == column.Side)
            .OrderBy(c => c.SortNo).ThenBy(c => c.Id).ToListAsync(ct);
        cache[(column.DepartmentId, column.Side)] = list;
        return list;
    }

    /// <summary>Merging left needs a neighbour on the same side; the project columns (one row = one project) never merge sideways.</summary>
    private static async Task RequireMergeableLeftAsync(
        YfDbContext context, OutsourceContactColumn column, Dictionary<(ulong DepartmentId, string Side), List<OutsourceContactColumn>> cache, CancellationToken ct)
    {
        var list = await SideColumnsAsync(context, column, cache, ct);
        var index = list.FindIndex(c => c.Id == column.Id);
        if (index <= 0 || column.Kind is "project" or "vendorProject" || list[index - 1].Kind is "project" or "vendorProject")
            throw ApiException.BadRequest("这一列不能和左边的列合并");
    }

    private static async Task<bool> RightNeighborMergedLeftAsync(
        YfDbContext context, ulong rowId, OutsourceContactColumn column, Dictionary<(ulong DepartmentId, string Side), List<OutsourceContactColumn>> cache, CancellationToken ct)
    {
        var list = await SideColumnsAsync(context, column, cache, ct);
        var index = list.FindIndex(c => c.Id == column.Id);
        if (index < 0 || index + 1 >= list.Count) return false;
        var rightId = list[index + 1].Id;
        var tracked = context.OutsourceContactCells.Local.SingleOrDefault(c => c.RowId == rowId && c.ColumnId == rightId);
        if (tracked is not null) return tracked.MergeLeft != 0;
        return await context.OutsourceContactCells.AsNoTracking().AnyAsync(c => c.RowId == rowId && c.ColumnId == rightId && c.MergeLeft != 0, ct);
    }

    /// <summary>A merge-only edit does not rewrite the text, but the cell still has to be tracked before the merge mark is saved.</summary>
    private static async Task<OutsourceContactCell> EnsureColumnCellAsync(YfDbContext context, ulong rowId, ulong columnId, CancellationToken ct)
    {
        var tracked = context.OutsourceContactCells.Local.SingleOrDefault(c => c.RowId == rowId && c.ColumnId == columnId);
        if (tracked is not null) return tracked;
        return await context.OutsourceContactCells.SingleOrDefaultAsync(c => c.RowId == rowId && c.ColumnId == columnId, ct)
            ?? context.OutsourceContactCells.Add(new OutsourceContactCell { RowId = rowId, ColumnId = columnId, Text = "" }).Entity;
    }

    private static void ValidateCellEdit(OutsourceCellEdit edit)
    {
        if (edit.RowId == 0) throw ApiException.BadRequest("缺少联络行");
        if (edit.Text is null && edit.Merge is null && edit.MergeLeft is null) throw ApiException.BadRequest("没有要保存的内容");
        if (edit.MergeLeft is not null && edit.ColumnId is null) throw ApiException.BadRequest("只有自定义列可以左右合并");
        if (edit.ColumnId is not null) return;
        var field = edit.Field ?? "";
        if (!ContactCells.IsKnown(field)) throw ApiException.BadRequest("不支持修改该列");
        if (edit.Text is null) return;
        SetText(new OutsourceVendorContactRow(), field, edit.Text);
    }

    private static string NormalizeCell(OutsourceContactColumn column, string text) => column.Kind switch
    {
        "project" => ValidateProject(text),
        "vendorProject" => NormalizeText(text, 64, column.Name),
        "people" => NormalizePeopleText(text),
        _ => NormalizeText(text, MaximumHandoffLength, column.Name),
    };

    private static string NormalizePeopleText(string? value)
    {
        var text = NormalizeText(value, MaximumPeopleTextLength, "窗口");
        if (text.Length == 0) return "";
        return string.Join("\n\n", text.Split("\n\n").Select(FormatPerson).Where(p => p.Length > 0));
    }

    private static string FormatPerson(string block)
    {
        var lines = block.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        if (lines.Length == 0) return "";
        if (lines.Any(line => line.StartsWith("电话：", StringComparison.Ordinal) || line.StartsWith("邮箱：", StringComparison.Ordinal) || line.StartsWith("微信：", StringComparison.Ordinal)))
            return string.Join('\n', lines);
        var parts = new List<string> { lines[0] };
        string? phone = null, email = null, wechat = null;
        foreach (var line in lines.Skip(1))
        {
            if (email is null && line.Contains('@', StringComparison.Ordinal)) email = line;
            else if (phone is null && line.All(ch => char.IsDigit(ch) || ch is '-' or '+' or ' ')) phone = line.Replace(" ", "", StringComparison.Ordinal);
            else if (wechat is null) wechat = line;
        }
        if (phone is not null) parts.Add("电话：" + phone);
        if (email is not null) parts.Add("邮箱：" + email);
        if (wechat is not null) parts.Add("微信：" + wechat);
        return string.Join('\n', parts);
    }

    private static string ValidateProject(string text)
    {
        var project = text.Trim();
        if (project.Length == 0 || project.EnumerateRunes().Count() > 64) throw ApiException.BadRequest("项目不能为空且不超过 64 个字符");
        return project;
    }

    private static string GetText(OutsourceVendorContactRow row, string field) => field switch
    {
        "project" => row.Project,
        "groupChat" => row.GroupChat,
        "remark" => row.Remark,
        "internalWindow" => row.InternalWindow,
        "internalManager" => row.InternalManager,
        "vendorWindow" => row.VendorWindow,
        "vendorManager" => row.VendorManager,
        "vendorProject" => row.VendorProject,
        "handoff" => row.Handoff,
        _ => row.InternalNote,
    };

    private static void SetText(OutsourceVendorContactRow row, string field, string text)
    {
        switch (field)
        {
            case "project": row.Project = ValidateProject(text); break;
            case "groupChat": row.GroupChat = NormalizeText(text, 200, "群聊名"); break;
            case "remark": row.Remark = NormalizeText(text, 1000, "备注"); break;
            case "internalWindow": row.InternalWindow = NormalizeText(text, MaximumPeopleTextLength, "内部窗口"); break;
            case "internalManager": row.InternalManager = NormalizeText(text, MaximumPeopleTextLength, "内部主管"); break;
            case "vendorWindow": row.VendorWindow = NormalizeText(text, MaximumPeopleTextLength, "厂商窗口"); break;
            case "vendorManager": row.VendorManager = NormalizeText(text, MaximumPeopleTextLength, "厂商主管"); break;
            case "vendorProject": row.VendorProject = NormalizeText(text, 64, "厂商项目名"); break;
            case "handoff": row.Handoff = NormalizeText(text, MaximumHandoffLength, "串接工作"); break;
            default: row.InternalNote = NormalizeText(text, 1000, "内部备注"); break;
        }
    }
}
