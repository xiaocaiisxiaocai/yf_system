using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Admin;

public sealed class DepartmentService(IDbContextFactory<YfDbContext> dbFactory, AuditService audit)
{
    public async Task<IReadOnlyList<DepartmentTreeNode>> ListAsync(CurrentUser actor, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await context.Database.OpenConnectionAsync(ct);
        var codes = await AccessService.PermissionCodesAsync(context.Database.Connection(), null, actor.Id, ct);
        var includeLeaders = codes.Any(code => code is "dept:view" or "dept:manage" or "dept:leader_manage");
        var nodes = context.Departments.AsNoTracking();
        if (!includeLeaders && !codes.Any(code => code is "user:manage" or "role:grant" or "user:grant"))
            nodes = nodes.Where(d => d.Status == AccountStatuses.Active);
        var all = await nodes.OrderBy(d => d.SortNo).ThenBy(d => d.Id).ToListAsync(ct);
        var version = codes.Contains("dept:leader_manage") ? AuthorizationStamp.OrganizationVersion(all) : null;
        var leaderIds = all.Where(department => includeLeaders && department.LeaderAccountId.HasValue)
            .Select(department => department.LeaderAccountId!.Value).Distinct().ToArray();
        var leaders = leaderIds.Length == 0
            ? new Dictionary<ulong, LeaderView>()
            : await context.Users.AsNoTracking().Where(user => Enumerable.Contains(leaderIds, user.Id))
                .Select(user => new LeaderView(user.Id, user.EmployeeNo, user.RealName, user.Status, user.UserType))
                .ToDictionaryAsync(user => user.Id, ct);
        List<DepartmentTreeNode> Build(ulong? parent) => all.Where(x => x.ParentId == parent)
            .Select(x => new DepartmentTreeNode(
                x.Id, x.Name, x.ParentId, x.Kind, x.SortNo, x.Status,
                x.LeaderAccountId is ulong leaderId && leaders.TryGetValue(leaderId, out var leader)
                    ? ToBrief(leader)
                    : null,
                Build(x.Id), version))
            .ToList();
        return Build(null);
    }

    public Task<DepartmentResponse> CreateAsync(CurrentUser actor, DepartmentUpsert request, CancellationToken ct) => WriteAsync(actor, null, request, ct);
    public Task<DepartmentResponse> UpdateAsync(CurrentUser actor, ulong id, DepartmentUpsert request, CancellationToken ct) => WriteAsync(actor, id, request, ct);

    public async Task<DepartmentLeaderOption[]> LeaderOptionsAsync(
        CurrentUser actor, string? keyword, string? departmentId, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        // A read-only lookup: the non-locking precheck avoids queueing on the exclusive management gate.
        await ManagementAuthorization.PrecheckAsync(context, actor, "dept:leader_manage", ct);
        var query = context.Users.AsNoTracking().Where(user =>
            user.Status == AccountStatuses.Active && user.UserType == UserTypes.Internal);
        if (!string.IsNullOrWhiteSpace(departmentId))
        {
            if (!ulong.TryParse(departmentId, out var targetId)) throw ApiException.BadRequest("组织编号格式不正确");
            // Only members of the organisation or its descendants who do not already lead another organisation.
            var parents = await context.Departments.AsNoTracking().ToDictionaryAsync(item => item.Id, item => item.ParentId, ct);
            var subtree = parents.Keys.Where(id => IsWithin(parents, id, targetId)).ToArray();
            query = query.Where(user => user.DepartmentId.HasValue && Enumerable.Contains(subtree, user.DepartmentId.Value)
                && !context.Departments.Any(item => item.Id != targetId && item.LeaderAccountId == user.Id));
        }
        var term = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();
        if (term is not null)
        {
            var pattern = QueryValues.ContainsPattern(term);
            query = query.Where(user =>
                EF.Functions.Like(user.EmployeeNo, pattern, QueryValues.LikeEscape)
                || EF.Functions.Like(user.RealName, pattern, QueryValues.LikeEscape));
        }

        var options = await query
            .OrderBy(user => user.EmployeeNo)
            .ThenBy(user => user.Id)
            .Take(50)
            .Select(user => new DepartmentLeaderOption(
                user.Id,
                user.EmployeeNo,
                user.RealName,
                context.Departments.Where(department => department.Id == user.DepartmentId)
                    .Select(department => department.Name)
                    .SingleOrDefault()))
            .ToArrayAsync(ct);
        return options;
    }

    public async Task<DepartmentLeaderResponse> SetLeaderAsync(
        CurrentUser actor, ulong id, ulong? leaderUserId, CancellationToken ct, string? expectedOrganizationVersion = null)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await ManagementAuthorization.RequireAsync(context, actor, "dept:leader_manage", ct);
        var department = await context.Departments
            .FromSqlInterpolated($"SELECT * FROM departments WHERE id = {id} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound();
        if (expectedOrganizationVersion is not null)
            AuthorizationStamp.Check(expectedOrganizationVersion, await AuthorizationStamp.OrganizationVersionAsync(context, ct));
        LeaderView? leader = null;
        // Leaders receive OEM approval nodes; appointing oneself would route approvals to the appointer.
        if (leaderUserId == actor.Id) throw ApiException.BadRequest("不能把自己设为部门主管");
        if (leaderUserId is ulong userId)
        {
            leader = await context.Users.AsNoTracking().Where(user => user.Id == userId)
                .Select(user => new LeaderView(user.Id, user.EmployeeNo, user.RealName, user.Status, user.UserType))
                .SingleOrDefaultAsync(ct) ?? throw ApiException.BadRequest("主管账号不存在");
            if (!IsEligibleLeader(leader.Status, leader.UserType))
                throw ApiException.BadRequest("主管必须是启用的内部账号");
            var otherLed = await context.Departments.AsNoTracking()
                .Where(item => item.Id != id && item.LeaderAccountId == userId).Select(item => item.Name).FirstOrDefaultAsync(ct);
            if (otherLed is not null)
                throw ApiException.BadRequest($"{leader.RealName}已是「{otherLed}」的主管，一人只能担任一个组织的主管");
            var memberDepartmentId = await context.Users.AsNoTracking().Where(user => user.Id == userId)
                .Select(user => user.DepartmentId).SingleAsync(ct);
            var parents = await context.Departments.AsNoTracking().ToDictionaryAsync(item => item.Id, item => item.ParentId, ct);
            if (!IsWithin(parents, memberDepartmentId, id))
                throw ApiException.BadRequest($"主管必须属于「{department.Name}」或其下级组织");
        }

        var previousId = department.LeaderAccountId;
        if (previousId != leaderUserId)
        {
            department.LeaderAccountId = leaderUserId;
            await context.SaveChangesAsync(ct);
            var previous = previousId is ulong oldId
                ? await context.Users.AsNoTracking().Where(user => user.Id == oldId)
                    .Select(user => new { user.Id, user.EmployeeNo, user.RealName }).SingleOrDefaultAsync(ct)
                : null;
            await audit.WriteAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id,
                "DEPT_LEADER_CHANGE", "department", id, new
                {
                    targetName = department.Name,
                    changes = AuditChange.OnlyChanged(new AuditChange("leader", "主管", previous,
                        leader is null ? null : new { leader.Id, leader.EmployeeNo, leader.RealName }))
                }, null, ct);
        }
        var version = await AuthorizationStamp.OrganizationVersionAsync(context, ct);
        await transaction.CommitAsync(ct);
        return new DepartmentLeaderResponse(department.Id, department.Name, department.Kind,
            leader is null ? null : ToBrief(leader), version);
    }

    internal static bool IsEligibleLeader(string status, string userType) =>
        status == AccountStatuses.Active && userType == UserTypes.Internal;

    private static DepartmentLeaderBrief ToBrief(LeaderView leader) =>
        new(leader.Id, leader.EmployeeNo, leader.RealName, IsEligibleLeader(leader.Status, leader.UserType));

    private sealed record LeaderView(ulong Id, string EmployeeNo, string RealName, string Status, string UserType);

    private async Task<DepartmentResponse> WriteAsync(CurrentUser actor, ulong? id, DepartmentUpsert request, CancellationToken ct)
    {
        Validate(request);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await AccessService.LockManagementAsync(context.Database.Connection(), context.Database.RequireTransaction(), ct);
        actor = await AccessService.RecheckActorAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, ct);
        AccessService.RequireInternal(actor);
        await AccessService.RequirePermissionAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, "dept:manage", ct);
        Department? existing = null;
        if (id.HasValue) existing = await FindAsync(context, id.Value, ct) ?? throw ApiException.NotFound();
        if (id.HasValue && await WouldCycleAsync(context, id.Value, request.ParentId, ct)) throw ApiException.BadRequest("不能将组织移动到自身或其下级下");
        var newParent = request.ParentId is ulong parentId ? await FindAsync(context, parentId, ct) ?? throw ApiException.BadRequest("上级组织不存在") : null;
        var oldParent = existing?.ParentId is ulong oldParentId ? await FindAsync(context, oldParentId, ct) : null;
        var parentChanged = existing is not null && existing.ParentId != request.ParentId;
        var protectedProjectIds = parentChanged
            ? await ActiveProjectsWithValidOwnerInSubtreeAsync(context, id!.Value, ct)
            : [];
        var kind = existing is not null && !parentChanged
            ? existing.Kind
            : newParent?.Kind switch
            {
                null => "DIVISION",
                "DIVISION" => "DEPARTMENT",
                "DEPARTMENT" => "SECTION",
                _ => throw ApiException.BadRequest("课别下不能再新增下级，组织层级为 事业部 > 部门 > 课别")
            };
        if (parentChanged && await MaxDepthAsync(context, id!.Value, ct) > (kind switch { "DIVISION" => 2, "DEPARTMENT" => 1, _ => 0 })) throw ApiException.BadRequest("超出 事业部 > 部门 > 课别 三级");
        var name = request.Name.Trim();
        var duplicate = await context.Departments.AnyAsync(d =>
            d.Name == name && d.Kind == kind && d.ParentId == request.ParentId && (id == null || d.Id != id), ct);
        if (duplicate) throw ApiException.Conflict("同一上级和层级下组织名称已存在");
        // Snapshot pre-mutation values now: `existing` gets attached and mutated below,
        // so reading it after that point for the audit trail would show the new values.
        var oldName = existing?.Name;
        var oldKind = existing?.Kind;
        var oldSortNo = existing?.SortNo;
        var oldStatus = existing?.Status;
        var oldParentIdForAudit = existing?.ParentId;
        ulong resultId;
        if (id is null)
        {
            var created = new Department { Name = name, ParentId = request.ParentId, Kind = kind, SortNo = request.SortNo ?? 0, Status = AccountStatuses.Active };
            context.Departments.Add(created);
            await context.SaveChangesAsync(ct);
            resultId = created.Id;
        }
        else
        {
            resultId = id.Value;
            var target = existing!;
            var leaderBaseline = parentChanged ? await LeaderViolationsAsync(context, ct) : null;
            // Re-attach for update: `existing` was loaded no-tracking above (FindAsync).
            context.Attach(target);
            if (kind != "DEPARTMENT" && existing!.Kind == "DEPARTMENT"
                && await context.OutsourceContactDepartments.AnyAsync(d => d.OrgId == resultId, ct))
                throw ApiException.BadRequest("该部门已出现在厂商对接联络表中，不能改变层级，请先在联络表里移除这个部门");
            target.Name = name;
            target.ParentId = request.ParentId;
            target.Kind = kind;
            if (request.SortNo is int sortNo) target.SortNo = sortNo;
            await context.SaveChangesAsync(ct);
            // The contact sheets show the organisation's current name (and the 迅得 title that still follows it).
            if (oldName is not null && oldName != name)
            {
                await context.OutsourceContactDepartments.Where(d => d.OrgId == resultId && d.InternalTitle == "迅得" + oldName + "窗口")
                    .ExecuteUpdateAsync(set => set.SetProperty(d => d.InternalTitle, "迅得" + name + "窗口"), ct);
                await context.OutsourceContactDepartments.Where(d => d.OrgId == resultId)
                    .ExecuteUpdateAsync(set => set.SetProperty(d => d.Name, name), ct);
            }
            if (parentChanged)
            {
                await RecomputeAsync(context, resultId, kind, ct);
                await EnsureProjectOwnerSectionsRemainActiveAsync(context, protectedProjectIds, ct);
                await EnsureLeaderRulesAsync(context, leaderBaseline!, ct);
            }
        }
        var row = await FindAsync(context, resultId, ct) ?? throw ApiException.NotFound();
        await audit.WriteAsync(context.Database.Connection(), context.Database.Transaction(), actor.Id, id is null ? "DEPT_CREATE" : "DEPT_UPDATE", "department", resultId, new
        {
            name = row.Name,
            row.Kind,
            parentId = row.ParentId,
            row.SortNo,
            targetName = row.Name,
            oldParentId = oldParentIdForAudit,
            newParentId = row.ParentId,
            oldParentName = oldParent?.Name,
            newParentName = newParent?.Name,
            changes = AuditChange.OnlyChanged(
                new AuditChange("name", "组织名称", oldName, row.Name),
                new AuditChange("parent", "上级组织", DepartmentAuditJson(oldParent), DepartmentAuditJson(newParent)),
                new AuditChange("kind", "组织层级", oldKind, row.Kind),
                new AuditChange("sortNo", "排序号", oldSortNo, row.SortNo),
                new AuditChange("status", "状态", oldStatus, row.Status))
        }, null, ct);
        var result = new DepartmentResponse(row.Id, row.Name, row.ParentId, row.Kind, row.SortNo, row.Status);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<DepartmentResponse> SetStatusAsync(CurrentUser actor, ulong id, string status, CancellationToken ct)
    {
        status = AdminValidation.Status(status);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await AccessService.LockManagementAsync(context.Database.Connection(), context.Database.RequireTransaction(), ct);
        actor = await AccessService.RecheckActorAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, ct);
        AccessService.RequireInternal(actor);
        await AccessService.RequirePermissionAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, "dept:manage", ct);
        var row = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
        if (status == AccountStatuses.Disabled && row.Status != AccountStatuses.Disabled)
        {
            var affected = await ActiveProjectsWithValidOwnerInSubtreeAsync(context, id, ct);
            if (affected.Length > 0)
                throw ApiException.BadRequest($"该组织范围内仍有 {affected.Length} 个未结束项目负责人，请先结束相关项目");
        }
        var oldStatus = row.Status;
        context.Attach(row);
        row.Status = status;
        await context.SaveChangesAsync(ct);
        await audit.WriteAsync(context.Database.Connection(), context.Database.Transaction(), actor.Id, "DEPT_STATUS", "department", id, new
        {
            row.Name,
            row.Kind,
            oldStatus,
            newStatus = status,
            targetName = row.Name,
            changes = AuditChange.OnlyChanged(new AuditChange("status", "状态", oldStatus, status))
        }, null, ct);
        await tx.CommitAsync(ct);
        return new DepartmentResponse(row.Id, row.Name, row.ParentId, row.Kind, row.SortNo, status);
    }

    public async Task DeleteAsync(CurrentUser actor, ulong id, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await AccessService.LockManagementAsync(context.Database.Connection(), context.Database.RequireTransaction(), ct);
        actor = await AccessService.RecheckActorAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, ct);
        AccessService.RequireInternal(actor);
        await AccessService.RequirePermissionAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, "dept:manage", ct);
        await AccessService.RequirePermissionAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, "dept:delete", ct);
        var row = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
        if (await context.Departments.AnyAsync(d => d.ParentId == id, ct)) throw ApiException.BadRequest("请先删除下级组织节点");
        if (await context.Users.AnyAsync(u => u.DepartmentId == id, ct)) throw ApiException.BadRequest("该组织仍有用户，请先调整用户归属或停用组织");
        if (await context.Announcements.AnyAsync(a => a.DepartmentId == id, ct)
            || await context.AnnouncementDepartments.AnyAsync(d => d.DepartmentId == id, ct))
            throw ApiException.BadRequest("该组织已被公告署名或接收范围引用，请停用组织以保留历史。");
        if (await context.OutsourceContactDepartments.AnyAsync(d => d.OrgId == id, ct))
            throw ApiException.BadRequest("该组织已出现在厂商对接联络表中，请先在联络表里移除这个部门，或停用组织以保留历史");
        // oem_flow_template_scopes.department_id has no FK, so check it explicitly instead of orphaning the binding.
        if (await context.OemFlowTemplateScopes.AnyAsync(scope => scope.DepartmentId == id, ct))
            throw ApiException.BadRequest("该组织仍绑定 ODM/OEMA 审批模板，请先在审批模板中解除绑定");
        // Both would otherwise surface as a foreign-key failure (500) or silently shrink someone's data range.
        if (await context.Projects.AnyAsync(project => project.SectionId == id, ct))
            throw ApiException.BadRequest("该课别仍被项目引用，请停用组织以保留历史");
        if (await context.RoleDataScopeOrgs.AnyAsync(scope => scope.OrgId == id, ct)
            || await context.UserDataScopeOrgs.AnyAsync(scope => scope.OrgId == id, ct))
            throw ApiException.BadRequest("该组织仍在角色或账号的指定组织范围中，请先调整范围");
        await audit.WriteAsync(context.Database.Connection(), context.Database.Transaction(), actor.Id, "DEPT_DELETE", "department", id, new { row.Name, row.Kind, targetName = row.Name, changes = Array.Empty<AuditChange>() }, null, ct);
        await context.Departments.Where(d => d.Id == id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task EnsureActiveAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        ulong? current = id;
        var visited = new HashSet<ulong>();
        while (current is ulong currentId)
        {
            if (!visited.Add(currentId) || visited.Count > 32) throw ApiException.BadRequest("组织层级无效");
            var row = await context.Departments.AsNoTracking().Where(d => d.Id == currentId)
                .Select(d => new { d.ParentId, d.Status }).SingleOrDefaultAsync(ct);
            if (row is null) throw ApiException.BadRequest(currentId == id ? "组织不存在" : "组织层级无效");
            if (row.Status != AccountStatuses.Active) throw ApiException.BadRequest("组织已被停用");
            current = row.ParentId;
        }
    }

    /// <summary>
    /// Organisation leader invariants (2026-11-05): one person leads at most one organisation, and a leader belongs
    /// to the organisation they lead or one of its descendants. Called after a write inside the management-locked
    /// transaction, so it sees the pending state and a violation rolls the write back.
    /// Only violations this write introduces are refused: <paramref name="before"/> holds the ones that already existed
    /// (<see cref="LeaderViolationsAsync"/> taken before the write), so old inconsistent data never blocks an unrelated
    /// save that names somebody else; it is cleaned up on the organisation page.
    /// </summary>
    internal static async Task EnsureLeaderRulesAsync(YfDbContext context, IReadOnlySet<string> before, CancellationToken ct)
    {
        var introduced = (await LeaderViolationListAsync(context, ct)).FirstOrDefault(x => !before.Contains(x.Key));
        if (introduced is not null) throw ApiException.BadRequest(introduced.Message);
    }

    /// <summary>The leader-rule violations present right now, as stable keys; take it before a write.</summary>
    internal static async Task<IReadOnlySet<string>> LeaderViolationsAsync(YfDbContext context, CancellationToken ct) =>
        (await LeaderViolationListAsync(context, ct)).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);

    private sealed record LeaderViolation(string Key, string Message);

    private static async Task<List<LeaderViolation>> LeaderViolationListAsync(YfDbContext context, CancellationToken ct)
    {
        var violations = new List<LeaderViolation>();
        var departments = await context.Departments.AsNoTracking()
            .Select(d => new { d.Id, d.Name, d.ParentId, d.LeaderAccountId }).ToArrayAsync(ct);
        var led = departments.Where(d => d.LeaderAccountId.HasValue).ToArray();
        if (led.Length == 0) return violations;
        var leaderIds = led.Select(d => d.LeaderAccountId!.Value).Distinct().ToArray();
        var leaders = await context.Users.AsNoTracking().Where(user => Enumerable.Contains(leaderIds, user.Id))
            .Select(user => new { user.Id, user.RealName, user.DepartmentId }).ToDictionaryAsync(user => user.Id, ct);
        var parents = departments.ToDictionary(d => d.Id, d => d.ParentId);
        foreach (var group in led.GroupBy(d => d.LeaderAccountId!.Value).Where(group => group.Count() > 1))
        {
            var name = leaders.TryGetValue(group.Key, out var person) ? person.RealName : group.Key.ToString();
            violations.Add(new($"many:{group.Key}:{string.Join(',', group.Select(d => d.Id).Order())}",
                $"{name}同时是「{string.Join("」「", group.Select(d => d.Name))}」的主管，一人只能担任一个组织的主管"));
        }
        foreach (var department in led)
        {
            if (!leaders.TryGetValue(department.LeaderAccountId!.Value, out var leader)) continue;
            if (!IsWithin(parents, leader.DepartmentId, department.Id))
                violations.Add(new($"outside:{department.Id}:{leader.Id}:{leader.DepartmentId}",
                    $"{leader.RealName}不属于「{department.Name}」或其下级组织，不能担任该组织主管；请先更换该组织主管"));
        }
        return violations;
    }

    internal static bool IsWithin(IReadOnlyDictionary<ulong, ulong?> parents, ulong? memberDepartmentId, ulong ancestorId)
    {
        var current = memberDepartmentId;
        for (var guard = 0; current is ulong id && guard < 32; guard++)
        {
            if (id == ancestorId) return true;
            current = parents.GetValueOrDefault(id);
        }
        return false;
    }

    private static void Validate(DepartmentUpsert r) { if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Trim().EnumerateRunes().Count() > 64) throw ApiException.BadRequest("组织名称需为 1~64 个字符"); if (r.SortNo < 0) throw ApiException.BadRequest("排序号不能为负数"); }
    private static object? DepartmentAuditJson(Department? department) => department is null ? null : new { department.Id, department.Name };

    private static Task<Department?> FindAsync(YfDbContext context, ulong id, CancellationToken ct) =>
        context.Departments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);

    private static async Task<bool> WouldCycleAsync(YfDbContext context, ulong id, ulong? parent, CancellationToken ct)
    {
        for (var n = 0; parent.HasValue && n <= 32; n++)
        {
            if (parent == id) return true;
            parent = await context.Departments.Where(d => d.Id == parent).Select(d => (ulong?)d.ParentId!).SingleOrDefaultAsync(ct);
        }
        return parent.HasValue;
    }

    private static async Task<int> MaxDepthAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        var children = await context.Departments.Where(d => d.ParentId == id).Select(d => d.Id).ToArrayAsync(ct);
        var max = 0;
        foreach (var child in children) max = Math.Max(max, 1 + await MaxDepthAsync(context, child, ct));
        return max;
    }

    private static async Task RecomputeAsync(YfDbContext context, ulong id, string kind, CancellationToken ct)
    {
        var childKind = kind switch { "DIVISION" => "DEPARTMENT", "DEPARTMENT" => "SECTION", _ => null };
        var children = await context.Departments.Where(d => d.ParentId == id).Select(d => d.Id).ToArrayAsync(ct);
        if (children.Length > 0 && childKind is null) throw ApiException.BadRequest("课别下不能再有下级，超出 事业部 > 部门 > 课别");
        foreach (var child in children)
        {
            await context.Departments.Where(d => d.Id == child).ExecuteUpdateAsync(s => s.SetProperty(d => d.Kind, childKind!), ct);
            await RecomputeAsync(context, child, childKind!, ct);
        }
    }

    private static async Task<ulong[]> SubtreeIdsAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        var result = new List<ulong> { id };
        var visited = new HashSet<ulong> { id };
        var frontier = new[] { id };
        while (frontier.Length > 0)
        {
            var children = await context.Departments.Where(d => d.ParentId != null && Enumerable.Contains(frontier, d.ParentId!.Value))
                .OrderBy(d => d.Id).Select(d => d.Id).ToArrayAsync(ct);
            frontier = children.Where(visited.Add).ToArray();
            result.AddRange(frontier);
            if (result.Count > 100_000) throw ApiException.BadRequest("组织层级无效");
        }
        return result.ToArray();
    }

    private static IQueryable<ulong> ValidSectionIds(YfDbContext context) =>
        context.Departments.Where(section => section.Kind == "SECTION" && section.Status == AccountStatuses.Active
            && (section.ParentId == null || context.Departments.Any(parent => parent.Id == section.ParentId
                && parent.Kind == "DEPARTMENT" && parent.Status == AccountStatuses.Active
                && (parent.ParentId == null || context.Departments.Any(root => root.Id == parent.ParentId
                    && root.Kind == "DIVISION" && root.Status == AccountStatuses.Active && root.ParentId == null)))))
            .Select(section => section.Id);

    private static async Task<ulong[]> ActiveProjectsWithValidOwnerInSubtreeAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        var departmentIds = await SubtreeIdsAsync(context, id, ct);
        var validSections = ValidSectionIds(context);
        return await (from g in context.Projects
                      join u in context.Users on g.ResponsibleUserId equals (ulong?)u.Id
                      where g.Status == "IN_PROGRESS"
                          && u.DepartmentId != null
                          && Enumerable.Contains(departmentIds, u.DepartmentId.Value)
                          && validSections.Contains(u.DepartmentId.Value)
                      select g.Id).Distinct().OrderBy(id => id).ToArrayAsync(ct);
    }

    private static async Task EnsureProjectOwnerSectionsRemainActiveAsync(YfDbContext context, ulong[] projectIds, CancellationToken ct)
    {
        if (projectIds.Length == 0) return;
        var validSections = ValidSectionIds(context);
        var count = await (from g in context.Projects
                           join u in context.Users on g.ResponsibleUserId equals (ulong?)u.Id
                           join section in context.Departments on u.DepartmentId equals (ulong?)section.Id
                           where Enumerable.Contains(projectIds, g.Id) && !validSections.Contains(section.Id)
                           select g.Id).Distinct().CountAsync(ct);
        if (count > 0)
            throw ApiException.BadRequest($"组织调整会使 {count} 个未结束项目的负责人失去有效课别，请先结束相关项目");
    }
}
