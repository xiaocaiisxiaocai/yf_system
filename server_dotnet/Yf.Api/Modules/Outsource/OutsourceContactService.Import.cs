using System.Data;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

public sealed partial class OutsourceContactService
{
    internal const int MaximumImportRows = 200;

    private sealed class ImportPlanRow
    {
        public required OutsourceSheetImportRow Source { get; init; }
        public string Project { get; set; } = "";
        public RowFields? Fields { get; set; }
        public string? Error { get; set; }
        public int MergeUp { get; set; }
    }

    private sealed record ImportPlan(ImportPlanRow[] Rows, string? HeaderNote);

    public async Task<OutsourceSheetImportPreviewResponse> PreviewImportAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetImportRequest request, CancellationToken ct)
    {
        var rows = ValidateImportRequest(request);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        await RequireVendorAsync(context, vendorId, ct);
        var existingRows = request.ReplaceRows ? 0 : await context.OutsourceVendorContactRows.AsNoTracking().CountAsync(r => r.VendorId == vendorId, ct);
        var plan = PlanImport(rows, request, existingRows);
        var preview = plan.Rows.Select(r => new OutsourceSheetImportPreviewRow(
            r.Source.RowNumber, r.Project, r.Error is not null ? "INVALID" : "READY", r.Error, "")).ToArray();
        return new(preview.Count(p => p.Status == "READY"), 0, preview.Count(p => p.Status == "INVALID"), preview);
    }

    public async Task<AdminImportResponse> ImportAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetImportRequest request, CancellationToken ct)
    {
        var rows = ValidateImportRequest(request);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        await RequireVendorAsync(context, vendorId, ct);

        var current = await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} FOR UPDATE")
            .ToListAsync(ct);
        var keep = request.ReplaceRows ? 0 : current.Count;
        var plan = PlanImport(rows, request, keep);
        var valid = plan.Rows.Where(r => r.Error is null).ToArray();
        var now = await DbClock.UtcNowAsync(context, ct, 3);

        if (valid.Length > 0)
        {
            if (request.ReplaceRows)
            {
                await context.OutsourceVendorContactRows.Where(r => r.VendorId == vendorId).ExecuteDeleteAsync(ct);
                current.Clear();
            }
            var sort = current.Select(r => r.SortNo).DefaultIfEmpty(0).Max();
            foreach (var row in valid)
            {
                sort += 10;
                var f = row.Fields!;
                context.OutsourceVendorContactRows.Add(new OutsourceVendorContactRow
                {
                    VendorId = vendorId, SortNo = sort, Project = f.Project, InternalNote = f.InternalNote,
                    InternalWindow = f.InternalWindow, InternalManager = f.InternalManager,
                    VendorWindow = f.VendorWindow, VendorManager = f.VendorManager, VendorProject = f.VendorProject, Handoff = f.Handoff,
                    GroupChat = f.GroupChat, Remark = f.Remark, MergeUp = row.MergeUp,
                    Version = 1, UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
                });
            }
            await context.SaveChangesAsync(ct);
        }

        if (plan.HeaderNote is not null && valid.Length > 0)
        {
            var sheet = await context.OutsourceVendorContactSheets
                .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_sheets WHERE vendor_id={vendorId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (sheet is null)
                context.OutsourceVendorContactSheets.Add(new OutsourceVendorContactSheet
                {
                    VendorId = vendorId, HeaderNote = plan.HeaderNote ?? "",
                    Version = 1, UpdatedBy = actor.Id, UpdatedAt = now,
                });
            else
            {
                if (plan.HeaderNote is { } headerNote) sheet.HeaderNote = headerNote;
                sheet.Version += 1;
                sheet.UpdatedBy = actor.Id;
                sheet.UpdatedAt = now;
            }
            await context.SaveChangesAsync(ct);
        }

        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_SHEET", "oem_company", vendorId,
            new { targetName = "Excel 导入联络表", operation = "IMPORT", request.ReplaceRows, imported = valid.Length, rejected = plan.Rows.Length - valid.Length }, ct);
        await tx.CommitAsync(ct);

        var results = plan.Rows.Select(r => new AdminImportRowResult(
            r.Source.RowNumber, r.Project, r.Error is null ? "CREATED" : "FAILED", r.Error)).ToArray();
        return new(valid.Length, 0, plan.Rows.Length - valid.Length, results);
    }

    private static OutsourceSheetImportRow[] ValidateImportRequest(OutsourceSheetImportRequest request)
    {
        var rows = request.Rows ?? [];
        if (rows.Length == 0) throw ApiException.BadRequest("没有可导入的联络行");
        if (rows.Length > MaximumImportRows) throw ApiException.BadRequest($"一次最多导入 {MaximumImportRows} 行");
        return rows;
    }

    private static ImportPlan PlanImport(OutsourceSheetImportRow[] rows, OutsourceSheetImportRequest request, int keptRows)
    {
        var plan = new List<ImportPlanRow>(rows.Length);
        foreach (var source in rows)
        {
            var row = new ImportPlanRow { Source = source, Project = source.Project?.Trim() ?? "" };
            plan.Add(row);
            try
            {
                row.Fields = ValidateRowFields(new OutsourceSheetRowUpsert(
                    source.Project, source.InternalNote, source.GroupChat, source.Remark,
                    source.InternalWindow, source.InternalManager, source.VendorWindow, source.VendorManager,
                    VendorProject: source.VendorProject, Handoff: source.Handoff));
                row.MergeUp = ImportMergeBits(source, row.Fields, plan.Count >= 2 ? plan[^2] : null);
            }
            catch (ApiException error)
            {
                row.Error = error.Message;
            }
        }

        var accepted = 0;
        foreach (var row in plan.Where(r => r.Error is null))
        {
            if (keptRows + accepted + 1 > MaximumRowsPerSheet) row.Error = $"每家厂商最多 {MaximumRowsPerSheet} 行联络行";
            else accepted++;
        }
        var headerNote = string.IsNullOrWhiteSpace(request.HeaderNote) ? null : NormalizeText(request.HeaderNote, MaximumHeaderNoteLength, "表头说明");
        return new(plan.ToArray(), headerNote);
    }

    /// <summary>Merge marks from the file (cells merged in Excel) plus the automatic ones: a text cell repeating the cell above merges with it.</summary>
    private static int ImportMergeBits(OutsourceSheetImportRow source, RowFields fields, ImportPlanRow? previous)
    {
        if (previous?.Fields is not { } above) return 0;
        var bits = source.MergeUp & ContactCells.AllBits;
        void Auto(string field, string now, string before)
        {
            if (now.Length > 0 && string.Equals(now, before, StringComparison.Ordinal)) bits |= ContactCells.Bit(field);
        }
        Auto("project", fields.Project, above.Project);
        Auto("groupChat", fields.GroupChat, above.GroupChat);
        Auto("remark", fields.Remark, above.Remark);
        Auto("internalNote", fields.InternalNote, above.InternalNote);
        Auto("vendorProject", fields.VendorProject, above.VendorProject);
        Auto("handoff", fields.Handoff, above.Handoff);
        return bits;
    }
}
