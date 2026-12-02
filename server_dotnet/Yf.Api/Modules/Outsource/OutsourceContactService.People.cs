using System.Data;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

// People master: every sheet row references these records, so editing one person (or department/role) updates every sheet.
public sealed partial class OutsourceContactService
{
    public async Task<OutsourceContactPeopleResponse> ListPeopleAsync(
        CurrentUser actor, string? scopeType, ulong? vendorId, string? keyword, string? status, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct);

        var query = context.OutsourceContactPeople.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(scopeType)) query = query.Where(p => p.ScopeType == scopeType.Trim());
        if (vendorId is { } vid) query = query.Where(p => p.VendorId == vid);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(p => p.Status == status.Trim());
        var kw = keyword?.Trim() ?? "";
        if (kw.Length > 0)
        {
            var pattern = QueryValues.ContainsPattern(kw);
            query = query.Where(p =>
                EF.Functions.Like(p.Name, pattern, QueryValues.LikeEscape)
                || EF.Functions.Like(p.Phone, pattern, QueryValues.LikeEscape)
                || (p.TitleHint != null && EF.Functions.Like(p.TitleHint, pattern, QueryValues.LikeEscape)));
        }

        var people = await query.OrderBy(p => p.ScopeType).ThenBy(p => p.Name).ThenBy(p => p.Id).ToArrayAsync(ct);
        var vendors = await context.OemCompanies.AsNoTracking()
            .OrderBy(v => v.Name)
            .Select(v => new OutsourceContactVendorOption(v.Id, v.Name, v.Status))
            .ToArrayAsync(ct);
        var vendorNames = vendors.ToDictionary(v => v.Id, v => v.Name);
        var userIds = people.Where(p => p.UserId.HasValue).Select(p => p.UserId!.Value).Distinct().ToArray();
        var users = userIds.Length == 0
            ? new Dictionary<ulong, (string EmployeeNo, string RealName)>()
            : await context.Users.AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => (u.EmployeeNo, u.RealName), ct);

        var items = people.Select(p =>
        {
            var uInfo = p.UserId.HasValue && users.TryGetValue(p.UserId.Value, out var u) ? u : default;
            return ToResponse(p, p.VendorId.HasValue ? vendorNames.GetValueOrDefault(p.VendorId.Value) : null, uInfo.EmployeeNo, uInfo.RealName);
        }).ToArray();
        return new(items, vendors);
    }

    public async Task<OutsourceContactUserOption[]> ListUserOptionsAsync(CurrentUser actor, string? keyword, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var query = context.Users.AsNoTracking()
            .Where(u => u.UserType == UserTypes.Internal && u.Status == AccountStatuses.Active);
        var kw = keyword?.Trim() ?? "";
        if (kw.Length > 0)
        {
            var pattern = QueryValues.ContainsPattern(kw);
            query = query.Where(u => EF.Functions.Like(u.RealName, pattern, QueryValues.LikeEscape)
                || EF.Functions.Like(u.EmployeeNo, pattern, QueryValues.LikeEscape));
        }
        return await query.OrderBy(u => u.RealName).ThenBy(u => u.Id).Take(200)
            .Select(u => new OutsourceContactUserOption(u.Id, u.EmployeeNo, u.RealName, u.Email))
            .ToArrayAsync(ct);
    }

    public async Task<OutsourceContactPersonResponse> CreatePersonAsync(
        CurrentUser actor, OutsourceContactPersonUpsert request, CancellationToken ct)
    {
        var v = ValidatePersonUpsert(request);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);

        await ValidatePersonReferencesAsync(context, null, v, ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var entity = new OutsourceContactPerson
        {
            ScopeType = v.ScopeType, VendorId = v.VendorId, UserId = v.UserId, Kind = v.Kind, Name = v.Name,
            Phone = v.Phone, Email = v.Email, Wechat = v.Wechat, TitleHint = v.TitleHint,
            Status = AccountStatuses.Active, UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
        };
        context.OutsourceContactPeople.Add(entity);
        await SavePersonChangesAsync(context, ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_PERSON", "outsource_contact_person", entity.Id,
            new { targetName = entity.Name, operation = "CREATE", entity.ScopeType, entity.VendorId, entity.Kind }, ct);
        await tx.CommitAsync(ct);
        return await LoadPersonResponseAsync(context, entity.Id, ct);
    }

    public async Task<OutsourceContactPersonResponse> UpdatePersonAsync(
        CurrentUser actor, ulong id, OutsourceContactPersonUpsert request, CancellationToken ct)
    {
        var v = ValidatePersonUpsert(request);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);

        var person = await context.OutsourceContactPeople
            .FromSqlInterpolated($"SELECT * FROM outsource_contact_people WHERE id={id} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("人员记录不存在");
        await ValidatePersonReferencesAsync(context, id, v, ct);

        // The side (internal / vendor) decides which slots a person may fill, so it cannot change while sheets use the person.
        if ((person.ScopeType != v.ScopeType || person.VendorId != v.VendorId)
            && await context.OutsourceVendorContactRowPeople.AnyAsync(x => x.PersonId == id, ct))
            throw ApiException.Conflict("该人员已被联络表引用，不能更改归属；请改为新建人员后在联络表中替换");

        var changes = AuditChange.OnlyChanged(
            new AuditChange("name", "姓名", person.Name, v.Name),
            new AuditChange("phone", "电话", person.Phone, v.Phone),
            new AuditChange("email", "邮箱", person.Email ?? "", v.Email ?? ""),
            new AuditChange("wechat", "微信", person.Wechat ?? "", v.Wechat ?? ""),
            new AuditChange("kind", "类型", person.Kind, v.Kind),
            new AuditChange("titleHint", "备注", person.TitleHint ?? "", v.TitleHint ?? ""));

        person.ScopeType = v.ScopeType;
        person.VendorId = v.VendorId;
        person.UserId = v.UserId;
        person.Kind = v.Kind;
        person.Name = v.Name;
        person.Phone = v.Phone;
        person.Email = v.Email;
        person.Wechat = v.Wechat;
        person.TitleHint = v.TitleHint;
        person.UpdatedBy = actor.Id;
        person.UpdatedAt = await DbClock.UtcNowAsync(context, ct, 3);
        await SavePersonChangesAsync(context, ct);
        if (changes.Length > 0)
            await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_PERSON", "outsource_contact_person", id,
                new { targetName = person.Name, operation = "UPDATE", changes }, ct);
        await tx.CommitAsync(ct);
        return await LoadPersonResponseAsync(context, id, ct);
    }

    public async Task<OutsourceContactPersonResponse> SetPersonStatusAsync(
        CurrentUser actor, ulong id, string? status, CancellationToken ct)
    {
        if (status is not (AccountStatuses.Active or AccountStatuses.Disabled))
            throw ApiException.BadRequest("状态只能是启用或停用");

        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var person = await context.OutsourceContactPeople
            .FromSqlInterpolated($"SELECT * FROM outsource_contact_people WHERE id={id} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("人员记录不存在");
        if (person.Status != status)
        {
            var before = person.Status;
            person.Status = status;
            person.UpdatedBy = actor.Id;
            person.UpdatedAt = await DbClock.UtcNowAsync(context, ct, 3);
            await context.SaveChangesAsync(ct);
            await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_PERSON", "outsource_contact_person", id,
                new
                {
                    targetName = person.Name,
                    operation = "STATUS",
                    changes = new[] { new AuditChange("status", "状态", before == AccountStatuses.Active ? "启用" : "停用", status == AccountStatuses.Active ? "启用" : "停用") },
                }, ct);
        }
        await tx.CommitAsync(ct);
        return await LoadPersonResponseAsync(context, id, ct);
    }

    public async Task<OutsourceContactPersonReferenceResponse[]> GetPersonReferencesAsync(
        CurrentUser actor, ulong id, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct);
        var refs = await (
            from link in context.OutsourceVendorContactRowPeople.AsNoTracking()
            where link.PersonId == id
            join row in context.OutsourceVendorContactRows.AsNoTracking() on link.RowId equals row.Id
            join vendor in context.OemCompanies.AsNoTracking() on row.VendorId equals vendor.Id
            orderby vendor.Name, row.SortNo, row.Id
            select new OutsourceContactPersonReferenceResponse(row.Id, vendor.Id, vendor.Name, row.Project, link.Slot)
        ).ToArrayAsync(ct);
        return refs;
    }

    public async Task<OutsourceContactHandoverResponse> HandoverPersonAsync(
        CurrentUser actor, ulong sourcePersonId, OutsourceContactHandoverRequest request, CancellationToken ct)
    {
        if (request.TargetPersonId == 0 || request.TargetPersonId == sourcePersonId)
            throw ApiException.BadRequest("请选择不同的接替人员");

        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);

        var firstId = Math.Min(sourcePersonId, request.TargetPersonId);
        var secondId = Math.Max(sourcePersonId, request.TargetPersonId);
        var locked = await context.OutsourceContactPeople
            .FromSqlInterpolated($"SELECT * FROM outsource_contact_people WHERE id IN ({firstId}, {secondId}) ORDER BY id FOR UPDATE")
            .ToListAsync(ct);
        var source = locked.SingleOrDefault(p => p.Id == sourcePersonId) ?? throw ApiException.NotFound("原人员记录不存在");
        var target = locked.SingleOrDefault(p => p.Id == request.TargetPersonId) ?? throw ApiException.NotFound("接替人员不存在");
        if (target.Status != AccountStatuses.Active) throw ApiException.BadRequest("接替人员已停用，请选择启用状态的人员");
        if (source.ScopeType != target.ScopeType || source.VendorId != target.VendorId)
            throw ApiException.BadRequest("接替人员必须与原人员属于同一内部/外包厂商归属");

        var filter = request.RowIds is { Length: > 0 } ? request.RowIds.Distinct().ToArray() : null;
        var query = context.OutsourceVendorContactRowPeople.Where(x => x.PersonId == sourcePersonId);
        if (filter is not null) query = query.Where(x => filter.Contains(x.RowId));
        var entries = await query.ToListAsync(ct);
        if (entries.Count == 0) return new(0);

        var rowIds = entries.Select(e => e.RowId).Distinct().Order().ToArray();
        var rows = await context.OutsourceVendorContactRows
            .FromSqlRaw($"SELECT * FROM outsource_vendor_contact_rows WHERE id IN ({string.Join(",", rowIds)}) FOR UPDATE")
            .ToArrayAsync(ct);
        var targetKeys = (await context.OutsourceVendorContactRowPeople.AsNoTracking()
                .Where(x => rowIds.Contains(x.RowId) && x.PersonId == target.Id)
                .Select(x => new { x.RowId, x.Slot }).ToArrayAsync(ct))
            .Select(x => (x.RowId, x.Slot)).ToHashSet();

        foreach (var entry in entries)
        {
            context.OutsourceVendorContactRowPeople.Remove(entry);
            if (targetKeys.Add((entry.RowId, entry.Slot)))
                context.OutsourceVendorContactRowPeople.Add(new OutsourceVendorContactRowPerson
                { RowId = entry.RowId, Slot = entry.Slot, PersonId = target.Id, SortNo = entry.SortNo });
        }
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        foreach (var row in rows)
        {
            row.Version += 1;
            row.UpdatedBy = actor.Id;
            row.UpdatedAt = now;
        }
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_HANDOVER", "outsource_contact_person", sourcePersonId,
            new { targetName = $"{source.Name} -> {target.Name}", replacedCount = entries.Count, affectedRows = rows.Length }, ct);
        await tx.CommitAsync(ct);
        return new(entries.Count);
    }

    // ---- helpers -----------------------------------------------------------

    private sealed record PersonFields(
        string ScopeType, ulong? VendorId, ulong? UserId, string Kind, string Name, string Phone,
        string? Email, string? Wechat, string? TitleHint);

    private static PersonFields ValidatePersonUpsert(OutsourceContactPersonUpsert request)
    {
        var scopeType = request.ScopeType?.Trim() ?? "";
        if (!ContactPersonScopes.IsValid(scopeType)) throw ApiException.BadRequest("请选择人员归属（内部或外包厂商）");
        var kind = string.IsNullOrWhiteSpace(request.Kind) ? ContactPersonKinds.Person : request.Kind.Trim();
        if (!ContactPersonKinds.IsValid(kind)) throw ApiException.BadRequest("请选择合法的人员类型");

        ulong? vendorId = null;
        ulong? userId = null;
        if (scopeType == ContactPersonScopes.Vendor)
        {
            vendorId = request.VendorId is > 0 ? request.VendorId : throw ApiException.BadRequest("外包厂商人员必须指定归属厂商");
            if (request.UserId is not null) throw ApiException.BadRequest("外包厂商人员不能绑定内部系统账号");
        }
        else
        {
            if (request.VendorId is not null) throw ApiException.BadRequest("内部人员不能指定外包厂商");
            userId = kind == ContactPersonKinds.Person && request.UserId is > 0 ? request.UserId : null;
        }

        var name = request.Name?.Trim() ?? "";
        if (name.Length == 0 || name.EnumerateRunes().Count() > 64)
            throw ApiException.BadRequest("姓名不能为空且不超过 64 个字符");
        var phone = request.Phone?.Trim() ?? "";
        if (phone.EnumerateRunes().Count() > 32) throw ApiException.BadRequest("联系电话不超过 32 个字符");
        if (phone.Length == 0 && kind == ContactPersonKinds.Person) throw ApiException.BadRequest("联系电话不能为空");
        AdminValidation.OptionalEmail(request.Email);
        var email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
        var wechat = string.IsNullOrWhiteSpace(request.Wechat) ? null : request.Wechat.Trim();
        if (wechat is not null && wechat.EnumerateRunes().Count() > 64) throw ApiException.BadRequest("微信不超过 64 个字符");
        var titleHint = string.IsNullOrWhiteSpace(request.TitleHint) ? null : request.TitleHint.Trim();
        if (titleHint is not null && titleHint.EnumerateRunes().Count() > 128)
            throw ApiException.BadRequest("备注最多 128 个字符");
        return new(scopeType, vendorId, userId, kind, name, phone, email, wechat, titleHint);
    }

    private static async Task ValidatePersonReferencesAsync(
        YfDbContext context, ulong? excludeId, PersonFields v, CancellationToken ct)
    {
        if (v.ScopeType == ContactPersonScopes.Vendor)
        {
            var vendor = await context.OemCompanies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == v.VendorId!.Value, ct);
            if (vendor is null || vendor.Status != AccountStatuses.Active)
                throw ApiException.BadRequest("归属外包厂商不存在或已停用");
        }
        if (v.UserId is { } uid)
        {
            var user = await context.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == uid, ct);
            if (user is null || user.UserType != UserTypes.Internal || user.Status != AccountStatuses.Active)
                throw ApiException.BadRequest("关联的内部账号不存在或已停用");
            if (await context.OutsourceContactPeople.AnyAsync(p => p.UserId == uid && p.Id != excludeId, ct))
                throw ApiException.Conflict("该内部账号已关联其他人员主档");
        }
        var existing = await context.OutsourceContactPeople.AsNoTracking()
            .Where(p => p.ScopeType == v.ScopeType && p.VendorId == v.VendorId && p.Id != excludeId)
            .ToArrayAsync(ct);
        if (existing.Any(p => (v.Phone.Length > 0 && string.Equals(p.Phone, v.Phone, StringComparison.Ordinal))
            || string.Equals(p.Name, v.Name, StringComparison.OrdinalIgnoreCase)))
            throw ApiException.Conflict("同归属下已存在同姓名或同电话的人员档案，请直接复用以保持电话联动");
    }

    private static async Task SavePersonChangesAsync(YfDbContext context, CancellationToken ct)
    {
        try { await context.SaveChangesAsync(ct); }
        catch (DbUpdateException error) when (error.InnerException is MySqlException { Number: 1062 })
        {
            throw ApiException.Conflict("人员档案存在重复关联，请刷新后重试");
        }
    }

    private static OutsourceContactPersonResponse ToResponse(OutsourceContactPerson p, string? vendorName, string? employeeNo, string? realName) =>
        new(p.Id, p.ScopeType, p.VendorId, vendorName, p.UserId, employeeNo, realName, p.Kind, p.Name, p.Phone,
            p.Email, p.Wechat, p.TitleHint, p.Status, p.UpdatedAt);

    private static async Task<OutsourceContactPersonResponse> LoadPersonResponseAsync(YfDbContext context, ulong personId, CancellationToken ct)
    {
        var p = await context.OutsourceContactPeople.AsNoTracking().SingleAsync(x => x.Id == personId, ct);
        var vendorName = p.VendorId.HasValue
            ? await context.OemCompanies.AsNoTracking().Where(c => c.Id == p.VendorId.Value).Select(c => c.Name).SingleOrDefaultAsync(ct)
            : null;
        var user = p.UserId.HasValue
            ? await context.Users.AsNoTracking().Where(u => u.Id == p.UserId.Value)
                .Select(u => new { u.EmployeeNo, u.RealName }).SingleOrDefaultAsync(ct)
            : null;
        return ToResponse(p, vendorName, user?.EmployeeNo, user?.RealName);
    }
}
