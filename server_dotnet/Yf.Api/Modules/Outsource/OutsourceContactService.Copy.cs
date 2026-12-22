using System.Data;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

public sealed partial class OutsourceContactService
{
    public async Task<OutsourceSheetCopyToResponse> CopyToAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetCopyToRequest request, CancellationToken ct)
    {
        var mode = (request.Mode ?? "").Trim();
        if (mode is not ("replace" or "fillMissing")) throw ApiException.BadRequest("请选择整份替换或只补没有的部门");
        var targets = request.TargetVendorIds ?? [];
        if (targets.Length == 0) throw ApiException.BadRequest("请选择要复制到的厂商");
        if (targets.Distinct().Count() != targets.Length) throw ApiException.BadRequest("目标厂商不能重复");
        if (targets.Contains(vendorId)) throw ApiException.BadRequest("不能复制到自己");

        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);
        await RequireVendorAsync(context, vendorId, ct);
        var allowed = await OutsourceVendorScope.LoadAsync(context, actor.Id, ct);
        foreach (var target in targets)
        {
            allowed.Require(target);
            await RequireVendorAsync(context, target, ct);
        }

        // Replacing wipes the target sheet, other departments included; filling in missing departments only adds the caller's own.
        var scope = await ScopeAsync(context, actor, ct);
        if (mode == "replace") scope.RequireAdministrator();
        var sourceDepartments = (await context.OutsourceContactDepartments.AsNoTracking()
            .Where(d => d.VendorId == vendorId).OrderBy(d => d.SortNo).ThenBy(d => d.Id).ToListAsync(ct))
            .Where(d => scope.Covers(d.OrgId)).ToList();
        if (sourceDepartments.Count == 0) throw ApiException.BadRequest("这份联络表里没有您可以复制的本部门内容");
        var sourceDepartmentIds = sourceDepartments.Select(d => d.Id).ToArray();
        var sourceColumns = await context.OutsourceContactColumns.AsNoTracking()
            .Where(c => sourceDepartmentIds.Contains(c.DepartmentId)).ToListAsync(ct);
        var sourceRows = await context.OutsourceVendorContactRows.AsNoTracking()
            .Where(r => r.VendorId == vendorId).OrderBy(r => r.SortNo).ThenBy(r => r.Id).ToListAsync(ct);
        var sourceRowIds = sourceRows.Select(r => r.Id).ToArray();
        var sourceCells = sourceRowIds.Length == 0
            ? []
            : await context.OutsourceContactCells.AsNoTracking().Where(c => sourceRowIds.Contains(c.RowId)).ToListAsync(ct);

        foreach (var target in targets)
        {
            var existing = await context.OutsourceContactDepartments.AsNoTracking().Where(d => d.VendorId == target).ToListAsync(ct);
            var existingNames = existing.Select(d => d.Name.Trim()).ToHashSet(StringComparer.Ordinal);
            var addedDepartments = mode == "replace"
                ? sourceDepartments
                : sourceDepartments.Where(d => !existingNames.Contains(d.Name.Trim())).ToList();
            var addedRows = sourceRows.Count(r => addedDepartments.Any(d => d.Id == r.DepartmentId));
            var currentRows = await context.OutsourceVendorContactRows.CountAsync(r => r.VendorId == target, ct);
            var projected = mode == "replace" ? sourceRows.Count : currentRows + addedRows;
            if (projected > MaximumRowsPerSheet)
                throw ApiException.BadRequest($"复制后将超过每家厂商 {MaximumRowsPerSheet} 行的上限");
        }

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        foreach (var target in targets)
        {
            if (mode == "replace") await ClearVendorSheetAsync(context, target, ct);
            var targetName = await context.OemCompanies.AsNoTracking().Where(v => v.Id == target).Select(v => v.Name).SingleAsync(ct);
            var existingNames = (await context.OutsourceContactDepartments.Where(d => d.VendorId == target).Select(d => d.Name).ToListAsync(ct))
                .Select(name => name.Trim()).ToHashSet(StringComparer.Ordinal);
            foreach (var source in sourceDepartments)
            {
                if (mode == "fillMissing" && existingNames.Contains(source.Name.Trim())) continue;
                await CopyDepartmentAsync(context, target, targetName, source, sourceColumns, sourceRows, sourceCells, actor.Id, now, ct);
            }
        }

        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_SHEET", "oem_company", vendorId,
            new { operation = "COPY_TO", mode, targets }, ct);
        await tx.CommitAsync(ct);
        return new OutsourceSheetCopyToResponse(targets);
    }

    private static async Task ClearVendorSheetAsync(YfDbContext context, ulong vendorId, CancellationToken ct)
    {
        var departmentIds = await context.OutsourceContactDepartments.Where(d => d.VendorId == vendorId).Select(d => d.Id).ToListAsync(ct);
        var columnIds = await context.OutsourceContactColumns.Where(c => departmentIds.Contains(c.DepartmentId)).Select(c => c.Id).ToListAsync(ct);
        if (columnIds.Count > 0)
            await context.OutsourceContactCells.Where(c => columnIds.Contains(c.ColumnId)).ExecuteDeleteAsync(ct);
        await context.OutsourceVendorContactRows.Where(r => r.VendorId == vendorId).ExecuteDeleteAsync(ct);
        if (departmentIds.Count > 0)
            await context.OutsourceContactColumns.Where(c => departmentIds.Contains(c.DepartmentId)).ExecuteDeleteAsync(ct);
        await context.OutsourceContactDepartments.Where(d => departmentIds.Contains(d.Id)).ExecuteDeleteAsync(ct);
    }

    private static async Task CopyDepartmentAsync(
        YfDbContext context, ulong targetVendorId, string targetVendorName, OutsourceContactDepartment source,
        List<OutsourceContactColumn> sourceColumns, List<OutsourceVendorContactRow> sourceRows, List<OutsourceContactCell> sourceCells,
        ulong actorId, DateTime now, CancellationToken ct)
    {
        var department = new OutsourceContactDepartment
        {
            VendorId = targetVendorId,
            Name = source.Name.Trim(),
            OrgId = source.OrgId,
            SortNo = source.SortNo,
            InternalTitle = source.InternalTitle,
            // The source title usually names the source vendor, which the target vendor must not see in its portal.
            VendorTitle = DefaultVendorTitle(targetVendorName),
            HeaderNote = source.HeaderNote,
            VendorHeaderNote = "",
            Version = 1,
        };
        context.OutsourceContactDepartments.Add(department);
        await context.SaveChangesAsync(ct);
        var columnMap = new Dictionary<ulong, ulong>();
        foreach (var sourceColumn in sourceColumns.Where(c => c.DepartmentId == source.Id).OrderBy(c => c.SortNo))
        {
            var column = new OutsourceContactColumn
            {
                DepartmentId = department.Id,
                Side = sourceColumn.Side,
                Name = sourceColumn.Name,
                Kind = sourceColumn.Kind,
                SortNo = sourceColumn.SortNo,
            };
            context.OutsourceContactColumns.Add(column);
            await context.SaveChangesAsync(ct);
            columnMap[sourceColumn.Id] = column.Id;
        }
        foreach (var sourceRow in sourceRows.Where(r => r.DepartmentId == source.Id))
        {
            var row = new OutsourceVendorContactRow
            {
                VendorId = targetVendorId, DepartmentId = department.Id, SortNo = sourceRow.SortNo, Project = sourceRow.Project,
                InternalNote = "", InternalWindow = "", InternalManager = "", VendorWindow = "", VendorManager = "",
                VendorProject = "", Handoff = "", GroupChat = "", Remark = "", Version = 1,
                UpdatedBy = actorId, CreatedAt = now, UpdatedAt = now,
            };
            context.OutsourceVendorContactRows.Add(row);
            await context.SaveChangesAsync(ct);
            foreach (var (sourceColumnId, targetColumnId) in columnMap)
            {
                var sourceColumn = sourceColumns.Single(c => c.Id == sourceColumnId);
                var sourceCell = sourceCells.SingleOrDefault(c => c.RowId == sourceRow.Id && c.ColumnId == sourceColumnId);
                var copyText = sourceColumn.Side == "INTERNAL" ? sourceCell?.Text ?? "" : "";
                context.OutsourceContactCells.Add(new OutsourceContactCell
                {
                    RowId = row.Id,
                    ColumnId = targetColumnId,
                    Text = copyText,
                    MergeUp = sourceColumn.Side == "INTERNAL" ? sourceCell?.MergeUp ?? 0 : 0,
                    MergeLeft = sourceColumn.Side == "INTERNAL" ? sourceCell?.MergeLeft ?? 0 : 0,
                });
            }
        }
        await context.SaveChangesAsync(ct);
    }
}
