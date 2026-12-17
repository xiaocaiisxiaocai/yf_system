using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Admin;

public static class AdminModule
{
    public static IServiceCollection AddAdminModule(this IServiceCollection services) => services
        .AddSingleton<DepartmentService>()
        .AddSingleton<UserService>()
        .AddSingleton<AdminImportService>()
        .AddSingleton<RoleService>()
        .AddSingleton<SupplierService>()
        .AddSingleton<SupplierContactService>();

    public static IEndpointRouteBuilder MapAdminModule(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/departments", (HttpContext c, DepartmentService s, CancellationToken ct) => s.ListAsync(AccessService.GetCurrent(c), ct));
        endpoints.MapGet("/api/v1/permissions", (HttpContext c, RoleService s, CancellationToken ct) => s.PermissionsAsync(AccessService.GetCurrent(c), ct));
        var admin = endpoints.MapGroup("/api/v1/admin");

        static Task<PageResponse<UserResponse>> Users(HttpContext c, UserService s, bool forExport, CancellationToken ct)
        {
            var p = QueryValues.Page(c.Request);
            var dept = QueryValues.OptionalUInt64(c.Request, "departmentId");
            return s.ListAsync(AccessService.GetCurrent(c), p.Page, p.Size, p.Offset,
                c.Request.Query["keyword"], dept, c.Request.Query["status"], ct, forExport);
        }
        admin.MapGet("/users", (HttpContext c, UserService s, CancellationToken ct) => Users(c, s, false, ct));
        admin.MapGet("/users/export", (HttpContext c, UserService s, CancellationToken ct) => Users(c, s, true, ct));
        admin.MapGet("/user-role-options", (HttpContext c, UserService s, CancellationToken ct) => s.RoleOptionsAsync(AccessService.GetCurrent(c), c.Request.Query["keyword"], ct));
        admin.MapPost("/users", (UserCreate r, HttpContext c, UserService s, CancellationToken ct) => s.CreateAsync(AccessService.GetCurrent(c), r, ct));
        admin.MapPost("/users/import", (InternalUserImportRequest r, HttpContext c, AdminImportService s, CancellationToken ct) =>
            s.ImportInternalUsersAsync(AccessService.GetCurrent(c), r, ct)).Produces<AdminImportResponse>();
        admin.MapPut("/users/batch", (UserBatchUpdate r, HttpContext c, UserService s, CancellationToken ct) =>
            s.BatchUpdateAsync(AccessService.GetCurrent(c), r, ct));
        admin.MapPut("/users/{id:long}", (ulong id, UserUpdate r, HttpContext c, UserService s, CancellationToken ct) => s.UpdateAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapPut("/users/{id:long}/status", (ulong id, StatusRequest r, HttpContext c, UserService s, CancellationToken ct) => s.SetStatusAsync(AccessService.GetCurrent(c), id, r.Status, ct));
        admin.MapPut("/users/{id:long}/password", async (ulong id, PasswordRequest r, HttpContext c, UserService s, CancellationToken ct) => { await s.ResetPasswordAsync(AccessService.GetCurrent(c), id, r.NewPassword, ct); return EmptyResponse.Instance; });
        admin.MapPut("/users/{id:long}/roles", async (ulong id, RoleAssign r, HttpContext c, UserService s, CancellationToken ct) => { await s.AssignRoleAsync(AccessService.GetCurrent(c), id, r.RoleIds, ct); return EmptyResponse.Instance; });
        admin.MapGet("/users/{id:long}/outsource-types", (ulong id, HttpContext c, UserService s, CancellationToken ct) => s.GetOutsourceTypesAsync(AccessService.GetCurrent(c), id, ct));
        admin.MapGet("/users/{id:long}/access", (ulong id, HttpContext c, UserService s, CancellationToken ct) => s.GetAccessAsync(AccessService.GetCurrent(c), id, ct, QueryValues.OptionalUInt64(c.Request, "roleId")));
        admin.MapGet("/users/{id:long}/data-scopes", (ulong id, HttpContext c, UserService s, CancellationToken ct) => s.GetDataScopesAsync(AccessService.GetCurrent(c), id, ct));
        admin.MapPost("/users/scope-preview", (UserScopePreviewRequest r, HttpContext c, UserService s, CancellationToken ct) =>
            s.PreviewScopesAsync(AccessService.GetCurrent(c), r, ct));
        admin.MapPut("/users/{id:long}/data-scopes", (ulong id, DataScopeAssign r, HttpContext c, UserService s, CancellationToken ct) => s.SetDataScopesAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapDelete("/users/{id:long}", async (ulong id, HttpContext c, UserService s, CancellationToken ct) => { await s.DeleteAsync(AccessService.GetCurrent(c), id, ct); return EmptyResponse.Instance; });

        admin.MapPost("/departments", (DepartmentUpsert r, HttpContext c, DepartmentService s, CancellationToken ct) => s.CreateAsync(AccessService.GetCurrent(c), r, ct));
        admin.MapGet("/department-leader-options", (HttpContext c, DepartmentService s, CancellationToken ct) => s.LeaderOptionsAsync(AccessService.GetCurrent(c), c.Request.Query["keyword"], c.Request.Query["departmentId"], ct));
        admin.MapPut("/departments/{id:long}", (ulong id, DepartmentUpsert r, HttpContext c, DepartmentService s, CancellationToken ct) => s.UpdateAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapPut("/departments/{id:long}/leader", (ulong id, DepartmentLeaderRequest r, HttpContext c, DepartmentService s, CancellationToken ct) => s.SetLeaderAsync(AccessService.GetCurrent(c), id, r.LeaderUserId, ct, r.ExpectedOrganizationVersion));
        admin.MapPut("/departments/{id:long}/status", (ulong id, StatusRequest r, HttpContext c, DepartmentService s, CancellationToken ct) => s.SetStatusAsync(AccessService.GetCurrent(c), id, r.Status, ct));
        admin.MapDelete("/departments/{id:long}", async (ulong id, HttpContext c, DepartmentService s, CancellationToken ct) => { await s.DeleteAsync(AccessService.GetCurrent(c), id, ct); return EmptyResponse.Instance; });

        admin.MapGet("/roles", (HttpContext c, RoleService s, CancellationToken ct) => { var p = QueryValues.Page(c.Request); return s.ListAsync(AccessService.GetCurrent(c), p.Page, p.Size, p.Offset, ct); });
        admin.MapPost("/roles", (RoleUpsert r, HttpContext c, RoleService s, CancellationToken ct) => s.CreateAsync(AccessService.GetCurrent(c), r, ct));
        admin.MapPut("/roles/{id:long}", (ulong id, RoleUpsert r, HttpContext c, RoleService s, CancellationToken ct) => s.UpdateAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapPut("/roles/{id:long}/status", (ulong id, StatusRequest r, HttpContext c, RoleService s, CancellationToken ct) => s.SetStatusAsync(AccessService.GetCurrent(c), id, r.Status, ct));
        admin.MapPut("/roles/{id:long}/permissions", async (ulong id, PermissionAssign r, HttpContext c, RoleService s, CancellationToken ct) => { await s.AssignPermissionsAsync(AccessService.GetCurrent(c), id, r.PermissionIds, ct); return EmptyResponse.Instance; });
        admin.MapGet("/roles/{id:long}/data-scopes", (ulong id, HttpContext c, RoleService s, CancellationToken ct) => s.GetDataScopesAsync(AccessService.GetCurrent(c), id, ct));
        admin.MapPut("/roles/{id:long}/data-scopes", (ulong id, DataScopeAssign r, HttpContext c, RoleService s, CancellationToken ct) => s.SetDataScopesAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapPut("/roles/{id:long}/authorization", (ulong id, RoleAuthorizationUpdate r, HttpContext c, RoleService s, CancellationToken ct) => s.SetAuthorizationAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapDelete("/roles/{id:long}", async (ulong id, HttpContext c, RoleService s, CancellationToken ct) => { await s.DeleteAsync(AccessService.GetCurrent(c), id, ct); return EmptyResponse.Instance; });

        admin.MapGet("/suppliers", (HttpContext c, SupplierService s, CancellationToken ct) => { var p = QueryValues.Page(c.Request); return s.ListAsync(AccessService.GetCurrent(c), p.Page, p.Size, p.Offset, c.Request.Query["keyword"], c.Request.Query["status"], ct); });
        admin.MapPost("/suppliers", (SupplierUpsert r, HttpContext c, SupplierService s, CancellationToken ct) => s.CreateAsync(AccessService.GetCurrent(c), r, ct));
        admin.MapGet("/suppliers/{id:long}", (ulong id, HttpContext c, SupplierService s, CancellationToken ct) => s.DetailAsync(AccessService.GetCurrent(c), id, ct));
        admin.MapPut("/suppliers/{id:long}", (ulong id, SupplierUpsert r, HttpContext c, SupplierService s, CancellationToken ct) => s.UpdateAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapPut("/suppliers/{id:long}/status", (ulong id, StatusRequest r, HttpContext c, SupplierService s, CancellationToken ct) => s.SetStatusAsync(AccessService.GetCurrent(c), id, r.Status, ct));
        admin.MapDelete("/suppliers/{id:long}", async (ulong id, HttpContext c, SupplierService s, CancellationToken ct) => { await s.DeleteAsync(AccessService.GetCurrent(c), id, ct); return EmptyResponse.Instance; });
        admin.MapGet("/suppliers/{id:long}/accounts", (ulong id, HttpContext c, SupplierService s, CancellationToken ct) => s.AccountsAsync(AccessService.GetCurrent(c), id, ct));
        admin.MapGet("/suppliers/{id:long}/accounts/export", (ulong id, HttpContext c, SupplierService s, CancellationToken ct) => s.AccountsAsync(AccessService.GetCurrent(c), id, ct, forExport: true));
        admin.MapGet("/suppliers/{id:long}/contacts", (ulong id, HttpContext c, SupplierContactService s, CancellationToken ct) => s.ListAsync(AccessService.GetCurrent(c), id, ct));
        admin.MapGet("/suppliers/{id:long}/contacts/export", (ulong id, HttpContext c, SupplierContactService s, CancellationToken ct) => s.ListAsync(AccessService.GetCurrent(c), id, ct, forExport: true));
        admin.MapPost("/suppliers/{id:long}/contacts", (ulong id, SupplierContactUpsert r, HttpContext c, SupplierContactService s, CancellationToken ct) => s.CreateAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapPost("/suppliers/{id:long}/contacts/import", (ulong id, SupplierContactImportRequest r, HttpContext c, SupplierContactService s, CancellationToken ct) =>
            s.ImportAsync(AccessService.GetCurrent(c), id, r, ct)).Produces<AdminImportResponse>();
        admin.MapPut("/supplier-contacts/{id:long}", (ulong id, SupplierContactUpsert r, HttpContext c, SupplierContactService s, CancellationToken ct) => s.UpdateAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapPut("/supplier-contacts/{id:long}/status", (ulong id, StatusRequest r, HttpContext c, SupplierContactService s, CancellationToken ct) => s.SetStatusAsync(AccessService.GetCurrent(c), id, r.Status, ct));
        admin.MapGet("/supplier-role-options", (HttpContext c, SupplierService s, CancellationToken ct) => s.RoleOptionsAsync(AccessService.GetCurrent(c), c.Request.Query["keyword"], ct));
        admin.MapPost("/suppliers/{id:long}/accounts", (ulong id, SupplierAccountCreate r, HttpContext c, SupplierService s, CancellationToken ct) => s.CreateAccountAsync(AccessService.GetCurrent(c), id, r, ct));
        admin.MapPost("/suppliers/{id:long}/accounts/import", (ulong id, SupplierAccountImportRequest r, HttpContext c, AdminImportService s, CancellationToken ct) =>
            s.ImportSupplierAccountsAsync(AccessService.GetCurrent(c), id, r, ct)).Produces<AdminImportResponse>();
        admin.MapPut("/supplier-accounts/{id:long}/status", (ulong id, StatusRequest r, HttpContext c, SupplierService s, CancellationToken ct) => s.SetAccountStatusAsync(AccessService.GetCurrent(c), id, r.Status, ct));
        admin.MapPut("/supplier-accounts/{id:long}/password", async (ulong id, PasswordRequest r, HttpContext c, SupplierService s, CancellationToken ct) => { await s.ResetAccountPasswordAsync(AccessService.GetCurrent(c), id, r.NewPassword, ct); return EmptyResponse.Instance; });
        admin.MapDelete("/supplier-accounts/{id:long}", async (ulong id, HttpContext c, SupplierService s, CancellationToken ct) => { await s.DeleteAccountAsync(AccessService.GetCurrent(c), id, ct); return EmptyResponse.Instance; });
        return endpoints;
    }
}
