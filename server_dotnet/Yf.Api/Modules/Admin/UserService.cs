using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.SystemManagement;

namespace Yf.Api.Modules.Admin;

public sealed partial class UserService(IDbContextFactory<YfDbContext> dbFactory, PermissionService permissionCeiling, AuditService audit)
{
    private const string UserManagePermission = "user:manage";
    private const string UserStatusPermission = "user:status";

    public async Task<PageResponse<UserResponse>> ListAsync(CurrentUser actor, ulong page, uint size, ulong offset, string? keyword, ulong? departmentId, string? status, CancellationToken ct, bool forExport = false)
    {
        AccessService.RequireInternal(actor);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await context.Database.OpenConnectionAsync(ct);
        // List access follows the action. Export rechecks its own grant on every page of the workbook.
        var codes = await AccessService.PermissionCodesAsync(context.Database.Connection(), null, actor.Id, ct);
        if (forExport ? !codes.Contains("user:export")
            : !codes.Any(code => code is "user:view" or UserManagePermission or "user:create" or UserStatusPermission or "user:reset_password" or "user:export"))
            throw ApiException.Forbidden();
        var full = forExport || codes.Any(code => code is "user:view" or UserManagePermission);
        var query = context.Users.AsNoTracking().Where(x => x.UserType == UserTypes.Internal);
        var term = keyword?.Trim();
        if (!string.IsNullOrWhiteSpace(term))
        {
            var pattern = QueryValues.ContainsPattern(term);
            query = query.Where(x => EF.Functions.Like(x.EmployeeNo, pattern, QueryValues.LikeEscape) || EF.Functions.Like(x.RealName, pattern, QueryValues.LikeEscape) || full && EF.Functions.Like(x.Email, pattern, QueryValues.LikeEscape));
        }
        if (departmentId.HasValue) query = query.Where(x => x.DepartmentId == departmentId);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.Status == status);
        var total = (ulong)await query.LongCountAsync(ct);
        var rows = offset > int.MaxValue
            ? []
            : await query.OrderByDescending(x => x.Id).Skip((int)offset).Take(checked((int)size)).ToListAsync(ct);
        // Action-only users only need a target selector.
        var list = full ? await ToResponsesAsync(context, rows, ct) : rows.Select(u => new UserResponse(
            u.Id, u.EmployeeNo, u.RealName, "", u.UserType, "", null, u.DepartmentId, null, u.Status,
            false, null, default, null, null, [], [], "")).ToList();
        return new(list, total, page, size);
    }

    private static async Task RequireUserReadAsync(YfDbContext context, CurrentUser actor, CancellationToken ct, bool typeOwners = false)
    {
        var connection = context.Database.Connection();
        var codes = await AccessService.PermissionCodesAsync(connection, context.Database.CurrentTransaction is null ? null : context.Database.RequireTransaction(), actor.Id, ct);
        if (!codes.Any(code => code is "user:view" or UserManagePermission)
            || !(codes.Any(code => code is "user:grant" or "user:access_view")
                || typeOwners && codes.Contains(OutsourcePermissions.TypeOwnerManage)))
            throw ApiException.Forbidden();
    }

    /// <summary>Effective data ranges of one internal account, including the role default it inherits.</summary>
    public async Task<DataScopeResponse[]> GetDataScopesAsync(CurrentUser actor, ulong id, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await context.Database.OpenConnectionAsync(ct);
        await RequireUserReadAsync(context, actor, ct);
        _ = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
        return await DescribeScopesAsync(context, id, ct);
    }

    /// <summary>The outsourcing types this account owns for importing and sending (the lists are edited with the account).</summary>
    public async Task<UserOutsourceTypesResponse> GetOutsourceTypesAsync(CurrentUser actor, ulong id, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await context.Database.OpenConnectionAsync(ct);
        await RequireUserReadAsync(context, actor, ct, typeOwners: true);
        _ = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
        return await OutsourceTypeOwners.ForUserAsync(context, id, ct);
    }

    /// <summary>
    /// Saves the outsourcing types this account owns, inside the caller's transaction. Needs the 管理外发类型负责人
    /// permission, since it decides who may import or send which type; a null list leaves that action untouched.
    /// </summary>
    private static async Task<AuditChange[]> ApplyOutsourceTypesAsync(
        YfDbContext context, CurrentUser actor, ulong userId, IReadOnlyList<ulong>? importIds, IReadOnlyList<ulong>? sendIds, CancellationToken ct,
        IReadOnlyList<ulong>? confirmedImport = null, IReadOnlyList<ulong>? confirmedSend = null)
    {
        if (importIds is null && sendIds is null) return [];
        if (!await AccessService.HasPermissionAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id, OutsourcePermissions.TypeOwnerManage, ct))
            throw ApiException.Forbidden("设定外发类型负责人需要「管理外发类型负责人」权限");
        return await OutsourceTypeOwners.ApplyForUserAsync(context, userId, importIds?.ToArray(), sendIds?.ToArray(), ct, confirmedImport, confirmedSend);
    }

    /// <summary>
    /// Replaces this user's explicit data-range overrides. A null scope removes the override so the role default
    /// applies again. A non-administrator can never grant a range wider than their own.
    /// </summary>
    public async Task<DataScopeResponse[]> SetDataScopesAsync(
        CurrentUser actor, ulong id, DataScopeAssign request, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        ValidateScopeEntries(request.Scopes);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted, ct);
        await ManagementAsync(context, actor, "user:manage", ct);
        await RequireGrantAsync(context, actor, ct);
        var connection = context.Database.Connection();
        var dbTransaction = context.Database.RequireTransaction();
        var user = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
        if (user.UserType != UserTypes.Internal) throw ApiException.BadRequest("供应商人员请在供应商模块维护");
        await permissionCeiling.EnsureManageUserAsync(connection, dbTransaction, actor, id, ct);
        await EnsureAdminOemTransferScopeAsync(context, id, request.Scopes, ct);
        var scopeSnapshot = await DataScopeCeiling.CaptureAsync(context, actor, [id], ct);
        await ApplyUserScopeAssignmentAsync(context, actor, user, id, request.Scopes, ct);
        await DataScopeCeiling.EnsureAsync(context, scopeSnapshot, [id], DomainsOf(request.Scopes), ct);
        var result = await DescribeScopesAsync(context, id, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    /// <summary>
    /// Writes an account's explicit data ranges and its audit row; the caller owns the transaction and the gate.
    /// </summary>
    private async Task ApplyUserScopeAssignmentAsync(
        YfDbContext context, CurrentUser actor, User user, ulong id,
        IReadOnlyList<DataScopeEntry> entries, CancellationToken ct)
    {
        var connection = context.Database.Connection();
        var dbTransaction = context.Database.RequireTransaction();
        await DataScopeOrgs.EnsureChoosableAsync(context, actor, entries, ct);
        var beforeOrgs = await DataScopeOrgs.UserOrgsAsync(context, id, ct);
        var before = await context.UserDataScopes.AsNoTracking()
            .Where(setting => setting.UserId == id)
            .ToDictionaryAsync(setting => setting.Domain, setting => setting.Scope, ct);
        var existing = await context.UserDataScopes.Where(setting => setting.UserId == id).ToArrayAsync(ct);
        foreach (var entry in entries)
        {
            var row = existing.FirstOrDefault(setting => setting.Domain == entry.Domain);
            if (entry.Scope is null)
            {
                if (row is not null) context.UserDataScopes.Remove(row);
            }
            else if (row is null)
            {
                context.UserDataScopes.Add(new UserDataScope
                {
                    UserId = id, Domain = entry.Domain, Scope = entry.Scope,
                });
            }
            else row.Scope = entry.Scope;
        }
        await context.SaveChangesAsync(ct);
        await DataScopeOrgs.WriteUserAsync(context, id, entries, ct);
        var after = await context.UserDataScopes.AsNoTracking()
            .Where(setting => setting.UserId == id)
            .ToDictionaryAsync(setting => setting.Domain, setting => setting.Scope, ct);
        var afterOrgs = await DataScopeOrgs.UserOrgsAsync(context, id, ct);
        var beforeText = await DataScopeOrgs.DescribeForAuditAsync(context, before, beforeOrgs, ct);
        var afterText = await DataScopeOrgs.DescribeForAuditAsync(context, after, afterOrgs, ct);
        await audit.WriteAsync(connection, dbTransaction, actor.Id, "USER_DATA_SCOPE", "user", id, new
        {
            user.EmployeeNo,
            targetName = UserAuditName(user),
            before = beforeText,
            after = afterText,
            changes = AuditChange.OnlyChanged(new AuditChange(
                "dataScopes", "数据范围", beforeText, afterText)),
        }, null, ct);
    }

    private static async Task EnsureAdminOemTransferScopeAsync(
        YfDbContext context, ulong userId, IReadOnlyList<DataScopeEntry> scopes, CancellationToken ct)
    {
        // The OEM transfer query always treats a system administrator as ALL, so a narrower value would be a
        // configuration that silently does nothing.
        if (await AccessService.IsSystemAdminAsync(
                context.Database.Connection(), context.Database.RequireTransaction(), userId, ct)
            && scopes.Any(entry => entry.Domain == DataScopeDomains.OemTransfer
                && entry.Scope is not null && entry.Scope != DataScopeValues.All))
            throw ApiException.BadRequest("系统管理员的 ODM/OEMA 传递单范围固定为全部");
    }

    private static void ValidateScopeEntries(IReadOnlyList<DataScopeEntry>? entries)
    {
        if (entries is null || entries.Count == 0) throw ApiException.BadRequest("请提供数据范围");
        if (entries.Any(entry => entry is null)) throw ApiException.BadRequest("数据范围不能包含空项");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!DataScopeDomains.IsValid(entry.Domain))
                throw ApiException.BadRequest($"未知的数据范围: {entry.Domain}");
            if (!seen.Add(entry.Domain))
                throw ApiException.BadRequest($"数据范围重复: {entry.Domain}");
            if (entry.Scope is not null && !DataScopeValues.IsValid(entry.Scope))
                throw ApiException.BadRequest("数据范围只能为 SELF、ORG、ORGS 或 ALL");
            DataScopeOrgs.Validate(entry);
        }
    }

    private static string[] DomainsOf(IReadOnlyList<DataScopeEntry>? entries) =>
        entries is null ? [] : entries.Select(entry => entry.Domain).ToArray();

    private static async Task<DataScopeResponse[]> DescribeScopesAsync(
        YfDbContext context, ulong id, CancellationToken ct)
    {
        var local = await context.UserDataScopes.AsNoTracking()
            .Where(setting => setting.UserId == id)
            .ToDictionaryAsync(setting => setting.Domain, setting => setting.Scope, ct);
        // The OEM transfer query treats a system administrator as ALL, so the editor must report the same value
        // instead of showing a configured SELF that the query ignores.
        var isAdmin = await AccessService.IsSystemAdminAsync(
            context.Database.Connection(), context.Database.Transaction(), id, ct);
        var orgs = await DataScopeOrgs.UserOrgsAsync(context, id, ct);
        var roleDefaults = await context.UserRoles.Where(x => x.UserId == id)
            .Join(context.Roles.Where(x => x.Status == AccountStatuses.Active), x => x.RoleId, x => x.Id, (_, role) => role.Id)
            .Join(context.RoleDataScopes, roleId => roleId, x => x.RoleId, (_, setting) => new { setting.Domain, setting.Scope })
            .ToDictionaryAsync(x => x.Domain, x => x.Scope, ct);
        var result = new List<DataScopeResponse>(DataScopeDomains.All.Length);
        foreach (var domain in DataScopeDomains.All)
        {
            var effective = domain == DataScopeDomains.OemTransfer && isAdmin
                ? DataScopeValues.All
                : (await DataScopeService.ResolveAsync(context, id, domain, ct)).Scope;
            var stored = local.GetValueOrDefault(domain);
            var inherited = roleDefaults.GetValueOrDefault(domain);
            var source = domain == DataScopeDomains.OemTransfer && isAdmin ? "系统管理员"
                : stored is not null ? "个人指定"
                : inherited is not null ? "角色默认"
                : effective != DataScopeValues.Org ? "系统默认"
                // 公告范围的默认扩大只来自公告管理权限，与是否担任主管无关。
                : domain == DataScopeDomains.Announcement ? "公告权限默认" : "主管默认";
            // A resolved ORG may come from 指定组织; the editor then names the setting behind it.
            var label = effective == DataScopeValues.Org && (stored ?? inherited) == DataScopeValues.Orgs
                ? DataScopeValues.Label(DataScopeValues.Orgs) : DataScopeValues.Label(effective);
            result.Add(new(domain, DataScopeDomains.Label(domain), stored, effective, label, orgs[domain].ToArray(), source));
        }
        return result.ToArray();
    }

    private static Dictionary<string, string> OrderedScopes(IReadOnlyDictionary<string, string> scopes) =>
        scopes.OrderBy(setting => setting.Key, StringComparer.Ordinal)
            .ToDictionary(setting => setting.Key, setting => setting.Value);

    public async Task<RoleOption[]> RoleOptionsAsync(CurrentUser actor, string? keyword, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await context.Database.OpenConnectionAsync(ct);
        var connection = context.Database.Connection();
        var owned = (await permissionCeiling.GetCodesAsync(connection, null, actor.Id, ct)).ToArray();
        if (!owned.Any(code => code is UserManagePermission or "user:create" or "user:export"))
            throw ApiException.Forbidden();
        var isAdmin = await AccessService.IsSystemAdminAsync(connection, null, actor.Id, ct);
        var term = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();
        var query = context.Roles.AsNoTracking().Where(role => role.Status == AccountStatuses.Active
            && !(role.IsBuiltIn && role.Name == AdminBuiltIns.SupplierRoleName)
            && (isAdmin || (!(role.IsBuiltIn && role.Name == BuiltInRoleNames.SystemAdministrator)
                && !context.RolePermissions.Where(rp => rp.RoleId == role.Id)
                    .Join(context.Permissions.Where(p => p.Type != "MENU"), rp => rp.PermissionId, p => p.Id, (_, p) => p.Code)
                    .Any(code => !Enumerable.Contains(owned, code)))));
        if (term is not null)
        {
            var pattern = QueryValues.ContainsPattern(term);
            query = query.Where(role => EF.Functions.Like(role.Name, pattern, QueryValues.LikeEscape));
        }
        return await query.OrderBy(role => role.Id).Select(role => new RoleOption(role.Id, role.Name)).ToArrayAsync(ct);
    }

    /// <param name="importedInitialPassword">Batch import: the initial password is only length-checked (see PasswordService.ValidateInitial).</param>
    public async Task<UserResponse> CreateAsync(CurrentUser actor, UserCreate request, CancellationToken ct, bool importedInitialPassword = false)
    {
        AdminValidation.EmployeeNo(request.EmployeeNo); ValidateName(request.RealName); AdminValidation.OptionalEmail(request.Email);
        var networkScope = AccountNetworkAccess.ValidateScope(request.NetworkScope ?? AccountNetworkAccess.Any);
        if (importedInitialPassword) PasswordService.ValidateInitial(request.Password); else PasswordService.Validate(request.Password);
        var roleId = AdminValidation.OneRole(request.RoleId, request.RoleIds, true);
        if (request.DepartmentId is not ulong departmentId) throw ApiException.BadRequest("请选择所属组织");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await ManagementAuthorization.PrecheckAsync(context, actor, "user:create", ct);
        var passwordHash = importedInitialPassword
            ? await PasswordService.HashInitialAsync(request.Password, ct)
            : await PasswordService.HashAsync(request.Password, ct);
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await ManagementAsync(context, actor, "user:create", ct);
        var connection = context.Database.Connection(); var dbTransaction = context.Database.RequireTransaction();
        if (importedInitialPassword)
            await AccessService.RequirePermissionAsync(connection, dbTransaction, actor, "user:import", ct);
        if (request.OutsourceImportTypeIds is not null || request.OutsourceSendTypeIds is not null)
            await AccessService.RequirePermissionAsync(connection, dbTransaction, actor, UserManagePermission, ct);
        await permissionCeiling.EnsureManageRoleAsync(connection, dbTransaction, actor, roleId, ct);
        var scopeSnapshot = await DataScopeCeiling.CaptureAsync(context, actor, [], ct);
        if (request.ExpectedScopeVersion is { } scopeVersion)
            AuthorizationStamp.Check(scopeVersion, await AuthorizationStamp.ScopeVersionAsync(context, roleId, ct));
        await DepartmentService.EnsureActiveAsync(context, departmentId, ct);
        await EnsureRoleAssignableAsync(context, roleId, ct);
        var employeeNo = request.EmployeeNo.Trim();
        if (await context.Users.AnyAsync(x => x.EmployeeNo == employeeNo, ct)) throw ApiException.Conflict("账号已存在");
        var user = new User
        {
            EmployeeNo = employeeNo, PasswordHash = passwordHash, RealName = request.RealName.Trim(),
            Email = request.Email?.Trim() ?? "", UserType = UserTypes.Internal, DepartmentId = departmentId, Status = AccountStatuses.Active,
            NetworkScope = networkScope,
            MustChangePassword = true, FailedLoginAttempts = 0, CreatedBy = actor.Id
        };
        context.Users.Add(user); await context.SaveChangesAsync(ct);
        context.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = roleId }); await context.SaveChangesAsync(ct);
        // 创建时就可以把个人范围定下来，避免“先按角色默认建好、再进编辑框收紧”的两步操作。
        if (request.Scopes is { Count: > 0 })
        {
            await RequireGrantAsync(context, actor, ct);
            ValidateScopeEntries(request.Scopes);
            await EnsureAdminOemTransferScopeAsync(context, user.Id, request.Scopes, ct);
            await ApplyUserScopeAssignmentAsync(context, actor, user, user.Id, request.Scopes, ct);
        }
        var outsourceChanges = await ApplyOutsourceTypesAsync(context, actor, user.Id, request.OutsourceImportTypeIds, request.OutsourceSendTypeIds, ct);
        // The new account's range comes from its role, its organisation and any range given here; all must stay
        // inside the creator's own range.
        await DataScopeCeiling.EnsureAsync(context, scopeSnapshot, [user.Id], DomainsOf(request.Scopes), ct);
        var created = await FindAsync(context, user.Id, ct) ?? throw ApiException.NotFound();
        var role = await FindRoleAsync(context, roleId, ct) ?? throw ApiException.BadRequest($"角色不存在: {roleId}");
        var department = await FindDepartmentAsync(context, departmentId, ct);
        await audit.WriteAsync(connection, dbTransaction, actor.Id, "USER_CREATE", "user", user.Id, new
        {
            employeeNo = created.EmployeeNo, request.DepartmentId, roleId, created.RealName, created.Email,
            departmentName = department?.Name, roleName = role.Name, targetName = UserAuditName(created),
            changes = AuditChange.OnlyChanged([
                new AuditChange("employeeNo", "账号", null, created.EmployeeNo), new AuditChange("realName", "姓名", null, created.RealName),
                new AuditChange("email", "邮箱", null, created.Email), new AuditChange("departmentId", "所属组织", null, DepartmentAuditJson(department)),
                new AuditChange("networkScope", "登录网络", null, created.NetworkScope),
                new AuditChange("roleId", "角色", null, RoleAuditJson(role)), new AuditChange("status", "状态", null, created.Status),
                .. outsourceChanges])
        }, null, ct);
        var result = await JsonAsync(context, created, ct); await transaction.CommitAsync(ct); return result;
    }

    public async Task<UserResponse> UpdateAsync(CurrentUser actor, ulong id, UserUpdate request, CancellationToken ct)
    {
        if (request.RealName is not null) ValidateName(request.RealName);
        if (request.Email is not null) AdminValidation.OptionalEmail(request.Email);
        var networkScope = request.NetworkScope is null ? null : AccountNetworkAccess.ValidateScope(request.NetworkScope);
        var departmentSpecified = request.DepartmentId.ValueKind != System.Text.Json.JsonValueKind.Undefined;
        ulong? departmentId = request.DepartmentId.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null => null,
            System.Text.Json.JsonValueKind.Number when request.DepartmentId.TryGetUInt64(out var parsed) => parsed,
            _ => throw ApiException.BadRequest("组织编号格式不正确")
        };
        var roleId = AdminValidation.OneRole(request.RoleId, request.RoleIds, false);
        var changes = new UserChanges(roleId, departmentId, departmentSpecified, networkScope, request.RealName, request.Email, request.Scopes,
            request.OutsourceImportTypeIds, request.OutsourceSendTypeIds, request.PermissionOverrides,
            request.ConfirmedLastImportTypeIds, request.ConfirmedLastSendTypeIds);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await ManagementAsync(context, actor, UserManagePermission, ct);
        var user = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
        if (user.UserType != UserTypes.Internal) throw ApiException.BadRequest("供应商人员请在供应商模块维护");
        await EnsureManageUserAsync(context, actor, id, ct);
        if (request.ExpectedAuthorizationVersion is { } expected)
        {
            var current = (await context.UserRoles.AsNoTracking().Where(x => x.UserId == id).ToArrayAsync(ct)).ToLookup(x => x.UserId, x => x.RoleId);
            AuthorizationStamp.Check(expected, (await AuthorizationStamp.UsersAsync(context, [user], current, ct))[id]);
        }
        if (request.ExpectedScopeVersion is { } scopeVersion)
        {
            var targetRole = roleId != 0 ? roleId : await context.UserRoles.Where(x => x.UserId == id)
                .OrderBy(x => x.RoleId).Select(x => x.RoleId).FirstOrDefaultAsync(ct);
            AuthorizationStamp.Check(scopeVersion, await AuthorizationStamp.ScopeVersionAsync(context, targetRole, ct));
        }
        var updated = await UpdateUserAsync(context, actor, user, changes, null, ct);
        var result = await JsonAsync(context, updated, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    public async Task<UserBatchResponse> BatchUpdateAsync(CurrentUser actor, UserBatchUpdate request, CancellationToken ct)
    {
        if (request.UserIds is not { Length: >= 1 and <= 100 })
            throw ApiException.BadRequest("请选择 1 到 100 个账号");
        var hasProfileChanges = request.RoleId is not null || request.DepartmentId is not null || request.NetworkScope is not null;
        if (!hasProfileChanges && request.Status is null) throw ApiException.BadRequest("请提供要变更的字段");

        // Combined edits need both grants, including when permissions change midway through a batch.
        var permission = hasProfileChanges ? UserManagePermission : UserStatusPermission;
        var combined = hasProfileChanges && request.Status is not null;
        await using (var context = await dbFactory.CreateDbContextAsync(ct))
        {
            await ManagementAuthorization.PrecheckAsync(context, actor, permission, ct);
            if (combined) await ManagementAuthorization.PrecheckAsync(context, actor, UserStatusPermission, ct);
        }

        var changes = new UserChanges(
            AdminValidation.OneRole(request.RoleId, null, false),
            request.DepartmentId, request.DepartmentId.HasValue,
            request.NetworkScope is null ? null : AccountNetworkAccess.ValidateScope(request.NetworkScope));
        var status = request.Status is null ? null : AdminValidation.Status(request.Status);
        var succeeded = new List<ulong>();
        var failed = new List<UserBatchFailure>();
        foreach (var id in request.UserIds.Distinct())
        {
            string? employeeNo = null;
            try
            {
                await using var context = await dbFactory.CreateDbContextAsync(ct);
                await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
                await ManagementAsync(context, actor, permission, ct);
                if (combined)
                    await AccessService.RequirePermissionAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, UserStatusPermission, ct);
                var user = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
                employeeNo = user.EmployeeNo;
                if (user.UserType != UserTypes.Internal) throw ApiException.BadRequest("仅支持内部账号");
                if (status == AccountStatuses.Disabled && id == actor.Id)
                    throw ApiException.BadRequest("不能停用自己的账号");
                await EnsureManageUserAsync(context, actor, id, ct);
                if (status is not null && user.Status == status)
                    throw ApiException.BadRequest(status == AccountStatuses.Active ? "账号已启用" : "账号已停用");

                if (hasProfileChanges) await UpdateUserAsync(context, actor, user, changes, status, ct);
                else await SetUserStatusAsync(context, actor, user, status!, ct);

                await transaction.CommitAsync(ct);
                succeeded.Add(id);
            }
            catch (ApiException error)
            {
                failed.Add(new(id, employeeNo, error.Message));
            }
            catch (Exception error) when (error is MySqlException { Number: 1205 or 1213 }
                or DbUpdateException { InnerException: MySqlException { Number: 1205 or 1213 } }
                or InvalidOperationException { InnerException: MySqlException { Number: 1205 or 1213 } })
            {
                failed.Add(new(id, employeeNo, ApiException.Busy().Message));
            }
        }
        return new(succeeded.ToArray(), failed.ToArray());
    }

    private sealed record UserChanges(ulong RoleId, ulong? DepartmentId, bool DepartmentSpecified, string? NetworkScope,
        string? RealName = null, string? Email = null, IReadOnlyList<DataScopeEntry>? Scopes = null,
        IReadOnlyList<ulong>? OutsourceImportTypeIds = null, IReadOnlyList<ulong>? OutsourceSendTypeIds = null,
        IReadOnlyList<PermissionOverride>? PermissionOverrides = null,
        IReadOnlyList<ulong>? ConfirmedLastImportTypeIds = null, IReadOnlyList<ulong>? ConfirmedLastSendTypeIds = null);

    private static async Task EnsureResponsibleKeepsProjectViewAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        if (!await AccessService.UsersWithPermission(context, "project:view").AnyAsync(userId => userId == id, ct))
            await EnsureNoActiveProjectResponsibilityAsync(context, id, ct);
    }

    /// <param name="roleId">编辑框里尚未保存的角色：按它预览权限来源，不改账号。</param>
    public async Task<UserAccessResponse> GetAccessAsync(CurrentUser actor, ulong id, CancellationToken ct, ulong? roleId = null)
    {
        AccessService.RequireInternal(actor);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await context.Database.OpenConnectionAsync(ct);
        await RequireUserReadAsync(context, actor, ct);
        var user = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
        if (user.UserType != UserTypes.Internal) throw ApiException.BadRequest("供应商人员请在供应商模块维护");
        // 预览会看到那个角色带的权限，所以只给能分配它的人。
        if (roleId is ulong preview
            && (!await AccessService.HasPermissionAsync(context.Database.Connection(), null, actor.Id, "user:grant", ct)
                || !(await permissionCeiling.GetManageableRoleIdsAsync(context.Database.Connection(), null, actor, [preview], ct)).Contains(preview)))
            throw ApiException.Forbidden();
        return await UserPermissionOverrides.DescribeAsync(context, id, ct, roleId);
    }

    private static Task RequireGrantAsync(YfDbContext context, CurrentUser actor, CancellationToken ct) =>
        AccessService.RequirePermissionAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, "user:grant", ct);

    private Task EnsureManageUserAsync(YfDbContext context, CurrentUser actor, ulong id, CancellationToken ct) =>
        permissionCeiling.EnsureManageUserAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor, id, ct);

    private async Task<User> UpdateUserAsync(
        YfDbContext context, CurrentUser actor, User user, UserChanges request, string? status, CancellationToken ct)
    {
        var id = user.Id;
        var roleId = request.RoleId;
        var departmentId = request.DepartmentId;
        var departmentSpecified = request.DepartmentSpecified;
        var networkScope = request.NetworkScope;
        var connection = context.Database.Connection(); var dbTransaction = context.Database.RequireTransaction();
        // Range, role and organisation can change together, so the per-part checks below cannot see the combined
        // result; this baseline lets the final check compare the range the account really ends up with.
        var scopeSnapshot = await DataScopeCeiling.CaptureAsync(context, actor, [id], ct);
        // 资料与范围在同一事务提交：范围校验失败时资料保持原样，不会只生效一半。
        if (request.Scopes is { Count: > 0 })
            ValidateScopeEntries(request.Scopes);
        if (departmentSpecified && departmentId is null || !departmentSpecified && user.DepartmentId is null) throw ApiException.BadRequest("请选择所属组织");
        var effectiveDepartmentId = departmentSpecified ? departmentId : user.DepartmentId;
        if (effectiveDepartmentId is not ulong department) throw ApiException.BadRequest("请选择所属组织");
        await DepartmentService.EnsureActiveAsync(context, department, ct);
        var oldRoleIds = await context.UserRoles.AsNoTracking().Where(x => x.UserId == id).Select(x => x.RoleId).Distinct().ToArrayAsync(ct);
        if (oldRoleIds.Length != 1) throw ApiException.BadRequest("启用的内部用户必须且只能绑定一个角色");
        var oldRoleId = oldRoleIds[0]; var oldRole = await FindRoleAsync(context, oldRoleId, ct);
        var oldDepartment = user.DepartmentId is ulong oldDepartmentId ? await FindDepartmentAsync(context, oldDepartmentId, ct) : null;
        var oldRealName = user.RealName; var oldEmail = user.Email; var oldDepartmentIdForAudit = user.DepartmentId;
        var oldNetworkScope = user.NetworkScope;
        var roleChanged = roleId != 0 && roleId != oldRoleId; var departmentChanged = departmentSpecified && departmentId != user.DepartmentId;
        // 分配角色与数据范围是授权操作，单独的 user:grant；改姓名、组织等资料只需 user:manage。
        // 把“仅内网”放开成任意网络同样是在扩大账号能力（也包括给自己放开），按授权操作处理；收紧仍只需 user:manage。
        var networkWidened = networkScope == AccountNetworkAccess.Any && oldNetworkScope == AccountNetworkAccess.InternalOnly;
        if (roleChanged || networkWidened || request.Scopes is { Count: > 0 } || request.PermissionOverrides is not null)
            await RequireGrantAsync(context, actor, ct);
        if (roleChanged)
        {
            await EnsureAdminRemovalSafeAsync(context, actor.Id, id, roleId, ct);
            await permissionCeiling.EnsureManageRoleAsync(connection, dbTransaction, actor, roleId, ct);
            await EnsureRoleAssignableAsync(context, roleId, ct);
        }
        else if (user.Status == AccountStatuses.Active) await EnsureRoleAssignableAsync(context, oldRoleId, ct);
        var leaderBaseline = departmentChanged ? await DepartmentService.LeaderViolationsAsync(context, ct) : null;
        context.Attach(user);
        if (request.RealName is not null) user.RealName = request.RealName.Trim();
        if (request.Email is not null) user.Email = request.Email.Trim();
        if (networkScope is not null) user.NetworkScope = networkScope;
        if (departmentSpecified) user.DepartmentId = departmentId;
        await context.SaveChangesAsync(ct);
        if (departmentChanged) await DepartmentService.EnsureLeaderRulesAsync(context, leaderBaseline!, ct);
        // Every save re-aligns the user's projects, so a section left stale by older data is fixed by saving the user.
        await SyncProjectSectionsAsync(context, id, ct);
        if (roleChanged)
        {
            await context.UserRoles.Where(x => x.UserId == id).ExecuteDeleteAsync(ct);
            context.UserRoles.Add(new UserRole { UserId = id, RoleId = roleId }); await context.SaveChangesAsync(ct);
        }
        if (request.Scopes is { Count: > 0 })
        {
            await EnsureAdminOemTransferScopeAsync(context, id, request.Scopes, ct);
            await ApplyUserScopeAssignmentAsync(context, actor, user, id, request.Scopes, ct);
        }
        var outsourceChanges = await ApplyOutsourceTypesAsync(context, actor, id, request.OutsourceImportTypeIds, request.OutsourceSendTypeIds, ct,
            request.ConfirmedLastImportTypeIds, request.ConfirmedLastSendTypeIds);
        var overrideChanges = request.PermissionOverrides is null ? []
            : await UserPermissionOverrides.ApplyAsync(context, permissionCeiling, actor, id, request.PermissionOverrides, ct);
        // Whatever changed the permissions, an account still responsible for projects must keep seeing them.
        if (roleChanged || overrideChanges.Length > 0) await EnsureResponsibleKeepsProjectViewAsync(context, id, ct);
        // A combined batch edit records the status change in the same USER_UPDATE audit.
        if (status is not null) await ApplyStatusAsync(context, actor, user, status, ct);
        await DataScopeCeiling.EnsureAsync(context, scopeSnapshot, [id], DomainsOf(request.Scopes), ct);
        var updated = await FindAsync(context, id, ct) ?? throw ApiException.NotFound(); var newRoleId = roleChanged ? roleId : oldRoleId;
        var newRole = await FindRoleAsync(context, newRoleId, ct);
        var newDepartment = updated.DepartmentId is ulong newDepartmentId ? await FindDepartmentAsync(context, newDepartmentId, ct) : null;
        var changes = AuditChange.OnlyChanged(
            new AuditChange("realName", "姓名", oldRealName, updated.RealName), new AuditChange("email", "邮箱", oldEmail, updated.Email),
            new AuditChange("networkScope", "登录网络", oldNetworkScope, updated.NetworkScope),
            new AuditChange("departmentId", "所属组织", DepartmentAuditJson(oldDepartment), DepartmentAuditJson(newDepartment)),
            new AuditChange("roleId", "角色", RoleAuditJson(oldRole), RoleAuditJson(newRole)),
            new AuditChange("status", "状态", user.Status, updated.Status));
        changes = [.. changes, .. outsourceChanges];
        if (overrideChanges.Length > 0)
            await audit.WriteAsync(connection, dbTransaction, actor.Id, "USER_PERMISSION_OVERRIDE", "user", id,
                new { updated.EmployeeNo, targetName = UserAuditName(updated), changes = overrideChanges }, null, ct);
        await audit.WriteAsync(connection, dbTransaction, actor.Id, "USER_UPDATE", "user", id, new
        {
            updated.EmployeeNo, changedFields = changes.Select(x => x.Field).ToArray(), oldDepartmentId = oldDepartmentIdForAudit,
            newDepartmentId = updated.DepartmentId, oldRoleId, newRoleId, oldDepartmentName = oldDepartment?.Name,
            newDepartmentName = newDepartment?.Name, oldRoleName = oldRole?.Name, newRoleName = newRole?.Name,
            targetName = UserAuditName(updated), changes
        }, null, ct);
        return updated;
    }

    public async Task<UserResponse> SetStatusAsync(CurrentUser actor, ulong id, string status, CancellationToken ct)
    {
        status = AdminValidation.Status(status);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await ManagementAsync(context, actor, UserStatusPermission, ct);
        if (id == actor.Id) throw ApiException.BadRequest("不能停用自己的账号");
        var user = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
        if (user.UserType != UserTypes.Internal) throw ApiException.BadRequest("供应商人员请在供应商模块维护");
        await EnsureManageUserAsync(context, actor, id, ct);
        if (user.Status == status) return await JsonAsync(context, user, ct);
        await SetUserStatusAsync(context, actor, user, status, ct);
        var result = await JsonAsync(context, await FindAsync(context, id, ct) ?? throw ApiException.NotFound(), ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task SetUserStatusAsync(YfDbContext context, CurrentUser actor, User user, string status, CancellationToken ct)
    {
        var id = user.Id;
        var connection = context.Database.Connection(); var dbTransaction = context.Database.RequireTransaction();
        await ApplyStatusAsync(context, actor, user, status, ct);
        await audit.WriteAsync(connection, dbTransaction, actor.Id, "USER_STATUS", "user", id, new
        {
            user.EmployeeNo, oldStatus = user.Status, newStatus = status, targetName = UserAuditName(user),
            changes = AuditChange.OnlyChanged(new AuditChange("status", "状态", user.Status, status))
        }, null, ct);
    }

    private static async Task ApplyStatusAsync(YfDbContext context, CurrentUser actor, User user, string status, CancellationToken ct)
    {
        var id = user.Id;
        if (status == AccountStatuses.Disabled) { await EnsureNoActiveProjectResponsibilityAsync(context, id, ct); await EnsureAdminRemovalSafeAsync(context, actor.Id, id, null, ct); }
        else
        {
            if (user.DepartmentId is not ulong departmentId) throw ApiException.BadRequest("请选择所属组织");
            await DepartmentService.EnsureActiveAsync(context, departmentId, ct);
            var roleIds = await context.UserRoles.AsNoTracking().Where(x => x.UserId == id).Select(x => x.RoleId).Distinct().ToArrayAsync(ct);
            if (roleIds.Length != 1) throw ApiException.BadRequest("启用的内部用户必须且只能绑定一个角色");
            await EnsureRoleAssignableAsync(context, roleIds[0], ct);
            // Single and batch enabling both end here, after any profile change of the same request.
            await DataScopeCeiling.EnsureCoversAccountAsync(context, actor, id, ct);
        }
        await context.Users.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status), ct);
        if (status == AccountStatuses.Disabled)
            await IdentityService.RevokeAllAsync(context.Database.Connection(), context.Database.RequireTransaction(), id, RefreshRevokeReasons.Admin, ct);
    }

    public async Task ResetPasswordAsync(CurrentUser actor, ulong id, string password, CancellationToken ct)
    {
        // Changing one's own password must prove the old one (self-service); a stolen access token must not skip that.
        if (id == actor.Id) throw ApiException.BadRequest("不能重置自己的密码，请在个人设置中修改密码");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await ManagementAuthorization.PrecheckAsync(context, actor, "user:reset_password", ct);
        // Only the fixed management reset password uses the initial-password policy.
        var hash = password == "123456"
            ? await PasswordService.HashInitialAsync(password, ct)
            : await PasswordService.HashAsync(password, ct);
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await ManagementAsync(context, actor, "user:reset_password", ct);
        var user = await LockUserAsync(context, id, ct) ?? throw ApiException.NotFound();
        if (user.UserType != UserTypes.Internal) throw ApiException.BadRequest("供应商人员请在供应商模块维护");
        var connection = context.Database.Connection(); var dbTransaction = context.Database.RequireTransaction();
        await permissionCeiling.EnsureManageUserAsync(connection, dbTransaction, actor, id, ct);
        await DataScopeCeiling.EnsureCoversAccountAsync(context, actor, id, ct);
        await context.Users.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.PasswordHash, hash)
            .SetProperty(x => x.MustChangePassword, true).SetProperty(x => x.FailedLoginAttempts, 0).SetProperty(x => x.LockedUntil, (DateTime?)null), ct);
        await IdentityService.RevokeAllAsync(connection, dbTransaction, id, RefreshRevokeReasons.Admin, ct);
        await audit.WriteAsync(connection, dbTransaction, actor.Id, "USER_RESET_PASSWORD", "user", id, new
        {
            user.EmployeeNo, sessionsRevoked = true, mustChangePassword = true, passwordChanged = true, targetName = UserAuditName(user),
            changes = AuditChange.OnlyChanged(new AuditChange("passwordChanged", "密码已重置", false, true))
        }, null, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task AssignRoleAsync(CurrentUser actor, ulong id, IReadOnlyList<ulong> roles, CancellationToken ct)
    {
        var roleId = AdminValidation.OneRole(null, roles, true);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await ManagementAsync(context, actor, "user:manage", ct);
        await RequireGrantAsync(context, actor, ct);
        var user = await FindAsync(context, id, ct) ?? throw ApiException.NotFound();
        if (user.UserType != UserTypes.Internal) throw ApiException.BadRequest("供应商人员角色固定，不可调整");
        var connection = context.Database.Connection(); var dbTransaction = context.Database.RequireTransaction();
        await permissionCeiling.EnsureManageUserAsync(connection, dbTransaction, actor, id, ct);
        await permissionCeiling.EnsureManageRoleAsync(connection, dbTransaction, actor, roleId, ct);
        var scopeSnapshot = await DataScopeCeiling.CaptureAsync(context, actor, [id], ct);
        await EnsureAdminRemovalSafeAsync(context, actor.Id, id, roleId, ct); await EnsureRoleAssignableAsync(context, roleId, ct);
        var old = await context.UserRoles.AsNoTracking().Where(x => x.UserId == id).Select(x => (ulong?)x.RoleId).SingleOrDefaultAsync(ct);
        var oldRole = old.HasValue ? await FindRoleAsync(context, old.Value, ct) : null;
        var newRole = await FindRoleAsync(context, roleId, ct) ?? throw ApiException.BadRequest($"角色不存在: {roleId}");
        await context.UserRoles.Where(x => x.UserId == id).ExecuteDeleteAsync(ct);
        context.UserRoles.Add(new UserRole { UserId = id, RoleId = roleId }); await context.SaveChangesAsync(ct);
        await EnsureResponsibleKeepsProjectViewAsync(context, id, ct);
        await DataScopeCeiling.EnsureAsync(context, scopeSnapshot, [id], [], ct);
        await audit.WriteAsync(connection, dbTransaction, actor.Id, "USER_ASSIGN_ROLE", "user", id, new
        {
            user.EmployeeNo, oldRoleId = old, newRoleId = roleId, oldRoleName = oldRole?.Name, newRoleName = newRole.Name,
            targetName = UserAuditName(user), changes = AuditChange.OnlyChanged(new AuditChange("roleId", "角色", RoleAuditJson(oldRole), RoleAuditJson(newRole)))
        }, null, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task DeleteAsync(CurrentUser actor, ulong id, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        var connection = context.Database.Connection(); var dbTransaction = context.Database.RequireTransaction();
        await ManagementAuthorization.RequireAsync(context, actor, "user:manage", ct);
        await AccessService.RequirePermissionAsync(connection, dbTransaction, actor, "user:delete", ct);
        var user = await LockUserAsync(context, id, ct) ?? throw ApiException.NotFound();
        if (id == actor.Id) throw ApiException.BadRequest("不能删除自己的账号");
        if (user.UserType != UserTypes.Internal) throw ApiException.BadRequest("供应商人员请在供应商模块删除");
        if (user.EmployeeNo == AdminBuiltIns.BootstrapAdministratorEmployeeNo) throw ApiException.BadRequest("系统管理员账号不可删除");
        await permissionCeiling.EnsureManageUserAsync(connection, dbTransaction, actor, id, ct);
        await EnsureAdminRemovalSafeAsync(context, actor.Id, id, null, ct); await EnsureNoHistoryAsync(context, id, ct);
        await audit.WriteAsync(connection, dbTransaction, actor.Id, "USER_DELETE", "user", id,
            new { user.EmployeeNo, user.RealName, targetName = UserAuditName(user), changes = Array.Empty<AuditChange>() }, null, ct);
        await RemoveAsync(context, id, ct); await transaction.CommitAsync(ct);
    }

    internal static async Task EnsureNoHistoryAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        if (await context.Departments.AnyAsync(x => x.LeaderAccountId == id, ct))
            throw ApiException.BadRequest("该账号仍是组织主管，请先清除或转交主管后再删除");
        if (await context.Announcements.AnyAsync(x => x.CreatedBy == id || x.PublisherId == id || x.WithdrawnBy == id, ct)
            || await context.AnnouncementReads.AnyAsync(x => x.Realm == IdentityRealms.Internal && x.AccountId == id, ct))
            throw ApiException.BadRequest("该账号已有公告或阅读记录，请停用账号以保留历史。");
        if (await context.Projects.AnyAsync(x => x.ResponsibleUserId == id, ct))
            throw ApiException.BadRequest("该账号仍是项目负责人，请先结束相关项目");
        if (await context.Projects.AnyAsync(x => x.CreatedBy == id, ct) || await context.ProjectStatusLogs.AnyAsync(x => x.OperatorId == id, ct))
            throw ApiException.BadRequest("该账号仍被项目创建记录或状态历史引用，请停用账号并保留历史记录");
        var hasHistory = await context.Files.AnyAsync(x => x.UploaderId == id, ct)
            || await context.Messages.AnyAsync(x => x.SenderId == id || x.DeletedBy == id, ct)
            || await context.UploadSessions.AnyAsync(x => x.UploaderId == id, ct)
            || await context.MessageReads.AnyAsync(x => x.UserId == id, ct)
            || await context.CollaborationReads.AnyAsync(x => x.UserId == id, ct)
            || await context.Suppliers.AnyAsync(x => x.CreatedBy == id, ct)
            || await context.Users.AnyAsync(x => x.CreatedBy == id, ct)
            // Mail delivery records and audit logs are logs, not business references: they keep their own
            // recipient-address / employee-number snapshots and have no foreign key to users, so they never
            // block deletion (RemoveAsync cancels undelivered mail instead).
            || await context.ProjectActivities.AnyAsync(x => x.ActorId == id, ct)
            || await context.ProjectCopies.AnyAsync(x => x.CopiedBy == id, ct)
            || await context.ProjectCopyJobs.AnyAsync(x => x.RequestedBy == id, ct)
            || await context.OemCompanies.AnyAsync(x => x.CreatedBy == id, ct)
            || await context.OemAccounts.AnyAsync(x => x.CreatedBy == id, ct)
            || await context.OemRetentionTemplates.AnyAsync(x => x.CreatedBy == id, ct)
            || await context.OemTransfers.AnyAsync(x => x.InternalSenderUserId == id
                || x.ClosedByRealm == "internal" && x.ClosedById == id, ct)
            || await context.OemTransferFiles.AnyAsync(x => x.UploadedByInternalUserId == id
                || x.FirstRecipientRealm == "internal" && x.FirstRecipientId == id, ct)
            || await context.OemFlowTemplates.AnyAsync(x => x.CreatedBy == id, ct)
            || await context.OemFlowTemplateNodeUsers.AnyAsync(x => x.UserId == id, ct)
            || await context.OemFlowInstances.AnyAsync(x => x.InitiatorUserId == id, ct)
            || await context.OemFlowTasks.AnyAsync(x => x.ApproverUserId == id || x.ReassignedBy == id, ct)
            || await context.OemUploadSessions.AnyAsync(x => x.UploaderRealm == "internal" && x.UploaderId == id, ct)
            || await context.OemDownloadSessions.AnyAsync(x => x.ActorRealm == "internal" && x.ActorId == id, ct)
            // Outsourcing and backup records keep only the account id (no name snapshot, no foreign key): deleting the account
            // would leave the change history and mail records without a name.
            || await context.OutsourceItems.AnyAsync(x => x.CreatedBy == id || x.ModifiedBy == id, ct)
            || await context.OutsourceItemChanges.AnyAsync(x => x.ActorUserId == id, ct)
            || await context.OutsourceMailBatches.AnyAsync(x => x.CreatedBy == id, ct)
            || await context.OutsourceMails.AnyAsync(x => x.CreatedBy == id, ct)
            || await context.OutsourceVendorContactSheets.AnyAsync(x => x.UpdatedBy == id, ct)
            || await context.OutsourceVendorContactRows.AnyAsync(x => x.UpdatedBy == id, ct)
            || await context.DatabaseBackupRuns.AnyAsync(x => x.RequestedBy == id, ct);
        if (hasHistory) throw ApiException.BadRequest("该账号仍有业务或历史记录，请停用账号，不要删除");
    }

    internal static async Task RemoveAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        // Delivery history stays; mail not yet sent to (or anchored on) the deleted account is cancelled.
        await context.EmailOutbox.Where(mail => (mail.RecipientUserId == id
                    || (mail.RecipientRealm == IdentityRealms.Internal && mail.RecipientAccountId == id))
                && (mail.Status == MailStatuses.Pending || mail.Status == MailStatuses.Sending))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(mail => mail.Status, MailStatuses.Cancelled)
                .SetProperty(mail => mail.NextAttemptAt, (DateTime?)null)
                .SetProperty(mail => mail.LastError, "账号已删除，邮件已取消"), ct);
        await context.UserRoles.Where(x => x.UserId == id).ExecuteDeleteAsync(ct);
        await context.RefreshTokens.Where(x => x.UserId == id).ExecuteDeleteAsync(ct);
        await context.Users.Where(x => x.Id == id).ExecuteDeleteAsync(ct);
    }

    internal static async Task EnsureNoActiveProjectResponsibilityAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        var count = await context.Projects.LongCountAsync(x => x.ResponsibleUserId == id && x.Status == "IN_PROGRESS", ct);
        if (count > 0) throw ApiException.BadRequest($"该用户仍负责 {count} 个未结束项目，请先结束相关项目");
    }

    /// <summary>
    /// A project's section follows its responsible user (项目负责人转交与数据字典权限 2026-09-23: the section decides
    /// who sees the project). When the user moves, every project they are responsible for takes their new effective
    /// section, or none when they are no longer in an active section.
    /// </summary>
    private static async Task SyncProjectSectionsAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        var section = await Projects.ProjectService.ResolveActorSectionAsync(context, id, ct);
        await context.Projects.Where(x => x.ResponsibleUserId == id && x.SectionId != section)
            .ExecuteUpdateAsync(x => x.SetProperty(project => project.SectionId, section), ct);
    }


    private static async Task ManagementAsync(YfDbContext context, CurrentUser actor, string permission, CancellationToken ct)
    {
        var connection = context.Database.Connection(); var transaction = context.Database.RequireTransaction();
        await ManagementAuthorization.RequireAsync(context, actor, permission, ct);
    }

    private static Task<User?> FindAsync(YfDbContext context, ulong id, CancellationToken ct) => context.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
    private static Task<User?> LockUserAsync(YfDbContext context, ulong id, CancellationToken ct) =>
        context.Users.FromSqlInterpolated($"SELECT * FROM users WHERE id={id} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(ct);
    private static Task<Role?> FindRoleAsync(YfDbContext context, ulong id, CancellationToken ct) => context.Roles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
    private static Task<Department?> FindDepartmentAsync(YfDbContext context, ulong id, CancellationToken ct) => context.Departments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
    private static object? RoleAuditJson(Role? role) => role is null ? null : new { role.Id, role.Name };
    private static object? DepartmentAuditJson(Department? department) => department is null ? null : new { department.Id, department.Name };
    private static string UserAuditName(User user) => $"{user.RealName}（{user.EmployeeNo}）";

    private static async Task EnsureRoleAssignableAsync(YfDbContext context, ulong roleId, CancellationToken ct)
    {
        var role = await FindRoleAsync(context, roleId, ct) ?? throw ApiException.BadRequest($"角色不存在: {roleId}");
        if (role.Status != AccountStatuses.Active) throw ApiException.BadRequest("不能绑定已停用的角色");
        if (role.IsBuiltIn && role.Name == AdminBuiltIns.SupplierRoleName) throw ApiException.BadRequest("供应商角色只能由供应商账号使用");
    }

    private static async Task EnsureAdminRemovalSafeAsync(YfDbContext context, ulong actorId, ulong targetId, ulong? newRoleId, CancellationToken ct)
    {
        var adminRole = await context.Roles.AsNoTracking().Where(x => x.IsBuiltIn && x.Name == BuiltInRoleNames.SystemAdministrator).Select(x => (ulong?)x.Id).SingleOrDefaultAsync(ct);
        if (!adminRole.HasValue || newRoleId == adminRole) return;
        var targetStatus = await context.Users.AsNoTracking().Where(x => x.Id == targetId)
            .Join(context.UserRoles.Where(x => x.RoleId == adminRole.Value), x => x.Id, x => x.UserId, (x, _) => x.Status).SingleOrDefaultAsync(ct);
        if (targetStatus is null) return;
        if (actorId == targetId) throw ApiException.BadRequest("不能移除自己的系统管理员角色");
        var active = await context.Users.AsNoTracking().Where(x => x.Status == AccountStatuses.Active)
            .Join(context.UserRoles.Where(x => x.RoleId == adminRole.Value), x => x.Id, x => x.UserId, (_, _) => true).CountAsync(ct);
        if (RequiresLastActiveAdminProtection(targetStatus, active)) throw ApiException.BadRequest("不能移除系统中最后一个启用管理员");
    }

    internal static bool RequiresLastActiveAdminProtection(string targetStatus, int activeAdminCount) => targetStatus == AccountStatuses.Active && activeAdminCount <= 1;

    private static async Task<UserResponse> JsonAsync(YfDbContext context, User user, CancellationToken ct) =>
        (await ToResponsesAsync(context, [user], ct))[0];

    /// <summary>Builds user responses with a fixed number of queries, however many users are listed.</summary>
    private static async Task<List<UserResponse>> ToResponsesAsync(YfDbContext context, IReadOnlyList<User> users, CancellationToken ct)
    {
        var userIds = users.Select(user => user.Id).ToArray();
        var roleRows = (await context.UserRoles.AsNoTracking().Where(x => Enumerable.Contains(userIds, x.UserId))
                .Join(context.Roles.AsNoTracking(), x => x.RoleId, x => x.Id, (userRole, role) => new { userRole.UserId, role.Id, role.Name })
                .OrderBy(x => x.Id).ToListAsync(ct));
        var rolesByUser = roleRows.ToLookup(x => x.UserId);
        var versions = await AuthorizationStamp.UsersAsync(context, users, roleRows.ToLookup(x => x.UserId, x => x.Id), ct);
        var departmentIds = users.Where(user => user.DepartmentId is not null).Select(user => user.DepartmentId!.Value).Distinct().ToArray();
        var departmentNames = departmentIds.Length == 0
            ? new Dictionary<ulong, string>()
            : await context.Departments.AsNoTracking().Where(x => Enumerable.Contains(departmentIds, x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        return users.Select(user =>
        {
            var roles = rolesByUser[user.Id].ToList();
            var firstRole = roles.FirstOrDefault();
            var departmentName = user.DepartmentId is ulong departmentId ? departmentNames.GetValueOrDefault(departmentId) : null;
            return new UserResponse(
                user.Id, user.EmployeeNo, user.RealName, user.Email, user.UserType, user.NetworkScope, user.SupplierId, user.DepartmentId, departmentName,
                user.Status, user.MustChangePassword, user.LastLoginAt, user.CreatedAt, firstRole?.Id, firstRole?.Name,
                roles.Select(x => x.Id).ToArray(), roles.Select(x => x.Name).ToArray(), versions[user.Id]);
        }).ToList();
    }

    private static void ValidateName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().EnumerateRunes().Count() > 32) throw ApiException.BadRequest("姓名需为 1~32 个字符");
    }
}
