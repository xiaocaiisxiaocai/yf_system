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

    internal sealed record ParsedPerson(string Name, string Phone, string? Email, string? Wechat);

    /// <summary>
    /// Parses the text of one people cell as written by the export: people are separated by a blank line, the first line of a
    /// person is the name, the following lines are <c>电话：</c>, <c>邮箱：</c> and <c>微信：</c>.
    /// </summary>
    internal static List<ParsedPerson> ParsePeopleText(string? text)
    {
        var result = new List<ParsedPerson>();
        var normalized = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (normalized.Length == 0) return result;
        foreach (var block in System.Text.RegularExpressions.Regex.Split(normalized, @"\n\s*\n"))
        {
            // 从 Excel 直接粘贴时姓名和电话之间是制表符（同一行），且多人之间没有空行：按制表符拆成独立的行，
            // 已有电话/邮箱/微信的人后面再出现的非字段行，视为下一个人的姓名。
            var lines = block.Split('\n').SelectMany(l => l.Split('\t')).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            if (lines.Length == 0) continue;
            string? name = null;
            string phone = "", email = "", wechat = "";
            var hasDetail = false;
            void Flush()
            {
                if (name is not null) result.Add(new ParsedPerson(name, phone, email.Length == 0 ? null : email, wechat.Length == 0 ? null : wechat));
                name = null; phone = ""; email = ""; wechat = ""; hasDetail = false;
            }
            foreach (var line in lines)
            {
                var isField = TryField(line, "电话", out var p) | TryField(line, "邮箱", out var e) | TryField(line, "微信", out var w);
                if (!isField)
                {
                    if (name is not null && !hasDetail) throw ApiException.BadRequest($"无法识别「{Shorten(line)}」，请按「姓名 / 电话： / 邮箱： / 微信：」逐行填写，多人之间空一行");
                    Flush();
                    name = line;
                    continue;
                }
                if (name is null) throw ApiException.BadRequest($"「{Shorten(line)}」前缺少姓名，姓名应写在每个人的第一行");
                hasDetail = true;
                if (TryField(line, "电话", out p)) phone = p;
                else if (TryField(line, "邮箱", out e)) email = e;
                else if (TryField(line, "微信", out w)) wechat = w;
            }
            Flush();
        }
        return result;
    }

    private static bool TryField(string line, string label, out string value)
    {
        value = "";
        if (!line.StartsWith(label, StringComparison.Ordinal)) return false;
        var rest = line[label.Length..].TrimStart();
        if (rest.Length == 0 || (rest[0] != '：' && rest[0] != ':')) return false;
        value = rest[1..].Trim();
        return true;
    }

    private static string Shorten(string text) => text.Length <= 20 ? text : text[..20] + "…";

    private sealed class ImportPlanRow
    {
        public required OutsourceSheetImportRow Source { get; init; }
        public string Project { get; set; } = "";
        public RowFields? Fields { get; set; }
        public string? Error { get; set; }
        public string? Warning { get; set; }
        public int MergeUp { get; set; }
        public Dictionary<string, List<PlannedPerson>> Slots { get; } = new();
        public List<string> NewPeople { get; } = [];
        public List<string> ReusedPeople { get; } = [];
    }

    /// <summary>A person of a slot: an existing master record or one that the import will create.</summary>
    private sealed class PlannedPerson
    {
        public required string Key { get; init; }
        public required string Scope { get; init; }
        public ulong? ExistingId { get; init; }
        public ulong? CreatedId { get; set; }
        public required ParsedPerson Data { get; init; }
        public required string Kind { get; init; }
    }

    private sealed record ImportPlan(ImportPlanRow[] Rows, Dictionary<string, PlannedPerson> NewPeople, string? Handoff, string? HeaderNote);

    /// <summary>Creates the people an import or a cell edit introduces (names are unique within a side, so reuse was already decided).</summary>
    private async Task CreatePlannedPeopleAsync(
        YfDbContext context, ulong vendorId, ulong actorId, IEnumerable<PlannedPerson> people, DateTime now, string source, CancellationToken ct)
    {
        foreach (var person in people)
        {
            var entity = new OutsourceContactPerson
            {
                ScopeType = person.Scope, VendorId = person.Scope == ContactPersonScopes.Vendor ? vendorId : null,
                Kind = person.Kind, Name = person.Data.Name, Phone = person.Data.Phone, Email = person.Data.Email,
                Wechat = person.Data.Wechat, Status = AccountStatuses.Active, UpdatedBy = actorId, CreatedAt = now, UpdatedAt = now,
            };
            context.OutsourceContactPeople.Add(entity);
            await SavePersonChangesAsync(context, ct);
            person.CreatedId = entity.Id;
            await WriteAuditAsync(context, actorId, "OUTSOURCE_CONTACT_PERSON", "outsource_contact_person", entity.Id,
                new { targetName = entity.Name, operation = "CREATE", source, entity.ScopeType, entity.VendorId, entity.Kind }, ct);
        }
    }

    private static readonly (string Slot, Func<OutsourceSheetImportRow, string?> Text)[] ImportSlots =
    [
        (ContactSlots.InternalWindow, r => r.InternalWindow),
        (ContactSlots.InternalManager, r => r.InternalManager),
        (ContactSlots.VendorWindow, r => r.VendorWindow),
        (ContactSlots.VendorManager, r => r.VendorManager),
    ];

    public async Task<OutsourceSheetImportPreviewResponse> PreviewImportAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetImportRequest request, CancellationToken ct)
    {
        var rows = ValidateImportRequest(request);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        await RequireVendorAsync(context, vendorId, ct);
        var existingRows = request.ReplaceRows ? 0 : await context.OutsourceVendorContactRows.AsNoTracking().CountAsync(r => r.VendorId == vendorId, ct);
        var plan = await PlanImportAsync(context, vendorId, rows, request, existingRows, ct);
        var preview = plan.Rows.Select(r => new OutsourceSheetImportPreviewRow(
            r.Source.RowNumber, r.Project, r.Error is not null ? "INVALID" : "READY", r.Error ?? r.Warning, Describe(r))).ToArray();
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
        var plan = await PlanImportAsync(context, vendorId, rows, request, keep, ct);
        var valid = plan.Rows.Where(r => r.Error is null).ToArray();
        var now = await DbClock.UtcNowAsync(context, ct, 3);

        if (valid.Length > 0)
        {
            if (request.ReplaceRows)
            {
                await context.OutsourceVendorContactRows.Where(r => r.VendorId == vendorId).ExecuteDeleteAsync(ct);
                current.Clear();
            }
            await CreatePlannedPeopleAsync(context, vendorId, actor.Id,
                plan.NewPeople.Values.Where(p => valid.Any(r => r.Slots.Values.Any(list => list.Contains(p)))), now, "IMPORT", ct);
            var sort = current.Select(r => r.SortNo).DefaultIfEmpty(0).Max();
            foreach (var row in valid)
            {
                sort += 10;
                var entity = new OutsourceVendorContactRow
                {
                    VendorId = vendorId, SortNo = sort, Project = row.Fields!.Project, InternalNote = row.Fields.InternalNote,
                    GroupChat = row.Fields.GroupChat, Remark = row.Fields.Remark, MergeUp = row.MergeUp,
                    Version = 1, UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
                };
                context.OutsourceVendorContactRows.Add(entity);
                await context.SaveChangesAsync(ct);
                var slots = row.Slots.ToDictionary(x => x.Key, x => x.Value.Select(p => p.ExistingId ?? p.CreatedId!.Value).Distinct().ToArray());
                ReplaceSlots(context, entity.Id, slots);
                await context.SaveChangesAsync(ct);
            }
        }

        if ((plan.Handoff is not null || plan.HeaderNote is not null) && valid.Length > 0)
        {
            var sheet = await context.OutsourceVendorContactSheets
                .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_sheets WHERE vendor_id={vendorId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (sheet is null)
                context.OutsourceVendorContactSheets.Add(new OutsourceVendorContactSheet
                {
                    VendorId = vendorId, HandoffText = plan.Handoff ?? "", HeaderNote = plan.HeaderNote ?? "",
                    Version = 1, UpdatedBy = actor.Id, UpdatedAt = now,
                });
            else
            {
                if (plan.Handoff is { } handoff) sheet.HandoffText = handoff;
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
            r.Source.RowNumber, r.Project, r.Error is null ? "CREATED" : "FAILED", r.Error ?? r.Warning)).ToArray();
        return new(valid.Length, 0, plan.Rows.Length - valid.Length, results);
    }

    private static OutsourceSheetImportRow[] ValidateImportRequest(OutsourceSheetImportRequest request)
    {
        var rows = request.Rows ?? [];
        if (rows.Length == 0) throw ApiException.BadRequest("没有可导入的联络行");
        if (rows.Length > MaximumImportRows) throw ApiException.BadRequest($"一次最多导入 {MaximumImportRows} 行");
        return rows;
    }

    private async Task<ImportPlan> PlanImportAsync(
        YfDbContext context, ulong vendorId, OutsourceSheetImportRow[] rows, OutsourceSheetImportRequest request, int keptRows, CancellationToken ct)
    {
        var internalPeople = await context.OutsourceContactPeople.AsNoTracking()
            .Where(p => p.ScopeType == ContactPersonScopes.Internal).ToArrayAsync(ct);
        var vendorPeople = await context.OutsourceContactPeople.AsNoTracking()
            .Where(p => p.ScopeType == ContactPersonScopes.Vendor && p.VendorId == vendorId).ToArrayAsync(ct);
        var newPeople = new Dictionary<string, PlannedPerson>(StringComparer.Ordinal);
        var plan = new List<ImportPlanRow>(rows.Length);

        foreach (var source in rows)
        {
            var row = new ImportPlanRow { Source = source, Project = source.Project?.Trim() ?? "" };
            plan.Add(row);
            try
            {
                row.Fields = ValidateRowFields(new OutsourceSheetRowUpsert(
                    source.Project, source.InternalNote, source.GroupChat, source.Remark));
                row.MergeUp = ImportMergeBits(source, row.Fields, plan.Count >= 2 ? plan[^2] : null);
                foreach (var (slot, text) in ImportSlots)
                {
                    var vendorSide = ContactSlots.IsVendorSide(slot);
                    var scope = vendorSide ? ContactPersonScopes.Vendor : ContactPersonScopes.Internal;
                    var list = new List<PlannedPerson>();
                    foreach (var parsed in ParsePeopleText(text(source)))
                    {
                        var planned = ResolvePerson(parsed, scope, vendorSide ? vendorPeople : internalPeople, newPeople, row);
                        if (list.Any(p => p.Key == planned.Key)) continue;
                        list.Add(planned);
                    }
                    if (list.Count > MaximumPeoplePerSlot) throw ApiException.BadRequest($"每个位置最多 {MaximumPeoplePerSlot} 人");
                    row.Slots[slot] = list;
                }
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
        var handoff = string.IsNullOrWhiteSpace(request.HandoffText) ? null : NormalizeHandoff(request.HandoffText);
        var headerNote = string.IsNullOrWhiteSpace(request.HeaderNote) ? null : NormalizeText(request.HeaderNote, MaximumHeaderNoteLength, "表头说明");
        return new(plan.ToArray(), newPeople, handoff, headerNote);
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
        return bits;
    }

    private static string NormalizeHandoff(string text) => NormalizeText(text, MaximumHandoffLength, "串接工作");

    private static PlannedPerson ResolvePerson(
        ParsedPerson parsed, string scope, OutsourceContactPerson[] existing,
        Dictionary<string, PlannedPerson> newPeople, ImportPlanRow row, IReadOnlySet<ulong>? keepDisabled = null)
    {
        var name = parsed.Name.Trim();
        if (name.Length == 0 || name.EnumerateRunes().Count() > 64) throw ApiException.BadRequest("姓名不能为空且不超过 64 个字符");
        if (parsed.Phone.EnumerateRunes().Count() > 32) throw ApiException.BadRequest($"「{name}」的电话不超过 32 个字符");
        if (parsed.Wechat is not null && parsed.Wechat.EnumerateRunes().Count() > 64) throw ApiException.BadRequest($"「{name}」的微信不超过 64 个字符");
        AdminValidation.OptionalEmail(parsed.Email);

        var match = existing.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            if (match.Status != AccountStatuses.Active && keepDisabled?.Contains(match.Id) != true) throw ApiException.BadRequest($"「{match.Name}」已停用，不能导入到联络行");
            var differs = (parsed.Phone.Length > 0 && !string.Equals(parsed.Phone, match.Phone, StringComparison.Ordinal))
                || (parsed.Email is not null && !string.Equals(parsed.Email, match.Email, StringComparison.OrdinalIgnoreCase))
                || (parsed.Wechat is not null && !string.Equals(parsed.Wechat, match.Wechat, StringComparison.Ordinal));
            if (differs) row.Warning = $"「{match.Name}」已在人员档案中，沿用现有资料（文件中的资料不同，未覆盖）";
            row.ReusedPeople.Add(match.Name);
            return new PlannedPerson { Key = "E" + match.Id, Scope = scope, ExistingId = match.Id, Data = parsed, Kind = match.Kind };
        }

        var key = scope + "|" + name.ToLowerInvariant();
        if (parsed.Phone.Length > 0)
        {
            var phoneOwner = existing.FirstOrDefault(p => string.Equals(p.Phone, parsed.Phone, StringComparison.Ordinal))?.Name
                ?? newPeople.Values.FirstOrDefault(p => p.Scope == scope && p.Key != key && p.Data.Phone == parsed.Phone)?.Data.Name;
            if (phoneOwner is not null) throw ApiException.BadRequest($"电话 {parsed.Phone} 已属于「{phoneOwner}」，请使用同一姓名");
        }
        if (!newPeople.TryGetValue(key, out var created))
        {
            created = new PlannedPerson
            {
                Key = key, Scope = scope, Data = parsed with { Name = name },
                Kind = parsed.Phone.Length == 0 ? ContactPersonKinds.Department : ContactPersonKinds.Person,
            };
            newPeople[key] = created;
        }
        row.NewPeople.Add(name);
        return created;
    }

    private static string Describe(ImportPlanRow row)
    {
        if (row.Error is not null) return "";
        var parts = new List<string>();
        if (row.NewPeople.Count > 0) parts.Add("新建人员：" + string.Join("、", row.NewPeople.Distinct()));
        if (row.ReusedPeople.Count > 0) parts.Add("引用人员：" + string.Join("、", row.ReusedPeople.Distinct()));
        return string.Join("；", parts);
    }
}
