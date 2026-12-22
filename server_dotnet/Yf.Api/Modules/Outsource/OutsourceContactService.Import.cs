using System.Data;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

public sealed partial class OutsourceContactService
{
    internal const int MaximumImportRows = 200;

    public async Task<OutsourceSheetImportPreviewResponse> PreviewImportAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetImportRequest request, CancellationToken ct)
    {
        var sheets = request.Sheets ?? [];
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.ContactView, OutsourcePermissions.ContactManage);
        (await OutsourceVendorScope.LoadAsync(context, actor.Id, ct)).Require(vendorId);
        await RequireVendorAsync(context, vendorId, ct);
        var judged = await JudgeSheetsAsync(context, await ScopeAsync(context, actor, ct), vendorId, sheets, ct);
        var preview = judged.Select((item, index) => new OutsourceSheetImportPreviewRow(
            index + 1, item.Name, item.Error is null ? "READY" : "INVALID", item.Error, "")).ToArray();
        return new(preview.Count(p => p.Status == "READY"), 0, preview.Count(p => p.Status == "INVALID"), preview);
    }

    public async Task<AdminImportResponse> ImportAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetImportRequest request, CancellationToken ct)
    {
        var sheets = request.Sheets ?? [];
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);
        await RequireVendorAsync(context, vendorId, ct);
        var judged = await JudgeSheetsAsync(context, await ScopeAsync(context, actor, ct), vendorId, sheets, ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var created = 0;
        foreach (var item in judged.Where(item => item.Error is null))
        {
            var department = item.Department;
            if (department is null)
            {
                var vendorName = await context.OemCompanies.AsNoTracking().Where(v => v.Id == vendorId).Select(v => v.Name).SingleAsync(ct);
                var title = vendorName + "窗口";
                department = new OutsourceContactDepartment
                {
                    VendorId = vendorId,
                    Name = item.Name,
                    OrgId = item.OrgId,
                    SortNo = (await context.OutsourceContactDepartments.Where(d => d.VendorId == vendorId).Select(d => (int?)d.SortNo).MaxAsync(ct) ?? 0) + 10,
                    InternalTitle = DefaultInternalTitle(item.Name),
                    VendorTitle = title.Length <= 64 ? title : title[..64],
                    HeaderNote = item.HeaderNote,
                    VendorHeaderNote = item.VendorHeaderNote,
                    Version = 1,
                };
                context.OutsourceContactDepartments.Add(department);
                await context.SaveChangesAsync(ct);
                foreach (var column in item.Columns)
                {
                    column.DepartmentId = department.Id;
                    context.OutsourceContactColumns.Add(column);
                }
                await context.SaveChangesAsync(ct);
            }
            else
            {
                department.HeaderNote = item.HeaderNote;
                department.VendorHeaderNote = item.VendorHeaderNote;
                department.Version++;
                var columnIds = await context.OutsourceContactColumns.Where(c => c.DepartmentId == department.Id).Select(c => c.Id).ToListAsync(ct);
                if (columnIds.Count > 0)
                    await context.OutsourceContactCells.Where(c => columnIds.Contains(c.ColumnId)).ExecuteDeleteAsync(ct);
                await context.OutsourceVendorContactRows.Where(r => r.DepartmentId == department.Id).ExecuteDeleteAsync(ct);
            }
            var projectIndex = Array.FindIndex(item.Columns, c => c.Kind == "project");
            var sort = 0;
            foreach (var values in item.Rows)
            {
                sort += 10;
                var project = values[projectIndex];
                var row = new OutsourceVendorContactRow
                {
                    VendorId = vendorId, DepartmentId = department.Id, SortNo = sort, Project = project,
                    InternalNote = "", InternalWindow = "", InternalManager = "", VendorWindow = "", VendorManager = "",
                    VendorProject = "", Handoff = "", GroupChat = "", Remark = "", Version = 1,
                    UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
                };
                context.OutsourceVendorContactRows.Add(row);
                await context.SaveChangesAsync(ct);
                for (var i = 0; i < item.Columns.Length; i++)
                {
                    context.OutsourceContactCells.Add(new OutsourceContactCell
                    {
                        RowId = row.Id, ColumnId = item.Columns[i].Id, Text = values[i],
                    });
                }
                created++;
            }
        }
        var invalid = judged.Count(item => item.Error is not null);
        if (judged.Any(item => item.Error is null && item.Department is null))
            TouchSheet(context, vendorId, await LockSheetAsync(context, vendorId, ct), actor.Id, now);
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_SHEET", "oem_company", vendorId,
            new
            {
                targetName = "Excel 按部门导入联络表", operation = "IMPORT", imported = created, rejected = invalid,
                departments = judged.Where(x => x.Error is null).Select(x => new { x.Name, rows = x.Rows.Length }).ToArray(),
            }, ct);
        await tx.CommitAsync(ct);
        var results = judged.Select((item, index) => new AdminImportRowResult(
            index + 1, item.Name, item.Error is null ? "CREATED" : "FAILED", item.Error)).ToArray();
        return new AdminImportResponse(created, 0, invalid, results);
    }

    private sealed record JudgedSheet(string Name, string? Error, OutsourceContactDepartment? Department,
        string HeaderNote, string VendorHeaderNote, string[][] Rows, OutsourceContactColumn[] Columns, ulong? OrgId = null);

    private static async Task<List<JudgedSheet>> JudgeSheetsAsync(
        YfDbContext context, ContactScope scope, ulong vendorId, OutsourceContactImportSheet[] sheets, CancellationToken ct)
    {
        if (sheets.Length == 0 || sheets.Any(sheet => sheet is null)) throw ApiException.BadRequest("请提供部门工作表");
        if (sheets.Length > MaximumDepartmentsPerVendor) throw ApiException.BadRequest($"每家厂商最多 {MaximumDepartmentsPerVendor} 个部门");
        if (sheets.Sum(sheet => (long)(sheet.Rows?.Length ?? 0)) > MaximumImportRows)
            throw ApiException.BadRequest($"一次最多导入 {MaximumImportRows} 行");
        if (sheets.Select(s => s.Name?.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sheets.Length)
            throw ApiException.BadRequest("同一部门不能重复导入");
        var departments = await context.OutsourceContactDepartments.Where(d => d.VendorId == vendorId).ToListAsync(ct);
        var ids = departments.Select(d => d.Id).ToArray();
        var columns = (await context.OutsourceContactColumns.AsNoTracking()
            .Where(c => ids.Contains(c.DepartmentId)).OrderBy(c => c.Side).ThenBy(c => c.SortNo).ThenBy(c => c.Id)
            .ToArrayAsync(ct)).ToLookup(c => c.DepartmentId);
        var organisations = await context.Departments.AsNoTracking()
            .Where(d => d.Kind == "DEPARTMENT" && d.Status == AccountStatuses.Active).ToListAsync(ct);
        var result = new List<JudgedSheet>();
        foreach (var sheet in sheets)
        {
            var name = (sheet.Name ?? "").Trim();
            if (name.Length is < 1 or > 64)
            {
                result.Add(new JudgedSheet(name, "部门名称需为 1 到 64 个字", null, "", "", [], []));
                continue;
            }
            var department = departments.SingleOrDefault(d => d.Name.Trim() == name);
            ulong? orgId = department?.OrgId;
            if (department is null)
            {
                var matches = organisations.Where(o => o.Name.Trim() == name).ToList();
                if (matches.Count != 1)
                {
                    result.Add(new JudgedSheet(name, matches.Count == 0 ? "组织架构里没有这个部门" : "组织架构里有多个同名部门", null, "", "", [], []));
                    continue;
                }
                orgId = matches[0].Id;
                if (departments.Any(d => d.OrgId == orgId || string.Equals(d.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(new JudgedSheet(name, "该部门已有联络表，请使用导出的部门名称", null, "", "", [], []));
                    continue;
                }
            }
            if (!scope.Covers(orgId))
            {
                result.Add(new JudgedSheet(name, "没有这个部门的修改权限", department, "", "", [], [], orgId));
                continue;
            }
            var ordered = department is null
                ? StandardColumns.Select(c => new OutsourceContactColumn
                    { Side = c.Side, Name = c.Name, Kind = c.Kind, SortNo = c.SortNo }).ToArray()
                : columns[department.Id].ToArray();
            try
            {
                var rows = NormalizeSheetRows(sheet, ordered);
                var note = NormalizeText(sheet.HeaderNote, MaximumHeaderNoteLength, "表头说明");
                var vendorNote = NormalizeText(sheet.VendorHeaderNote, MaximumHeaderNoteLength, "厂商表头说明");
                result.Add(new JudgedSheet(name, null, department, note, vendorNote, rows, ordered, orgId));
            }
            catch (ApiException error) when (error.Status == 400)
            {
                // Never clear an existing department if even one cell of its replacement is invalid.
                result.Add(new JudgedSheet(name, error.Message, department, "", "", [], [], orgId));
            }
        }
        var valid = result.Where(x => x.Error is null).ToList();
        if (departments.Count + valid.Count(x => x.Department is null) > MaximumDepartmentsPerVendor)
            throw ApiException.BadRequest($"导入后将超过每家厂商 {MaximumDepartmentsPerVendor} 个部门的上限");
        var replaced = valid.Where(x => x.Department is not null).Select(x => x.Department!.Id).ToArray();
        var retained = await context.OutsourceVendorContactRows.CountAsync(r => r.VendorId == vendorId
            && (r.DepartmentId == null || !replaced.Contains(r.DepartmentId.Value)), ct);
        if (retained + valid.Sum(x => x.Rows.Length) > MaximumRowsPerSheet)
            throw ApiException.BadRequest($"导入后将超过每家厂商 {MaximumRowsPerSheet} 行的上限");
        return result;
    }

    private static string[][] NormalizeSheetRows(OutsourceContactImportSheet sheet, OutsourceContactColumn[] columns)
    {
        var gap = columns.Count(c => c.Side == "INTERNAL");
        var expected = columns.Take(gap).Select(c => c.Name).Append("").Concat(columns.Skip(gap).Select(c => c.Name));
        // Excel may omit the trailing spacer if a sheet has no vendor columns.
        static IEnumerable<string> Trimmed(IEnumerable<string> names) => names.Reverse().SkipWhile(name => name.Length == 0);
        if (!columns.Any(c => c.Kind == "project")
            || !Trimmed((sheet.Headers ?? []).Select(header => header?.Trim() ?? "")).SequenceEqual(Trimmed(expected)))
            throw ApiException.BadRequest("表头与部门的列不一致");
        var rows = sheet.Rows ?? throw ApiException.BadRequest("缺少部门行数据");
        return rows.Select((row, index) =>
        {
            if (row is null) throw ApiException.BadRequest($"第 {index + 1} 条联络行不能为空");
            if (!string.IsNullOrWhiteSpace(row.ElementAtOrDefault(gap)) || row.Skip(columns.Length + 1).Any(v => !string.IsNullOrWhiteSpace(v)))
                throw ApiException.BadRequest($"第 {index + 1} 条联络行的内容与表头不一致");
            return columns.Select((column, i) => NormalizeCell(column, row.ElementAtOrDefault(i < gap ? i : i + 1) ?? "")).ToArray();
        }).ToArray();
    }
}
