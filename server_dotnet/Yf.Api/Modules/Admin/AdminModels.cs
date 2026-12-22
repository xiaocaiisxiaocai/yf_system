using System.Text.Json;
using System.Text.Json.Serialization;

using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Admin;

public sealed record StatusRequest([property: JsonRequired] string Status);
public sealed record PasswordRequest([property: JsonRequired] string NewPassword);
public sealed record DepartmentUpsert([property: JsonRequired] string Name, ulong? ParentId, int? SortNo);
public sealed record RoleUpsert([property: JsonRequired] string Name, string? Description, string? ExpectedVersion = null);
public sealed record PermissionAssign([property: JsonRequired] IReadOnlyList<ulong> PermissionIds);
public sealed record RoleAssign([property: JsonRequired] IReadOnlyList<ulong> RoleIds);
/// <param name="Scope">SELF / ORG / ALL; null clears an explicit setting so the role default applies. The member is
/// required so a client that forgets it cannot clear an override by accident.</param>
public sealed record DataScopeEntry([property: JsonRequired] string Domain, [property: JsonRequired] string? Scope,
    // Only for 指定组织 (ORGS): the chosen organisations; their subordinates are included.
    IReadOnlyList<ulong>? OrgIds = null);
public sealed record DataScopeAssign([property: JsonRequired] IReadOnlyList<DataScopeEntry> Scopes);
public sealed record DataScopeResponse(
    string Domain,
    string DomainLabel,
    string? LocalScope,
    string EffectiveScope,
    string EffectiveScopeLabel,
    IReadOnlyList<ulong> LocalOrgIds,
    // Where the effective range comes from, for accounts: 个人指定, 角色默认, 主管默认, 公告权限默认, 系统管理员 or 系统默认.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null);
/// <summary>Atomic role authorization write: a null member leaves that part untouched.</summary>
public sealed record RoleAuthorizationUpdate(
    IReadOnlyList<ulong>? PermissionIds = null,
    IReadOnlyList<DataScopeEntry>? Scopes = null,
    string? ExpectedAuthorizationVersion = null);
public sealed record RoleAuthorizationResponse(RoleResponse Role, IReadOnlyList<DataScopeResponse> Scopes);
public sealed record UserCreate(
    [property: JsonRequired] string EmployeeNo,
    [property: JsonRequired] string Password,
    [property: JsonRequired] string RealName,
    [property: JsonRequired] string Email,
    ulong? DepartmentId,
    ulong? RoleId,
    IReadOnlyList<ulong>? RoleIds,
    IReadOnlyList<DataScopeEntry>? Scopes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NetworkScope = null,
    IReadOnlyList<ulong>? OutsourceImportTypeIds = null,
    IReadOnlyList<ulong>? OutsourceSendTypeIds = null,
    string? ExpectedScopeVersion = null);
public sealed record UserUpdate(
    string? RealName = null,
    string? Email = null,
    JsonElement DepartmentId = default,
    ulong? RoleId = null,
    IReadOnlyList<ulong>? RoleIds = null,
    IReadOnlyList<DataScopeEntry>? Scopes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NetworkScope = null,
    IReadOnlyList<ulong>? OutsourceImportTypeIds = null,
    IReadOnlyList<ulong>? OutsourceSendTypeIds = null,
    // null leaves the personal overrides untouched; an empty list clears them.
    IReadOnlyList<PermissionOverride>? PermissionOverrides = null,
    string? ExpectedAuthorizationVersion = null,
    IReadOnlyList<ulong>? ConfirmedLastImportTypeIds = null,
    IReadOnlyList<ulong>? ConfirmedLastSendTypeIds = null,
    string? ExpectedScopeVersion = null);
public sealed record PermissionOverride([property: JsonRequired] ulong PermissionId, [property: JsonRequired] string Effect);
public sealed record UserAccessPermission(ulong Id, string Code, string Name, string Type, ulong? ParentId,
    bool FromRole, string? Override, bool Effective);
public sealed record UserAccessResponse(bool IsSystemAdmin, IReadOnlyList<string> RoleNames, IReadOnlyList<UserAccessPermission> Permissions);
public sealed record UserBatchUpdate(
    [property: JsonRequired] ulong[] UserIds,
    ulong? RoleId = null,
    ulong? DepartmentId = null,
    string? NetworkScope = null,
    string? Status = null);
public sealed record UserBatchFailure(ulong Id, string? EmployeeNo, string Message);
public sealed record UserBatchResponse(ulong[] Succeeded, UserBatchFailure[] Failed);
public sealed record SupplierUpsert([property: JsonRequired] string Name, string? Remark, string? ExpectedVersion = null);
public sealed record SupplierAccountCreate(
    [property: JsonRequired] string EmployeeNo,
    [property: JsonRequired] string Password,
    ulong? RoleId = null);
public sealed record SupplierContactUpsert([property: JsonRequired] string Name, [property: JsonRequired] string Email, int? SortNo = null,
    string? ExpectedVersion = null);
public sealed record SupplierContactImportRow(int RowNumber, [property: JsonRequired] string Name, [property: JsonRequired] string Email, int? SortNo = null);
public sealed record SupplierContactImportRequest([property: JsonRequired] SupplierContactImportRow[] Rows);
public sealed record DepartmentLeaderRequest(ulong? LeaderUserId, string? ExpectedOrganizationVersion = null);

public sealed record InternalUserImportRow(
    int RowNumber,
    [property: JsonRequired] string EmployeeNo,
    [property: JsonRequired] string RealName,
    [property: JsonRequired] string Email,
    [property: JsonRequired] ulong DepartmentId,
    [property: JsonRequired] ulong RoleId,
    [property: JsonRequired] string InitialPassword);
public sealed record InternalUserImportRequest([property: JsonRequired] InternalUserImportRow[] Rows);

public sealed record SupplierAccountImportRow(
    int RowNumber,
    [property: JsonRequired] string EmployeeNo,
    ulong? RoleId,
    [property: JsonRequired] string InitialPassword);
public sealed record SupplierAccountImportRequest([property: JsonRequired] SupplierAccountImportRow[] Rows);

public sealed record AdminImportRowResult(int RowNumber, string Key, string Status, string? Message);
public sealed record AdminImportResponse(int Created, int Skipped, int Failed, IReadOnlyList<AdminImportRowResult> Rows);

internal sealed class AdminUserRow
{
    public ulong Id { get; init; }
    public string EmployeeNo { get; init; } = "";
    public string PasswordHash { get; init; } = "";
    public string RealName { get; init; } = "";
    public string Email { get; init; } = "";
    public string UserType { get; init; } = "";
    public ulong? SupplierId { get; init; }
    public ulong? DepartmentId { get; init; }
    public string Status { get; init; } = "";
    public bool MustChangePassword { get; init; }
    public DateTime? LastLoginAt { get; init; }
    public DateTime CreatedAt { get; init; }
    public ulong? RoleId { get; init; }
    public string? RoleName { get; init; }
}

internal sealed class RoleRow { public ulong Id { get; init; } public string Name { get; init; } = ""; public string? Description { get; init; } public bool IsBuiltIn { get; init; } public string Status { get; init; } = ""; public DateTime CreatedAt { get; init; } }
internal sealed class DeptRow { public ulong Id { get; init; } public string Name { get; init; } = ""; public ulong? ParentId { get; init; } public string Kind { get; init; } = ""; public int SortNo { get; init; } public string Status { get; init; } = ""; }
internal sealed class SupplierRow { public ulong Id { get; init; } public string Name { get; init; } = ""; public string? Remark { get; init; } public string Status { get; init; } = ""; public DateTime CreatedAt { get; init; } }

internal static class AdminValidation
{
    public static string Status(string? value) => value is AccountStatuses.Active or AccountStatuses.Disabled
        ? value : throw ApiException.BadRequest("非法状态");
    public static void EmployeeNo(string? value)
    {
        var v = value?.Trim() ?? "";
        if (!AccountNameRule.IsValid(v)) throw Yf.Api.Infrastructure.ApiException.BadRequest(AccountNameRule.Message);
    }
    public static void Email(string? value)
    {
        var v = value?.Trim() ?? "";
        if (v.EnumerateRunes().Count() > 128 || !System.Net.Mail.MailAddress.TryCreate(v, out _)) throw Yf.Api.Infrastructure.ApiException.BadRequest("邮箱格式不正确或超过 128 字符");
    }
    /// <summary>Internal accounts may have no email address; they then receive no mail notifications.</summary>
    public static void OptionalEmail(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) Email(value);
    }
    public static ulong OneRole(ulong? roleId, IReadOnlyList<ulong>? roleIds, bool required)
    {
        var legacy = roleIds?.Distinct().ToArray();
        if (legacy is { Length: not 1 }) throw Yf.Api.Infrastructure.ApiException.BadRequest("启用的内部用户必须且只能绑定一个角色");
        if (roleId == 0 || legacy is { Length: 1 } && legacy[0] == 0) throw Yf.Api.Infrastructure.ApiException.BadRequest("角色不存在: 0");
        if (roleId.HasValue && legacy is { Length: 1 } && legacy[0] != roleId) throw Yf.Api.Infrastructure.ApiException.BadRequest("roleId 与 roleIds 不一致");
        return roleId ?? legacy?.SingleOrDefault() ?? (required ? throw Yf.Api.Infrastructure.ApiException.BadRequest("请选择角色") : 0UL);
    }
}

public sealed record DepartmentResponse(ulong Id, string Name, ulong? ParentId, string Kind, int SortNo, string Status);

public sealed record DepartmentLeaderBrief(ulong Id, string EmployeeNo, string RealName, bool Active);

public sealed record DepartmentLeaderOption(
    ulong Id, string EmployeeNo, string RealName, string? DepartmentName);

public sealed record DepartmentTreeNode(
    ulong Id,
    string Name,
    ulong? ParentId,
    string Kind,
    int SortNo,
    string Status,
    DepartmentLeaderBrief? Leader,
    IReadOnlyList<DepartmentTreeNode> Children,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OrganizationVersion = null);

public sealed record DepartmentLeaderResponse(
    ulong Id, string Name, string Kind, DepartmentLeaderBrief? Leader, string? OrganizationVersion = null);

public sealed record PermissionResponse(
    ulong Id, string Code, string Name, string Type, ulong? ParentId, int SortNo, bool Grantable, bool SupplierAssignable);

public sealed record RoleResponse(
    ulong Id,
    string Name,
    string? Description,
    bool IsBuiltIn,
    string Status,
    IReadOnlyList<ulong> PermissionIds,
    ulong AssignedUserCount,
    bool CanManage,
    bool SupplierRestricted,
    // 系统管理员：固定拥有全部权限，角色页只能查看。
    bool PermissionsFixed,
    DateTime CreatedAt,
    string AuthorizationVersion,
    IReadOnlyList<RoleOverrideCount> MemberOverrides,
    // 只对应名称与说明；权限和数据范围另看 AuthorizationVersion。
    string Version);

public sealed record RoleOverrideCount(ulong PermissionId, int Grants, int Denials);

public sealed record RoleOption(ulong Id, string Name);

public sealed record UserResponse(
    ulong Id,
    string EmployeeNo,
    string RealName,
    string Email,
    string UserType,
    string NetworkScope,
    ulong? SupplierId,
    ulong? DepartmentId,
    string? DepartmentName,
    string Status,
    bool MustChangePassword,
    DateTime? LastLoginAt,
    DateTime CreatedAt,
    ulong? RoleId,
    string? RoleName,
    IReadOnlyList<ulong> RoleIds,
    IReadOnlyList<string> RoleNames,
    string AuthorizationVersion);

public sealed record SupplierResponse(ulong Id, string Name, string? Remark, string Status, DateTime CreatedAt, string Version);

public sealed record SupplierContactResponse(ulong Id, ulong SupplierId, string Name, string Email, string Status, int SortNo, DateTime CreatedAt, string Version);

public sealed record SupplierAccountResponse(
    ulong Id,
    string EmployeeNo,
    ulong? SupplierId,
    string Status,
    DateTime? LastLoginAt,
    DateTime CreatedAt,
    ulong? RoleId,
    string? RoleName);
