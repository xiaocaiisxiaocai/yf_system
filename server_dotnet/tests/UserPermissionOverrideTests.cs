using Dapper;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Tests;

/// <summary>个人授予与扣减, and the catalog migration keeping what every role could do.</summary>
public sealed class UserPermissionOverrideTests
{
    private const string BeforeCatalog = "20261211073059_AddOemCompanySortNo";
    private static readonly CurrentUser Admin = new(9900, "po_admin", "INTERNAL", null);
    private static readonly CurrentUser Lead = new(9901, "po_lead", "INTERNAL", null);
    private static readonly CurrentUser Member = new(9902, "po_member", "INTERNAL", null);

    [Fact(Timeout = 180_000)]
    public async Task GrantsAndDeniesChangeOneAccountOnlyWithinWhatTheGrantorHolds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("permission_overrides", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (90,'账号主管',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (91,'普通成员',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions
              WHERE code IN ('user:view','user:manage','user:grant','log:view','dict:manage');
            INSERT INTO role_permissions(role_id,permission_id) SELECT 91,id FROM permissions WHERE code IN ('dict:manage');
            INSERT INTO departments(id,name,parent_id,kind,sort_no,status,created_at,updated_at) VALUES(9890,'课',NULL,'SECTION',0,'ACTIVE',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,department_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9900,'po_admin','unused','管理员','a@example.invalid','INTERNAL',NULL,9890,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9901,'po_lead','unused','主管','l@example.invalid','INTERNAL',NULL,9890,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9902,'po_member','unused','成员','m@example.invalid','INTERNAL',NULL,9890,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9901,90),(9902,91);
            INSERT INTO user_roles(user_id,role_id) SELECT 9900,id FROM roles WHERE is_built_in=1 AND name='系统管理员';
            """, ct);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var users = new UserService(factory, new PermissionService(), new AuditService([]));
        // The test database pools one connection, so each read hands it back before the next service call.
        async Task<ulong> Id(string code)
        {
            await using var connection = await database.Database.OpenAsync(ct);
            return await connection.ExecuteScalarAsync<ulong>("SELECT id FROM permissions WHERE code=@code", new { code });
        }
        async Task<string[]> Codes(ulong userId)
        {
            await using var connection = await database.Database.OpenAsync(ct);
            return await AccessService.PermissionCodesAsync(connection, null, userId, ct);
        }
        async Task<int> Status(Func<Task> action) => (await Assert.ThrowsAsync<ApiException>(action)).Status;
        Task Set(CurrentUser actor, ulong target, params PermissionOverride[] items) =>
            users.UpdateAsync(actor, target, new(PermissionOverrides: items), ct);

        var log = await Id("log:view");
        var dictionary = await Id("dict:manage");
        var backup = await Id("backup:manage");
        await Set(Lead, Member.Id, new(log, "GRANT"), new(dictionary, "DENY"));
        Assert.Equal(["log:view"], await Codes(Member.Id));
        var access = await users.GetAccessAsync(Lead, Member.Id, ct);
        Assert.Equal((true, "DENY", false), access.Permissions.Where(x => x.Id == dictionary).Select(x => (x.FromRole, x.Override!, x.Effective)).Single());
        Assert.Equal((false, "GRANT", true), access.Permissions.Where(x => x.Id == log).Select(x => (x.FromRole, x.Override!, x.Effective)).Single());

        // A new role keeps the personal adjustments.
        await users.UpdateAsync(Admin, Member.Id, new(RoleId: 90), ct);
        Assert.Equal(["log:view", "user:grant", "user:manage", "user:view"], await Codes(Member.Id));

        // Nobody grants what they lack, adjusts themselves, or adjusts a system administrator.
        Assert.Equal(403, await Status(() => Set(Lead, Member.Id, new(log, "GRANT"), new(dictionary, "DENY"), new(backup, "GRANT"))));
        Assert.Equal(400, await Status(() => Set(Lead, Lead.Id, new PermissionOverride(log, "DENY"))));
        Assert.Equal(400, await Status(() => Set(Admin, Admin.Id, new PermissionOverride(log, "DENY"))));

        // A grant the lead does not hold also puts the account out of the lead's reach.
        await Set(Admin, Member.Id, new PermissionOverride(backup, "GRANT"));
        Assert.Equal(403, await Status(() => users.UpdateAsync(Lead, Member.Id, new(RealName: "改名"), ct)));

        // Clearing hands the account back to its role.
        await Set(Admin, Member.Id);
        Assert.Equal(["dict:manage", "log:view", "user:grant", "user:manage", "user:view"], await Codes(Member.Id));
    }

    [Fact(Timeout = 180_000)]
    public async Task ChosenOrganisationsResolveToThoseSubtreesAndStayWithinTheGrantorsRange()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("scope_orgs", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (90,'账号主管',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),(91,'普通成员',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code IN ('user:view','user:manage','user:grant');
            INSERT INTO departments(id,name,parent_id,kind,sort_no,status,created_at,updated_at) VALUES
              (9880,'甲部',NULL,'DEPARTMENT',0,'ACTIVE',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
              (9881,'甲一课',9880,'SECTION',0,'ACTIVE',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
              (9882,'乙部',NULL,'DEPARTMENT',0,'ACTIVE',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,department_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9900,'po_admin','unused','管理员','a@example.invalid','INTERNAL',NULL,9882,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9901,'po_lead','unused','主管','l@example.invalid','INTERNAL',NULL,9882,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9902,'po_member','unused','成员','m@example.invalid','INTERNAL',NULL,9882,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9901,90),(9902,91);
            INSERT INTO user_roles(user_id,role_id) SELECT 9900,id FROM roles WHERE is_built_in=1 AND name='系统管理员';
            """, ct);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var users = new UserService(factory, new PermissionService(), new AuditService([]));
        Task Set(CurrentUser actor, params ulong[] orgs) => users.UpdateAsync(actor, Member.Id,
            new(Scopes: [new("project", "ORGS", orgs)]), ct);

        await Set(Admin, 9880);
        await using (var context = await factory.CreateDbContextAsync(ct))
        {
            var range = await DataScopeService.ResolveAsync(context, Member.Id, DataScopeDomains.Project, ct);
            Assert.True(range.IsOrg);
            Assert.Equal([9880UL, 9881UL], range.OrgIds.Order().ToArray());
        }
        var described = (await users.GetDataScopesAsync(Admin, Member.Id, ct)).Single(x => x.Domain == "project");
        Assert.Equal(("ORGS", "指定组织"), (described.LocalScope!, described.EffectiveScopeLabel));
        Assert.Equal([9880UL], described.LocalOrgIds);
        Assert.Equal("个人指定", described.Source);

        // The lead only sees itself, so it cannot hand out another department; an empty list is refused.
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => Set(Lead, 9880))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiException>(() => Set(Admin))).Status);
    }

    [Fact(Timeout = 180_000)]
    public async Task AccountEditorNamesTheRealRangeSourceAndPreviewsAnotherRole()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("permission_preview", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (90,'账号主管',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),(91,'公告员',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code IN ('user:view','user:manage','user:grant','log:view');
            INSERT INTO role_permissions(role_id,permission_id) SELECT 91,id FROM permissions WHERE code IN ('announcement:publish');
            INSERT INTO departments(id,name,parent_id,kind,sort_no,status,created_at,updated_at) VALUES(9890,'课',NULL,'SECTION',0,'ACTIVE',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,department_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9901,'po_lead','unused','主管','l@example.invalid','INTERNAL',NULL,9890,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9902,'po_member','unused','成员','m@example.invalid','INTERNAL',NULL,9890,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9901,90),(9902,91);
            """, ct);
        var users = new UserService(EfTestSupport.DbContextFactory(database.Options), new PermissionService(), new AuditService([]));

        // 公告范围的默认扩大来自公告权限，这个账号并没有担任主管。
        var announcement = (await users.GetDataScopesAsync(Lead, Member.Id, ct)).Single(x => x.Domain == "announcement");
        Assert.Equal(("ORG", "公告权限默认"), (announcement.EffectiveScope, announcement.Source!));

        // 编辑框里换了角色但还没保存时，按所选角色预览，个人调整照样叠加，账号本身不变。
        await using (var connection = await database.Database.OpenAsync(ct))
            await connection.ExecuteAsync("""
                INSERT INTO user_permission_overrides(user_id,permission_id,effect)
                SELECT 9902,id,'DENY' FROM permissions WHERE code='log:view'
                """);
        var preview = await users.GetAccessAsync(Lead, Member.Id, ct, roleId: 90);
        Assert.Equal(["账号主管"], preview.RoleNames);
        Assert.Equal((true, "DENY", false), preview.Permissions.Where(x => x.Code == "log:view").Select(x => (x.FromRole, x.Override!, x.Effective)).Single());
        Assert.True(preview.Permissions.Single(x => x.Code == "user:manage").Effective);
        Assert.False(preview.Permissions.Single(x => x.Code == "announcement:publish").FromRole);
        Assert.True((await users.GetAccessAsync(Lead, Member.Id, ct)).Permissions.Single(x => x.Code == "announcement:publish").FromRole);
        // 只有能分配该角色的人才能预览它。
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => users.GetAccessAsync(Member, Lead.Id, ct, roleId: 91))).Status);
    }

    [Fact(Timeout = 180_000)]
    public async Task SystemAdministratorHoldsEveryPermissionAndItsRoleCannotBeEdited()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("admin_all_permissions", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        // 即使角色行里缺了某项（旧库手动取消过），系统管理员仍然拥有它。
        await database.ExecuteAsync("""
            DELETE rp FROM role_permissions rp JOIN roles r ON r.id=rp.role_id JOIN permissions p ON p.id=rp.permission_id
              WHERE r.is_built_in=1 AND r.name='系统管理员' AND p.code='backup:manage';
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,department_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9900,'po_admin','unused','管理员','a@example.invalid','INTERNAL',NULL,NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) SELECT 9900,id FROM roles WHERE is_built_in=1 AND name='系统管理员';
            """, ct);
        string[] every;
        ulong[] withoutBackup;
        ulong adminRoleId;
        await using (var connection = await database.Database.OpenAsync(ct))
        {
            every = (await connection.QueryAsync<string>("SELECT code FROM permissions WHERE type<>'MENU'"))
                .Order(StringComparer.Ordinal).ToArray();
            withoutBackup = (await connection.QueryAsync<ulong>(
                "SELECT id FROM permissions WHERE type<>'MENU' AND code<>'backup:manage'")).ToArray();
            adminRoleId = await connection.ExecuteScalarAsync<ulong>("SELECT id FROM roles WHERE is_built_in=1 AND name='系统管理员'");
            var held = await AccessService.PermissionCodesAsync(connection, null, Admin.Id, ct);
            Assert.Equal(every, held.Order(StringComparer.Ordinal).ToArray());
        }
        var roles = new RoleService(EfTestSupport.DbContextFactory(database.Options), new PermissionService(), new AuditService([]));
        var error = await Assert.ThrowsAsync<ApiException>(() => roles.AssignPermissionsAsync(Admin, adminRoleId, withoutBackup, ct));
        Assert.Equal(400, error.Status);
        var listed = (await roles.ListAsync(Admin, 1, 20, 0, ct)).List.Single(x => x.Id == adminRoleId);
        Assert.Equal(every.Length, listed.PermissionIds.Count);
        Assert.True(listed.PermissionsFixed);
    }

    [Fact(Timeout = 180_000)]
    public async Task CatalogMigrationGivesEverySplitCodeToExactlyTheHoldersOfItsSource()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("permission_catalog", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await using var context = await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(BeforeCatalog, ct);
        // Put the catalog back into its old shape, then grant one role each of the codes the migration touches.
        await database.ExecuteAsync("""
            DELETE FROM role_permissions WHERE permission_id IN (SELECT id FROM permissions WHERE code IN
              ('user:grant','user:import','mail:manage','oem:contact_manage','outsource:complete','outsource:sync','outsource:field_settings','outsource:ipms_settings','outsource:ipms_view'));
            DELETE FROM permissions WHERE code IN
              ('user:grant','user:import','mail:manage','oem:contact_manage','outsource:complete','outsource:sync','outsource:field_settings','outsource:ipms_settings','outsource:ipms_view');
            UPDATE permissions SET code='project:list', type='MENU' WHERE code='project:view';
            UPDATE permissions SET code='org:dept', type='MENU' WHERE code='dept:view';
            UPDATE permissions SET code='outsource:manage' WHERE code='outsource:fill';
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (95,'旧角色',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (96,'只有菜单',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 95,id FROM permissions WHERE code IN
              ('project:list','org:dept','org:user','user:manage','config:manage','oem:company_manage','outsource:manage','outsource:settings');
            INSERT INTO role_permissions(role_id,permission_id) SELECT 96,id FROM permissions WHERE code IN ('org:user','system:config','oem');
            """, ct);

        await migrator.MigrateAsync(cancellationToken: ct);

        // 个人授予与扣减也跟着拆：原来针对连接设置的个人调整，查看资料同样生效。
        await migrator.MigrateAsync("20261214014611_AddDataScopeOrgs", ct);
        await database.ExecuteAsync("""
            DELETE rp FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id WHERE p.code='outsource:ipms_view';
            DELETE FROM permissions WHERE code='outsource:ipms_view';
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,department_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9950,'po_override','unused','个人','o@example.invalid','INTERNAL',NULL,NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_permission_overrides(user_id,permission_id,effect)
              SELECT 9950,id,'DENY' FROM permissions WHERE code='outsource:ipms_settings';
            """, ct);
        await migrator.MigrateAsync(cancellationToken: ct);

        await using var connection = await database.Database.OpenAsync(ct);
        Assert.Equal("DENY", await connection.ExecuteScalarAsync<string>("""
            SELECT o.effect FROM user_permission_overrides o JOIN permissions p ON p.id=o.permission_id
            WHERE o.user_id=9950 AND p.code='outsource:ipms_view'
            """));
        async Task<string[]> Grants(int role) => (await connection.QueryAsync<string>(
            "SELECT p.code FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id WHERE rp.role_id=@role", new { role }))
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[]
        {
            "config:manage", "dept:view", "mail:manage", "oem:company_manage", "oem:contact_manage", "outsource:complete",
            "outsource:field_settings", "outsource:fill", "outsource:ipms_settings", "outsource:ipms_view", "outsource:settings", "outsource:sync",
            "project:view", "user:create", "user:export", "user:grant", "user:import", "user:manage", "user:reset_password", "user:status",
        }, await Grants(95));
        Assert.Empty(await Grants(96));
    }
}
