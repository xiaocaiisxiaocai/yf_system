using System.Data;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

public sealed partial class OutsourceContactService
{
    private const int MaximumCellEdits = 600;

    /// <summary>
    /// Saves cell changes from the spreadsheet view in one transaction. Text cells take the text as typed; people cells take the
    /// exported text format (people are matched by name, new names are created, and an existing person's phone/email/WeChat
    /// follows what the cell says) or a list of person ids. Every row involved needs its current version.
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
        var plans = await PlanPeopleEditsAsync(context, vendorId, edits, ct);
        await CreatePlannedPeopleAsync(context, vendorId, actor.Id, plans.NewPeople.Values, now, "CELL", ct);
        await ApplyPersonUpdatesAsync(context, actor.Id, plans.Updates, now, ct);
        // Ordinary row changes below must not be swallowed by tracked person entities saved above.

        foreach (var edit in edits)
        {
            var row = byId[edit.RowId];
            var field = edit.Field!;
            if (edit.Text is not null && ContactCells.IsText(field)) SetText(row, field, edit.Text);
            var slot = ContactCells.SlotOf(field);
            if (slot is not null && (edit.Text is not null || edit.PersonIds is not null))
            {
                var ids = plans.IdsOf(edit);
                await context.OutsourceVendorContactRowPeople.Where(x => x.RowId == row.Id && x.Slot == slot).ExecuteDeleteAsync(ct);
                for (var i = 0; i < ids.Length; i++)
                    context.OutsourceVendorContactRowPeople.Add(new OutsourceVendorContactRowPerson
                    { RowId = row.Id, Slot = slot, PersonId = ids[i], SortNo = i });
            }
        }

        // Merge marks last: they depend on the final text of the row above.
        foreach (var edit in edits)
        {
            var row = byId[edit.RowId];
            var field = edit.Field!;
            var index = rows.IndexOf(row);
            var bit = ContactCells.Bit(field);
            bool merged;
            if (edit.Merge is { } explicitMerge) merged = explicitMerge && index > 0;
            else if (edit.Text is not null && ContactCells.IsText(field))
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
        var isText = ContactCells.IsText(field);
        if (isText && edit.PersonIds is not null) throw ApiException.BadRequest("该列不是人员列");
        if (!isText && edit.Text is not null && edit.PersonIds is not null) throw ApiException.BadRequest("人员列只能提供文字或人员编号之一");
        if (edit.Text is null && edit.PersonIds is null && edit.Merge is null) throw ApiException.BadRequest("没有要保存的内容");
        if (!isText) return;
        if (edit.Text is null) return;
        _ = field switch
        {
            "project" => ValidateProject(edit.Text),
            "groupChat" => NormalizeText(edit.Text, 200, "群聊名"),
            "remark" => NormalizeText(edit.Text, 1000, "备注"),
            _ => NormalizeText(edit.Text, 1000, "内部备注"),
        };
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
        _ => row.InternalNote,
    };

    private static void SetText(OutsourceVendorContactRow row, string field, string text)
    {
        switch (field)
        {
            case "project": row.Project = ValidateProject(text); break;
            case "groupChat": row.GroupChat = NormalizeText(text, 200, "群聊名"); break;
            case "remark": row.Remark = NormalizeText(text, 1000, "备注"); break;
            default: row.InternalNote = NormalizeText(text, 1000, "内部备注"); break;
        }
    }

    private sealed class PeopleEditPlan
    {
        /// <summary>People cells given as ids (already validated).</summary>
        public Dictionary<OutsourceCellEdit, ulong[]> Ids { get; } = new(ReferenceEqualityComparer.Instance);
        /// <summary>People cells given as text: existing people (by id) and people still to be created.</summary>
        public Dictionary<OutsourceCellEdit, List<PlannedPerson>> Planned { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<string, PlannedPerson> NewPeople { get; } = new(StringComparer.Ordinal);
        public Dictionary<ulong, ParsedPerson> Updates { get; } = new();

        public ulong[] IdsOf(OutsourceCellEdit edit) =>
            Ids.TryGetValue(edit, out var ids) ? ids
            : Planned[edit].Select(p => p.ExistingId ?? p.CreatedId!.Value).Distinct().ToArray();
    }

    /// <summary>Turns the people cells of the edits into person ids: reuses people by name, plans new ones, collects profile updates.</summary>
    private static async Task<PeopleEditPlan> PlanPeopleEditsAsync(
        YfDbContext context, ulong vendorId, OutsourceCellEdit[] edits, CancellationToken ct)
    {
        var plan = new PeopleEditPlan();
        var newPeople = plan.NewPeople;
        var updates = plan.Updates;
        var peopleEdits = edits.Where(e => ContactCells.SlotOf(e.Field!) is not null && (e.Text is not null || e.PersonIds is not null)).ToArray();
        if (peopleEdits.Length == 0) return plan;

        var rowIds = peopleEdits.Select(e => e.RowId).Distinct().ToArray();
        var currentLinks = await context.OutsourceVendorContactRowPeople.AsNoTracking()
            .Where(x => rowIds.Contains(x.RowId)).ToArrayAsync(ct);
        var internalPeople = await context.OutsourceContactPeople.AsNoTracking()
            .Where(p => p.ScopeType == ContactPersonScopes.Internal).ToArrayAsync(ct);
        var vendorPeople = await context.OutsourceContactPeople.AsNoTracking()
            .Where(p => p.ScopeType == ContactPersonScopes.Vendor && p.VendorId == vendorId).ToArrayAsync(ct);

        foreach (var edit in peopleEdits)
        {
            var slot = ContactCells.SlotOf(edit.Field!)!;
            var kept = currentLinks.Where(x => x.RowId == edit.RowId && x.Slot == slot).Select(x => x.PersonId).ToHashSet();
            if (edit.PersonIds is not null)
            {
                var ids = Distinct(edit.PersonIds);
                var existing = kept.Select(id => (slot, id)).ToHashSet();
                var upsert = new OutsourceSheetRowUpsert(null,
                    InternalWindow: slot == ContactSlots.InternalWindow ? ids : null,
                    InternalManager: slot == ContactSlots.InternalManager ? ids : null,
                    VendorWindow: slot == ContactSlots.VendorWindow ? ids : null,
                    VendorManager: slot == ContactSlots.VendorManager ? ids : null);
                await ResolveSlotsAsync(context, vendorId, upsert, existing, ct);
                plan.Ids[edit] = ids;
                continue;
            }

            var vendorSide = ContactSlots.IsVendorSide(slot);
            var scope = vendorSide ? ContactPersonScopes.Vendor : ContactPersonScopes.Internal;
            var pool = vendorSide ? vendorPeople : internalPeople;
            var scratch = new ImportPlanRow { Source = new OutsourceSheetImportRow(0, null) };
            var list = new List<PlannedPerson>();
            foreach (var parsed in ParsePeopleText(edit.Text))
            {
                var planned = ResolvePerson(parsed, scope, pool, newPeople, scratch, kept);
                if (list.Any(p => p.Key == planned.Key)) continue;
                list.Add(planned);
                if (planned.ExistingId is { } existingId) NotePersonUpdate(pool.First(p => p.Id == existingId), parsed, pool, updates);
            }
            if (list.Count > MaximumPeoplePerSlot) throw ApiException.BadRequest($"每个位置最多 {MaximumPeoplePerSlot} 人");
            plan.Planned[edit] = list;
        }
        return plan;
    }

    /// <summary>
    /// A cell that spells out another phone/email/WeChat for a person who already exists means "this is the right data": the
    /// profile follows the cell (the people master is shared, so every sheet using the person shows the change).
    /// </summary>
    private static void NotePersonUpdate(
        OutsourceContactPerson person, ParsedPerson parsed, OutsourceContactPerson[] pool, Dictionary<ulong, ParsedPerson> updates)
    {
        var phone = parsed.Phone.Length > 0 && !string.Equals(parsed.Phone, person.Phone, StringComparison.Ordinal) ? parsed.Phone : null;
        var email = parsed.Email is not null && !string.Equals(parsed.Email, person.Email, StringComparison.OrdinalIgnoreCase) ? parsed.Email : null;
        var wechat = parsed.Wechat is not null && !string.Equals(parsed.Wechat, person.Wechat, StringComparison.Ordinal) ? parsed.Wechat : null;
        if (phone is null && email is null && wechat is null) return;
        if (phone is not null)
        {
            var owner = pool.FirstOrDefault(p => p.Id != person.Id && string.Equals(p.Phone, phone, StringComparison.Ordinal));
            if (owner is not null) throw ApiException.BadRequest($"电话 {phone} 已属于「{owner.Name}」，不能同时给「{person.Name}」使用");
        }
        updates[person.Id] = new ParsedPerson(person.Name, phone ?? "", email, wechat);
    }

    private async Task ApplyPersonUpdatesAsync(
        YfDbContext context, ulong actorId, Dictionary<ulong, ParsedPerson> updates, DateTime now, CancellationToken ct)
    {
        foreach (var (id, change) in updates)
        {
            var person = await context.OutsourceContactPeople.SingleAsync(p => p.Id == id, ct);
            var changes = AuditChange.OnlyChanged(
                new AuditChange("phone", "电话", person.Phone, change.Phone.Length > 0 ? change.Phone : person.Phone),
                new AuditChange("email", "邮箱", person.Email ?? "", change.Email ?? person.Email ?? ""),
                new AuditChange("wechat", "微信", person.Wechat ?? "", change.Wechat ?? person.Wechat ?? ""));
            if (change.Phone.Length > 0)
            {
                person.Phone = change.Phone;
                if (person.Kind == ContactPersonKinds.Department) person.Kind = ContactPersonKinds.Person;
            }
            if (change.Email is not null) person.Email = change.Email;
            if (change.Wechat is not null) person.Wechat = change.Wechat;
            person.UpdatedBy = actorId;
            person.UpdatedAt = now;
            await SavePersonChangesAsync(context, ct);
            await WriteAuditAsync(context, actorId, "OUTSOURCE_CONTACT_PERSON", "outsource_contact_person", id,
                new { targetName = person.Name, operation = "UPDATE", source = "CELL", changes }, ct);
        }
    }
}
