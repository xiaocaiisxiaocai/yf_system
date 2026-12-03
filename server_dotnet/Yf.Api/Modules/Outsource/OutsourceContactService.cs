using System.Data;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Per-vendor contact sheets (外协管理设定 → 厂商与账号): one sheet per ODM/OEMA vendor with unified columns,
/// free rows, a 串接工作 text and people referenced from a shared master (<see cref="OutsourceContactPerson"/>).
/// </summary>
public sealed partial class OutsourceContactService(IDbContextFactory<YfDbContext> dbFactory, AuditService audit)
{
    private const int MaximumPeoplePerSlot = 20;
    private const int MaximumRowsPerSheet = 200;
    private const int MaximumHandoffLength = 4000;
    private const int MaximumHeaderNoteLength = 2000;
    private const string VersionConflictMessage = "联络表数据已被他人修改，请刷新后重试";

    private static async Task<MySqlNamedLock> LockContactWritesAsync(
        YfDbContext context, CurrentUser actor, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        // Serialize writes to the sheets and the people master. The caller keeps the lease until commit or rollback.
        await context.Database.OpenConnectionAsync(ct);
        var connection = context.Database.Connection();
        return await MySqlNamedLock.TryAcquireAsync(connection, MySqlNamedLock.Name("contact-sheets", connection.Database), 10, ct)
            ?? throw ApiException.Conflict("联络表正在更新，请稍后重试");
    }

    private Task WriteAuditAsync(YfDbContext context, ulong actorId, string action, string targetType, ulong? targetId, object detail, CancellationToken ct) =>
        audit.WriteAsync(context.Database.Connection(), context.Database.RequireTransaction(), actorId,
            action, targetType, targetId, detail, null, ct);

    // =========================================================================
    // 1. READ & EXPORT
    // =========================================================================

    public async Task<OutsourceVendorSheetResponse> GetSheetAsync(CurrentUser actor, ulong vendorId, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct);
        var codes = await AccessService.PermissionCodesAsync(context.Database.Connection(), null, actor.Id, ct);
        var canManage = codes.Contains(OutsourcePermissions.ContactManage, StringComparer.Ordinal);
        return await LoadSheetAsync(context, vendorId, canManage, ct);
    }

    public async Task<OutsourceExport> ExportAsync(CurrentUser actor, ulong vendorId, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct);
        var sheet = await LoadSheetAsync(context, vendorId, false, ct);
        var lines = sheet.Rows.Select(r => new OutsourceSheetExport.Line(
            r.Project, r.InternalNote, r.GroupChat, r.Remark, r.MergeUp,
            ToExport(r.InternalWindow), ToExport(r.InternalManager), ToExport(r.VendorWindow), ToExport(r.VendorManager))).ToArray();
        var bytes = OutsourceSheetExport.Build(sheet.VendorName, sheet.HandoffText, sheet.HeaderNote, lines, includeInternalNote: true);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)).ToString("yyyyMMdd");
        return new(bytes, $"对接联络表_{sheet.VendorName}_{today}.xlsx");
    }

    private static OutsourceSheetExport.Person[] ToExport(OutsourceSheetPersonResponse[] people) =>
        people.Select(p => new OutsourceSheetExport.Person(p.Name, p.Phone, p.Email, p.Wechat)).ToArray();

    private static async Task<OutsourceVendorSheetResponse> LoadSheetAsync(
        YfDbContext context, ulong vendorId, bool canManage, CancellationToken ct)
    {
        var vendorName = await context.OemCompanies.AsNoTracking()
            .Where(v => v.Id == vendorId).Select(v => v.Name).SingleOrDefaultAsync(ct)
            ?? throw ApiException.NotFound("厂商不存在");
        var sheet = await context.OutsourceVendorContactSheets.AsNoTracking().SingleOrDefaultAsync(s => s.VendorId == vendorId, ct);
        var rows = await context.OutsourceVendorContactRows.AsNoTracking()
            .Where(r => r.VendorId == vendorId).OrderBy(r => r.SortNo).ThenBy(r => r.Id).ToArrayAsync(ct);
        var responses = await BuildRowResponsesAsync(context, rows, ct);
        return new(vendorId, vendorName, sheet?.HandoffText ?? "", sheet?.HeaderNote ?? "", sheet?.Version ?? 0, responses, canManage);
    }

    private static async Task<OutsourceSheetRowResponse[]> BuildRowResponsesAsync(
        YfDbContext context, OutsourceVendorContactRow[] rows, CancellationToken ct)
    {
        if (rows.Length == 0) return [];
        var rowIds = rows.Select(r => r.Id).ToArray();
        var links = await context.OutsourceVendorContactRowPeople.AsNoTracking()
            .Where(x => rowIds.Contains(x.RowId)).ToArrayAsync(ct);
        var personIds = links.Select(x => x.PersonId).Distinct().ToArray();
        var people = personIds.Length == 0
            ? new Dictionary<ulong, OutsourceContactPerson>()
            : await context.OutsourceContactPeople.AsNoTracking().Where(p => personIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        OutsourceSheetPersonResponse[] Slot(ulong rowId, string slot) => links
            .Where(x => x.RowId == rowId && x.Slot == slot).OrderBy(x => x.SortNo).ThenBy(x => x.PersonId)
            .Where(x => people.ContainsKey(x.PersonId))
            .Select(x =>
            {
                var p = people[x.PersonId];
                return new OutsourceSheetPersonResponse(p.Id, p.Kind, p.Name, p.Phone, p.Email, p.Wechat, p.ScopeType, p.Status);
            }).ToArray();

        return rows.Select(r => new OutsourceSheetRowResponse(
            r.Id, r.SortNo, r.Project, r.InternalNote, r.GroupChat, r.Remark, r.Version, r.MergeUp,
            Slot(r.Id, ContactSlots.InternalWindow), Slot(r.Id, ContactSlots.InternalManager),
            Slot(r.Id, ContactSlots.VendorWindow), Slot(r.Id, ContactSlots.VendorManager))).ToArray();
    }

    // =========================================================================
    // 2. 串接工作 (per-vendor text) & COPY FROM ANOTHER VENDOR
    // =========================================================================

    public Task<OutsourceVendorSheetResponse> SaveHandoffAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetHandoffUpdate request, CancellationToken ct) =>
        SaveSheetTextAsync(actor, vendorId, request.ExpectedVersion,
            NormalizeText(request.HandoffText, MaximumHandoffLength, "串接工作"), null, ct);

    public Task<OutsourceVendorSheetResponse> SaveHeaderNoteAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetHeaderNoteUpdate request, CancellationToken ct) =>
        SaveSheetTextAsync(actor, vendorId, request.ExpectedVersion,
            null, NormalizeText(request.HeaderNote, MaximumHeaderNoteLength, "表头说明"), ct);

    /// <summary>Saves the sheet-level texts (串接工作 and/or 表头说明); a null text stays as it is.</summary>
    private async Task<OutsourceVendorSheetResponse> SaveSheetTextAsync(
        CurrentUser actor, ulong vendorId, uint? expectedVersion, string? handoff, string? headerNote, CancellationToken ct)
    {
        var request = new OutsourceSheetHandoffUpdate(handoff, expectedVersion);
        var text = handoff ?? headerNote ?? "";
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        await RequireVendorAsync(context, vendorId, ct);

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var sheet = await context.OutsourceVendorContactSheets
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_sheets WHERE vendor_id={vendorId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (sheet is null)
        {
            if (request.ExpectedVersion is > 0) throw ApiException.VersionConflict(VersionConflictMessage);
            context.OutsourceVendorContactSheets.Add(new OutsourceVendorContactSheet
            {
                VendorId = vendorId, HandoffText = handoff ?? "", HeaderNote = headerNote ?? "", Version = 1, UpdatedBy = actor.Id, UpdatedAt = now,
            });
        }
        else
        {
            if (request.ExpectedVersion is { } v && v != sheet.Version) throw ApiException.VersionConflict(VersionConflictMessage);
            if (handoff is not null) sheet.HandoffText = handoff;
            if (headerNote is not null) sheet.HeaderNote = headerNote;
            sheet.Version += 1;
            sheet.UpdatedBy = actor.Id;
            sheet.UpdatedAt = now;
        }
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_SHEET", "oem_company", vendorId,
            new { targetName = handoff is null ? "表头说明" : "串接工作", operation = handoff is null ? "HEADER_NOTE" : "HANDOFF", length = text.Length }, ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, vendorId, true, ct);
    }

    public async Task<OutsourceVendorSheetResponse> CopyFromAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetCopyRequest request, CancellationToken ct)
    {
        if (request.SourceVendorId == vendorId) throw ApiException.BadRequest("请选择其他厂商作为复制来源");
        if (!request.IncludeRows && !request.IncludeHandoff) throw ApiException.BadRequest("请至少选择复制串接工作或联络行");

        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        await RequireVendorAsync(context, vendorId, ct);
        await RequireVendorAsync(context, request.SourceVendorId, ct);

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var copiedRows = 0;
        if (request.IncludeHandoff)
        {
            var sourceText = await context.OutsourceVendorContactSheets.AsNoTracking()
                .Where(s => s.VendorId == request.SourceVendorId).Select(s => s.HandoffText).SingleOrDefaultAsync(ct) ?? "";
            var sheet = await context.OutsourceVendorContactSheets
                .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_sheets WHERE vendor_id={vendorId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (sheet is null)
                context.OutsourceVendorContactSheets.Add(new OutsourceVendorContactSheet
                {
                    VendorId = vendorId, HandoffText = sourceText, Version = 1, UpdatedBy = actor.Id, UpdatedAt = now,
                });
            else
            {
                sheet.HandoffText = sourceText;
                sheet.Version += 1;
                sheet.UpdatedBy = actor.Id;
                sheet.UpdatedAt = now;
            }
            await context.SaveChangesAsync(ct);
        }

        if (request.IncludeRows)
        {
            var target = await context.OutsourceVendorContactRows
                .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} FOR UPDATE")
                .ToListAsync(ct);
            if (request.ReplaceRows)
            {
                await context.OutsourceVendorContactRows.Where(r => r.VendorId == vendorId).ExecuteDeleteAsync(ct);
                target.Clear();
            }
            var source = await context.OutsourceVendorContactRows.AsNoTracking()
                .Where(r => r.VendorId == request.SourceVendorId).OrderBy(r => r.SortNo).ThenBy(r => r.Id).ToArrayAsync(ct);
            if (target.Count + source.Length > MaximumRowsPerSheet)
                throw ApiException.BadRequest($"每家厂商最多 {MaximumRowsPerSheet} 行联络行");
            var sourceIds = source.Select(r => r.Id).ToArray();
            // Only the internal side is shared between vendors: vendor people and the vendor-facing remark belong to one vendor.
            var sourceLinks = sourceIds.Length == 0
                ? []
                : await context.OutsourceVendorContactRowPeople.AsNoTracking()
                    .Where(x => sourceIds.Contains(x.RowId) && (x.Slot == ContactSlots.InternalWindow || x.Slot == ContactSlots.InternalManager))
                    .ToArrayAsync(ct);
            var sort = target.Select(r => r.SortNo).DefaultIfEmpty(0).Max();
            foreach (var row in source)
            {
                sort += 10;
                var copy = new OutsourceVendorContactRow
                {
                    VendorId = vendorId, SortNo = sort, Project = row.Project, InternalNote = row.InternalNote,
                    GroupChat = row.GroupChat, Remark = "", MergeUp = row.MergeUp & ContactCells.InternalBits,
                    Version = 1, UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
                };
                context.OutsourceVendorContactRows.Add(copy);
                await context.SaveChangesAsync(ct);
                context.OutsourceVendorContactRowPeople.AddRange(sourceLinks.Where(x => x.RowId == row.Id)
                    .Select(x => new OutsourceVendorContactRowPerson { RowId = copy.Id, Slot = x.Slot, PersonId = x.PersonId, SortNo = x.SortNo }));
                await context.SaveChangesAsync(ct);
                copiedRows++;
            }
        }

        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_SHEET", "oem_company", vendorId,
            new { targetName = "复制其他厂商联络表", operation = "COPY", request.SourceVendorId, request.IncludeRows, request.IncludeHandoff, request.ReplaceRows, copiedRows }, ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, vendorId, true, ct);
    }

    // =========================================================================
    // 3. ROWS
    // =========================================================================

    public async Task<OutsourceSheetRowResponse> CreateRowAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetRowUpsert request, CancellationToken ct)
    {
        var fields = ValidateRowFields(request);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        await RequireVendorAsync(context, vendorId, ct);

        var rows = await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} FOR UPDATE")
            .ToListAsync(ct);
        if (rows.Count >= MaximumRowsPerSheet) throw ApiException.BadRequest($"每家厂商最多 {MaximumRowsPerSheet} 行联络行");
        var slots = await ResolveSlotsAsync(context, vendorId, request, new HashSet<(string Slot, ulong PersonId)>(), ct);

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var entity = new OutsourceVendorContactRow
        {
            VendorId = vendorId, SortNo = rows.Select(r => r.SortNo).DefaultIfEmpty(0).Max() + 10,
            Project = fields.Project, InternalNote = fields.InternalNote, GroupChat = fields.GroupChat, Remark = fields.Remark,
            Version = 1, UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
        };
        context.OutsourceVendorContactRows.Add(entity);
        await context.SaveChangesAsync(ct);
        ReplaceSlots(context, entity.Id, slots);
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "outsource_vendor_contact_row", entity.Id,
            new { targetName = entity.Project, operation = "CREATE", vendorId }, ct);
        await tx.CommitAsync(ct);
        return await LoadRowAsync(context, entity.Id, ct);
    }

    public async Task<OutsourceSheetRowResponse> UpdateRowAsync(
        CurrentUser actor, ulong vendorId, ulong rowId, OutsourceSheetRowUpsert request, CancellationToken ct)
    {
        var fields = ValidateRowFields(request);
        var expected = request.ExpectedVersion ?? throw ApiException.BadRequest("缺少行版本，请刷新后重试");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);

        var row = await LockRowAsync(context, vendorId, rowId, ct);
        if (row.Version != expected) throw ApiException.VersionConflict(VersionConflictMessage);
        var existing = await context.OutsourceVendorContactRowPeople.AsNoTracking().Where(x => x.RowId == rowId).ToListAsync(ct);
        var existingKeys = existing.Select(x => (x.Slot, x.PersonId)).ToHashSet();
        var slots = await ResolveSlotsAsync(context, vendorId, request, existingKeys, ct);

        row.Project = fields.Project;
        row.InternalNote = fields.InternalNote;
        row.GroupChat = fields.GroupChat;
        row.Remark = fields.Remark;
        row.Version += 1;
        row.UpdatedBy = actor.Id;
        row.UpdatedAt = await DbClock.UtcNowAsync(context, ct, 3);
        await context.OutsourceVendorContactRowPeople.Where(x => x.RowId == rowId).ExecuteDeleteAsync(ct);
        ReplaceSlots(context, rowId, slots);
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "outsource_vendor_contact_row", rowId,
            new { targetName = row.Project, operation = "UPDATE", vendorId }, ct);
        await tx.CommitAsync(ct);
        return await LoadRowAsync(context, rowId, ct);
    }

    public async Task<EmptyResponse> DeleteRowAsync(
        CurrentUser actor, ulong vendorId, ulong rowId, uint expectedVersion, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var row = await LockRowAsync(context, vendorId, rowId, ct);
        if (row.Version != expectedVersion) throw ApiException.VersionConflict(VersionConflictMessage);
        await context.OutsourceVendorContactRows.Where(x => x.Id == rowId).ExecuteDeleteAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "outsource_vendor_contact_row", rowId,
            new { targetName = row.Project, operation = "DELETE", vendorId }, ct);
        await tx.CommitAsync(ct);
        return EmptyResponse.Instance;
    }

    public async Task<OutsourceSheetRowResponse> DuplicateRowAsync(
        CurrentUser actor, ulong vendorId, ulong rowId, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var source = await LockRowAsync(context, vendorId, rowId, ct);
        var rows = await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} ORDER BY sort_no, id FOR UPDATE")
            .ToListAsync(ct);
        if (rows.Count >= MaximumRowsPerSheet) throw ApiException.BadRequest($"每家厂商最多 {MaximumRowsPerSheet} 行联络行");
        var links = await context.OutsourceVendorContactRowPeople.AsNoTracking().Where(x => x.RowId == rowId).ToArrayAsync(ct);

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var copy = new OutsourceVendorContactRow
        {
            VendorId = vendorId, SortNo = 0, Project = source.Project, InternalNote = source.InternalNote,
            GroupChat = source.GroupChat, Remark = source.Remark, Version = 1, UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
        };
        rows.Insert(rows.FindIndex(r => r.Id == rowId) + 1, copy);
        for (var i = 0; i < rows.Count; i++) rows[i].SortNo = (i + 1) * 10;
        context.OutsourceVendorContactRows.Add(copy);
        await context.SaveChangesAsync(ct);
        context.OutsourceVendorContactRowPeople.AddRange(links
            .Select(x => new OutsourceVendorContactRowPerson { RowId = copy.Id, Slot = x.Slot, PersonId = x.PersonId, SortNo = x.SortNo }));
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "outsource_vendor_contact_row", copy.Id,
            new { targetName = copy.Project, operation = "DUPLICATE", sourceRowId = rowId, vendorId }, ct);
        await tx.CommitAsync(ct);
        return await LoadRowAsync(context, copy.Id, ct);
    }

    public async Task<EmptyResponse> ReorderRowsAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetRowOrderRequest request, CancellationToken ct)
    {
        var ids = request.RowIds ?? throw ApiException.BadRequest("请提供行顺序");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var rows = await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} FOR UPDATE")
            .ToListAsync(ct);
        if (ids.Length != rows.Count || ids.Distinct().Count() != ids.Length || !ids.ToHashSet().SetEquals(rows.Select(r => r.Id)))
            throw ApiException.VersionConflict(VersionConflictMessage);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        for (var i = 0; i < ids.Length; i++)
        {
            var row = rows.Single(r => r.Id == ids[i]);
            row.SortNo = (i + 1) * 10;
            row.UpdatedBy = actor.Id;
            row.UpdatedAt = now;
        }
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "oem_company", vendorId,
            new { targetName = "联络表行顺序", operation = "REORDER", count = ids.Length }, ct);
        await tx.CommitAsync(ct);
        return EmptyResponse.Instance;
    }

    // =========================================================================
    // 4. HELPERS
    // =========================================================================

    private sealed record RowFields(string Project, string InternalNote, string GroupChat, string Remark);

    private static RowFields ValidateRowFields(OutsourceSheetRowUpsert request)
    {
        var project = request.Project?.Trim() ?? "";
        if (project.Length == 0 || project.EnumerateRunes().Count() > 64)
            throw ApiException.BadRequest("项目不能为空且不超过 64 个字符");
        return new(
            project,
            NormalizeText(request.InternalNote, 1000, "内部备注"),
            NormalizeText(request.GroupChat, 200, "群聊名"),
            NormalizeText(request.Remark, 1000, "备注"));
    }

    private static string NormalizeText(string? value, int max, string label)
    {
        var text = (value ?? "").Replace("\r\n", "\n").Trim();
        if (text.EnumerateRunes().Count() > max) throw ApiException.BadRequest($"{label}不超过 {max} 个字符");
        return text;
    }

    private static async Task RequireVendorAsync(YfDbContext context, ulong vendorId, CancellationToken ct)
    {
        if (!await context.OemCompanies.AsNoTracking().AnyAsync(v => v.Id == vendorId, ct))
            throw ApiException.NotFound("厂商不存在");
    }

    private static async Task<OutsourceVendorContactRow> LockRowAsync(YfDbContext context, ulong vendorId, ulong rowId, CancellationToken ct) =>
        await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE id={rowId} AND vendor_id={vendorId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("联络行不存在或已被删除");

    private static async Task<OutsourceSheetRowResponse> LoadRowAsync(YfDbContext context, ulong rowId, CancellationToken ct)
    {
        var row = await context.OutsourceVendorContactRows.AsNoTracking().SingleAsync(r => r.Id == rowId, ct);
        return (await BuildRowResponsesAsync(context, [row], ct))[0];
    }

    /// <summary>Validates the four people lists. People already in the row may stay even when disabled; new picks must be active and on the right side.</summary>
    private static async Task<Dictionary<string, ulong[]>> ResolveSlotsAsync(
        YfDbContext context, ulong vendorId, OutsourceSheetRowUpsert request,
        IReadOnlySet<(string Slot, ulong PersonId)> existing, CancellationToken ct)
    {
        var requested = new Dictionary<string, ulong[]>
        {
            [ContactSlots.InternalWindow] = Distinct(request.InternalWindow),
            [ContactSlots.InternalManager] = Distinct(request.InternalManager),
            [ContactSlots.VendorWindow] = Distinct(request.VendorWindow),
            [ContactSlots.VendorManager] = Distinct(request.VendorManager),
        };
        var allIds = requested.Values.SelectMany(x => x).Distinct().ToArray();
        var people = allIds.Length == 0
            ? new Dictionary<ulong, OutsourceContactPerson>()
            : await context.OutsourceContactPeople.AsNoTracking().Where(p => allIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        foreach (var (slot, ids) in requested)
        {
            if (ids.Length > MaximumPeoplePerSlot) throw ApiException.BadRequest($"每个位置最多 {MaximumPeoplePerSlot} 人");
            foreach (var id in ids)
            {
                if (!people.TryGetValue(id, out var person)) throw ApiException.BadRequest("所选人员不存在，请刷新后重试");
                var vendorSide = ContactSlots.IsVendorSide(slot);
                if (vendorSide ? person.ScopeType != ContactPersonScopes.Vendor || person.VendorId != vendorId
                               : person.ScopeType != ContactPersonScopes.Internal)
                    throw ApiException.BadRequest(vendorSide ? "厂商窗口/主管只能选择该厂商的人员" : "内部窗口/主管只能选择内部人员");
                if (person.Status != AccountStatuses.Active && !existing.Contains((slot, id)))
                    throw ApiException.BadRequest($"「{person.Name}」已停用，不能新增到联络行");
            }
        }
        return requested;
    }

    private static ulong[] Distinct(ulong[]? ids) => (ids ?? []).Where(i => i > 0).Distinct().ToArray();

    private static void ReplaceSlots(
        YfDbContext context, ulong rowId, Dictionary<string, ulong[]> slots)
    {
        foreach (var (slot, ids) in slots)
            for (var i = 0; i < ids.Length; i++)
                context.OutsourceVendorContactRowPeople.Add(new OutsourceVendorContactRowPerson
                { RowId = rowId, Slot = slot, PersonId = ids[i], SortNo = i });
    }
}
