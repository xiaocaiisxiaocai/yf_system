using System.Data;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// 编辑 → 保存: the contact sheet page keeps every change of an editing session on the page and saves them together. The request
/// carries the versions the page started from; they are compared once, before anything is written, and the steps are then replayed in
/// order through the same rules as the single-change endpoints (limits, names, permissions, audit), all in one transaction.
/// New departments, columns and rows carry negative temporary ids that later steps refer to.
/// </summary>
public sealed partial class OutsourceContactService
{
    private const int MaximumSaveOperations = 500;
    private const int MaximumSaveCells = 4000;

    /// <summary>The version a write expects. A batch save compares its base versions up front and replays its steps unchecked.</summary>
    private readonly record struct ExpectedVersion(bool Check, uint? Value)
    {
        public void Require(uint current)
        {
            if (Check && Value != current) throw ApiException.VersionConflict(VersionConflictMessage);
        }
    }

    private static ExpectedVersion Checked(uint? value) => new(true, value);

    private static readonly ExpectedVersion Unchecked = new(false, null);

    /// <summary>One write: serialized with the other sheet writes, authorized, run in one transaction and answered with the fresh sheet.</summary>
    private async Task<OutsourceVendorSheetResponse> WriteSheetAsync(
        CurrentUser actor, ulong vendorId, Func<YfDbContext, CurrentUser, ContactScope, Task> write, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);
        await write(context, actor, await ScopeAsync(context, actor, ct));
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    /// <summary>
    /// Rows, columns and cells removed with ExecuteDelete stay tracked (a batch save locks every row of the sheet first). Forget them
    /// before an EF Remove of their parent, or EF would cascade a second DELETE to rows that are already gone, and so a later step of
    /// the same save cannot write them back.
    /// </summary>
    private static void ForgetDeleted(YfDbContext context, IReadOnlyCollection<ulong> rowIds, IReadOnlyCollection<ulong> columnIds)
    {
        ForgetCells(context, rowIds, columnIds);
        foreach (var entry in context.ChangeTracker.Entries<OutsourceVendorContactRow>().Where(e => rowIds.Contains(e.Entity.Id)).ToList())
            entry.State = EntityState.Detached;
        foreach (var entry in context.ChangeTracker.Entries<OutsourceContactColumn>().Where(e => columnIds.Contains(e.Entity.Id)).ToList())
            entry.State = EntityState.Detached;
    }

    /// <summary>Forgets only the tracked cells of these rows or columns (the column itself is still removed through EF).</summary>
    private static void ForgetCells(YfDbContext context, IReadOnlyCollection<ulong> rowIds, IReadOnlyCollection<ulong> columnIds)
    {
        foreach (var entry in context.ChangeTracker.Entries<OutsourceContactCell>()
                     .Where(e => rowIds.Contains(e.Entity.RowId) || columnIds.Contains(e.Entity.ColumnId)).ToList())
            entry.State = EntityState.Detached;
    }

    public Task<OutsourceVendorSheetResponse> SaveSheetAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetSaveRequest request, CancellationToken ct)
    {
        var operations = request.Operations ?? [];
        if (operations.Length == 0) throw ApiException.BadRequest("没有要保存的修改");
        if (operations.Length > MaximumSaveOperations) throw ApiException.BadRequest($"一次最多保存 {MaximumSaveOperations} 步修改");
        if (operations.Sum(o => o.Cells?.Length ?? 0) > MaximumSaveCells)
            throw ApiException.BadRequest($"一次最多修改 {MaximumSaveCells} 个单元格");
        var departmentBase = BaseVersions(request.Departments);
        var rowBase = BaseVersions(request.Rows);
        return WriteSheetAsync(actor, vendorId, async (context, current, scope) =>
        {
            await RequireVendorAsync(context, vendorId, ct);
            await CheckSaveBaseAsync(context, vendorId, request.ExpectedSheetVersion, departmentBase, rowBase, operations, ct);
            var ids = new SaveIds();
            foreach (var operation in operations)
                await ApplySaveOperationAsync(context, current, scope, vendorId, operation, ids, ct);
        }, ct);
    }

    private static Dictionary<ulong, uint> BaseVersions(OutsourceSheetSaveVersion[]? versions)
    {
        var map = new Dictionary<ulong, uint>();
        foreach (var version in versions ?? [])
            if (!map.TryAdd(version.Id, version.Version)) throw ApiException.BadRequest("同一项的版本只能提交一次");
        return map;
    }

    /// <summary>
    /// Compares what the page started from with the database before anything is written. Every existing department or row that a
    /// versioned step changes must come with its starting version, so a save never overwrites someone else's newer change unseen.
    /// </summary>
    private static async Task CheckSaveBaseAsync(
        YfDbContext context, ulong vendorId, uint? expectedSheetVersion, Dictionary<ulong, uint> departmentBase, Dictionary<ulong, uint> rowBase,
        OutsourceSheetSaveOperation[] operations, CancellationToken ct)
    {
        if (operations.Any(o => o.Kind == "addDepartment"))
        {
            var expected = expectedSheetVersion ?? throw ApiException.BadRequest("缺少联络表版本，请刷新后重试");
            var sheet = await LockSheetAsync(context, vendorId, ct);
            if ((sheet?.Version ?? 0) != expected) throw ApiException.VersionConflict(VersionConflictMessage);
        }
        var departments = (await LockDepartmentsAsync(context, vendorId, ct)).ToDictionary(d => d.Id, d => d.Version);
        foreach (var (id, version) in departmentBase)
            if (!departments.TryGetValue(id, out var current) || current != version) throw ApiException.VersionConflict(VersionConflictMessage);
        var rows = (await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} FOR UPDATE")
            .ToListAsync(ct)).ToDictionary(r => r.Id, r => r.Version);
        foreach (var (id, version) in rowBase)
            if (!rows.TryGetValue(id, out var current) || current != version) throw ApiException.VersionConflict(VersionConflictMessage);

        var columnIds = operations.Where(o => o.Kind is "renameColumn" or "deleteColumn" && o.ColumnId > 0)
            .Select(o => (ulong)o.ColumnId!.Value).Distinct().ToArray();
        var columnDepartments = columnIds.Length == 0
            ? new Dictionary<ulong, ulong>()
            : await context.OutsourceContactColumns.AsNoTracking().Where(c => columnIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.DepartmentId, ct);
        foreach (var operation in operations)
        {
            ulong? department = null;
            if (operation.Kind is "updateDepartment" or "deleteDepartment" or "addColumn" or "orderColumns" && operation.DepartmentId > 0)
                department = (ulong)operation.DepartmentId!.Value;
            else if (operation.Kind is "renameColumn" or "deleteColumn" && operation.ColumnId > 0)
                department = columnDepartments.TryGetValue((ulong)operation.ColumnId!.Value, out var owner)
                    ? owner : throw ApiException.VersionConflict(VersionConflictMessage);
            if (department is ulong departmentId && !departmentBase.ContainsKey(departmentId))
                throw ApiException.BadRequest("缺少部门版本，请刷新后重试");

            var changedRows = operation.Kind switch
            {
                "deleteRow" when operation.RowId > 0 => [(ulong)operation.RowId!.Value],
                "cells" => (operation.Cells ?? []).Where(c => c.RowId > 0).Select(c => (ulong)c.RowId).ToArray(),
                _ => Array.Empty<ulong>(),
            };
            if (changedRows.Any(id => !rowBase.ContainsKey(id))) throw ApiException.BadRequest("缺少联络行版本，请刷新后重试");
        }
    }

    private async Task ApplySaveOperationAsync(
        YfDbContext context, CurrentUser actor, ContactScope scope, ulong vendorId, OutsourceSheetSaveOperation operation, SaveIds ids, CancellationToken ct)
    {
        switch (operation.Kind)
        {
            case "addDepartment":
            {
                var newId = ids.NewDepartment(operation.NewId);
                var columnIds = operation.NewColumnIds ?? [];
                if (columnIds.Length != StandardColumns.Length) throw ApiException.BadRequest("新部门的列编号不完整");
                var (department, columns) = await CreateDepartmentCoreAsync(
                    context, actor, scope, vendorId, operation.OrgId ?? throw ApiException.BadRequest("请选择部门"), Unchecked, ct);
                ids.Departments[newId] = department.Id;
                for (var i = 0; i < columns.Count; i++) ids.Columns[ids.NewColumn(columnIds[i])] = columns[i].Id;
                break;
            }
            case "updateDepartment":
                await UpdateDepartmentCoreAsync(context, actor, scope, vendorId, ids.Department(operation.DepartmentId),
                    NormalizeTitle(operation.InternalTitle, "迅得表头"), NormalizeTitle(operation.VendorTitle, "厂商表头"),
                    NormalizeText(operation.HeaderNote, MaximumHeaderNoteLength, "表头说明"),
                    NormalizeText(operation.VendorHeaderNote, MaximumHeaderNoteLength, "厂商表头说明"), Unchecked, ct);
                break;
            case "orderDepartments":
                await ReorderDepartmentsCoreAsync(context, actor, scope, vendorId,
                    (operation.Order ?? throw ApiException.BadRequest("请提供部门顺序")).Select(id => ids.Department(id)).ToArray(), ct);
                break;
            case "deleteDepartment":
            {
                var departmentId = ids.Department(operation.DepartmentId);
                var rowIds = await context.OutsourceVendorContactRows.Where(r => r.DepartmentId == departmentId).Select(r => r.Id).ToListAsync(ct);
                var columnIds = await context.OutsourceContactColumns.Where(c => c.DepartmentId == departmentId).Select(c => c.Id).ToListAsync(ct);
                // The page asked before saving; deleting a department with rows needs no second confirmation here.
                await DeleteDepartmentCoreAsync(context, actor, scope, vendorId, departmentId, Unchecked, true, ct);
                ids.DeletedDepartments.Add(departmentId);
                ids.DeletedRows.UnionWith(rowIds);
                ids.DeletedColumns.UnionWith(columnIds);
                break;
            }
            case "addColumn":
            {
                var newId = ids.NewColumn(operation.NewId);
                var column = await CreateColumnCoreAsync(context, actor, scope, vendorId, ids.Department(operation.DepartmentId),
                    NormalizeSide(operation.Side), Unchecked, ct);
                ids.Columns[newId] = column.Id;
                break;
            }
            case "renameColumn":
                await RenameColumnCoreAsync(context, actor, scope, vendorId, ids.Column(operation.ColumnId),
                    NormalizeColumnName(operation.Name), Unchecked, ct);
                break;
            case "orderColumns":
                await ReorderColumnsCoreAsync(context, actor, scope, vendorId, ids.Department(operation.DepartmentId), NormalizeSide(operation.Side),
                    (operation.Order ?? throw ApiException.BadRequest("请提供列顺序")).Select(id => ids.Column(id)).ToArray(), Unchecked, ct);
                break;
            case "deleteColumn":
            {
                var columnId = ids.Column(operation.ColumnId);
                await DeleteColumnCoreAsync(context, actor, scope, vendorId, columnId, Unchecked, true, ct);
                ids.DeletedColumns.Add(columnId);
                break;
            }
            case "addRow":
            {
                var newId = ids.NewRow(operation.NewId);
                var row = await CreateDepartmentRowCoreAsync(context, actor, scope, vendorId, ids.Department(operation.DepartmentId),
                    ValidateProject(operation.Project ?? ""), ct);
                ids.Rows[newId] = row.Id;
                break;
            }
            case "deleteRow":
            {
                var rowId = ids.Row(operation.RowId);
                await DeleteRowCoreAsync(context, actor, scope, vendorId, rowId, Unchecked, ct);
                ids.DeletedRows.Add(rowId);
                break;
            }
            case "cells":
            {
                var edits = ValidateCellEdits((operation.Cells ?? [])
                    .Select(c => new OutsourceCellEdit(ids.Row(c.RowId), 0, null, c.Text, c.Merge, ids.Column(c.ColumnId), c.MergeLeft)).ToArray());
                await ApplyCellsCoreAsync(context, actor, scope, vendorId, edits, false, ct);
                break;
            }
            default:
                throw ApiException.BadRequest("不支持的修改");
        }
    }

    /// <summary>Maps the page's temporary ids (negative) to the ids created by earlier steps, and refuses steps on deleted items.</summary>
    private sealed class SaveIds
    {
        public Dictionary<long, ulong> Departments { get; } = [];
        public Dictionary<long, ulong> Columns { get; } = [];
        public Dictionary<long, ulong> Rows { get; } = [];
        public HashSet<ulong> DeletedDepartments { get; } = [];
        public HashSet<ulong> DeletedColumns { get; } = [];
        public HashSet<ulong> DeletedRows { get; } = [];

        public ulong Department(long? id) => Resolve(id, Departments, DeletedDepartments, "部门");
        public ulong Column(long? id) => Resolve(id, Columns, DeletedColumns, "列");
        public ulong Row(long? id) => Resolve(id, Rows, DeletedRows, "联络行");
        public long NewDepartment(long? id) => Fresh(id, Departments);
        public long NewColumn(long? id) => Fresh(id, Columns);
        public long NewRow(long? id) => Fresh(id, Rows);

        private static ulong Resolve(long? id, Dictionary<long, ulong> created, HashSet<ulong> deleted, string label)
        {
            var resolved = id switch
            {
                > 0 => (ulong)id.Value,
                < 0 when created.TryGetValue(id.Value, out var mapped) => mapped,
                _ => throw ApiException.BadRequest($"保存的修改引用了不存在的{label}"),
            };
            if (deleted.Contains(resolved)) throw ApiException.BadRequest($"保存的修改引用了已删除的{label}");
            return resolved;
        }

        private static long Fresh(long? id, Dictionary<long, ulong> created)
        {
            if (id is not < 0 || created.ContainsKey(id.Value)) throw ApiException.BadRequest("新增的项需要一个未用过的临时编号");
            return id.Value;
        }
    }
}
