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
    public async Task<OutsourceVendorSheetResponse> ApplyCellsAsync(
        CurrentUser actor, ulong vendorId, OutsourceCellEditRequest request, CancellationToken ct)
    {
        var edits = request.Edits ?? [];
        if (edits.Length == 0) throw ApiException.BadRequest("没有要保存的修改");
        if (edits.Length > MaximumCellEdits) throw ApiException.BadRequest($"一次最多修改 {MaximumCellEdits} 个单元格");
        foreach (var edit in edits) ValidateCellEdit(edit);
        if (edits.GroupBy(e => (e.RowId, e.Field)).Any(g => g.Count() > 1))
            throw ApiException.BadRequest("同一个单元格不能在一次保存中修改两次");

        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        await RequireVendorAsync(context, vendorId, ct);

        var rows = await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} ORDER BY sort_no, id FOR UPDATE")
            .ToListAsync(ct);
        var byId = rows.ToDictionary(r => r.Id);
        var expected = new Dictionary<ulong, uint>();
        foreach (var edit in edits)
        {
            if (!byId.TryGetValue(edit.RowId, out var row)) throw ApiException.VersionConflict(VersionConflictMessage);
            if (expected.TryGetValue(edit.RowId, out var seen) && seen != edit.ExpectedVersion)
                throw ApiException.BadRequest("同一行的修改必须使用同一个行版本");
            expected[edit.RowId] = edit.ExpectedVersion;
            if (row.Version != edit.ExpectedVersion) throw ApiException.VersionConflict(VersionConflictMessage);
        }

        var now = await DbClock.UtcNowAsync(context, ct, 3);

        foreach (var edit in edits)
            if (edit.Text is not null) SetText(byId[edit.RowId], edit.Field!, edit.Text);

        // Merge marks last: they depend on the final text of the row above.
        foreach (var edit in edits)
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
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, vendorId, true, ct);
    }

    private static void ValidateCellEdit(OutsourceCellEdit edit)
    {
        var field = edit.Field ?? "";
        if (!ContactCells.IsKnown(field)) throw ApiException.BadRequest("不支持修改该列");
        if (edit.RowId == 0) throw ApiException.BadRequest("缺少联络行");
        if (edit.Text is null && edit.Merge is null) throw ApiException.BadRequest("没有要保存的内容");
        if (edit.Text is null) return;
        SetText(new OutsourceVendorContactRow(), field, edit.Text);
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
