using Dapper;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Identity;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.Outsource.Ipms;

namespace Yf.Api.Tests;

/// <summary>外发类型分管 (2026-12-08): each account names the types it imports and sends; a type nobody owns keeps today's rules.</summary>
public sealed class OutsourceTypeOwnerTests
{
    private sealed class StubIpms : IIpmsClient
    {
        public Dictionary<string, IpmsWorkOrder> Orders { get; } = new(StringComparer.Ordinal);
        public Task<bool> IsConfiguredAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<IReadOnlyDictionary<string, IpmsWorkOrder>> LookupAsync(IReadOnlyCollection<string> workOrderNos, CancellationToken ct)
        {
            IReadOnlyDictionary<string, IpmsWorkOrder> found = workOrderNos.Where(Orders.ContainsKey)
                .ToDictionary(no => no, no => Orders[no], StringComparer.Ordinal);
            return Task.FromResult(found);
        }
    }

    private static readonly CurrentUser Admin = new(9800, "to_admin", "INTERNAL", null);
    private static readonly CurrentUser PlannerA = new(9801, "to_plan_a", "INTERNAL", null);
    private static readonly CurrentUser PlannerB = new(9802, "to_plan_b", "INTERNAL", null);
    private static readonly CurrentUser SenderA = new(9803, "to_send_a", "INTERNAL", null);
    private static readonly CurrentUser SenderB = new(9804, "to_send_b", "INTERNAL", null);
    private static readonly CurrentUser Buyer = new(9805, "to_buyer", "INTERNAL", null);
    private static readonly CurrentUser Supervisor = new(9806, "to_boss", "INTERNAL", null);

    private static OutsourceItemQuery All() => new(null, null, null, null, null, null, null, false);

    private static async Task<int> StatusOfAsync(Func<Task> action) => (await Assert.ThrowsAsync<ApiException>(action)).Status;

    [Fact(Timeout = 180_000)]
    public async Task ImportAndSendFollowTheOwnersOfEachTypeAndUnownedTypesKeepTodaysRules()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_type_owners", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (80,'生管A',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (81,'生管B',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (82,'采购A',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (83,'采购B',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (84,'外协设定',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (85,'主管',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 85,id FROM permissions WHERE code IN ('user:manage','outsource:settings','outsource:field_settings','outsource:field_access','outsource:ipms_settings');
            INSERT INTO role_permissions(role_id,permission_id) SELECT r.id,p.id FROM roles r JOIN permissions p
              ON p.code IN ('outsource:view','outsource:import','outsource:import_update','outsource:date_import') WHERE r.id IN (80,81);
            INSERT INTO role_permissions(role_id,permission_id) SELECT r.id,p.id FROM roles r JOIN permissions p
              ON p.code IN ('outsource:view','outsource:send','outsource:skip_notice','outsource:mail_view','outsource:mail_retry') WHERE r.id IN (82,83);
            INSERT INTO role_permissions(role_id,permission_id) SELECT 84,id FROM permissions WHERE code LIKE 'outsource%';
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9800,'to_admin','unused','管理员','admin@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9801,'to_plan_a','unused','生管甲','plan-a@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9802,'to_plan_b','unused','生管乙','plan-b@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9803,'to_send_a','unused','采购甲','send-a@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9804,'to_send_b','unused','采购乙','send-b@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9805,'to_buyer','unused','设定员','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9806,'to_boss','unused','主管','boss@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9801,80),(9802,81),(9803,82),(9804,83),(9805,84),(9806,85);
            INSERT INTO user_roles(user_id,role_id) SELECT 9800,id FROM roles WHERE is_built_in=1 AND name='系统管理员';
            INSERT INTO departments(id,name,parent_id,kind,sort_no,status,created_at,updated_at) VALUES(9790,'外协课',NULL,'SECTION',0,'ACTIVE',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            UPDATE users SET department_id=9790 WHERE id BETWEEN 9800 AND 9806;
            """, ct);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var users = new UserService(factory, new PermissionService(), audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var mails = new OutsourceMailService(factory, audit, new OutsourceMailSignal());
        var dingya = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, dingya.Id, "d1@vendor.invalid", ct);
        var oema = await settings.CreateTypeAsync(Buyer, new("OEMA", "进料+制造", 1, VendorIds: [dingya.Id]), ct);
        var odm = await settings.CreateTypeAsync(Buyer, new("ODM", "含设计", 2, VendorIds: [dingya.Id]), ct);
        Assert.Empty(oema.ImportOwners.Concat(oema.SendOwners));
        foreach (var no in new[] { "X1", "Y1", "Y2", "Y3", "Y4" })
            ipms.Orders[no] = new(no, "客户", "ST-201L", null, null, null, 1, new DateOnly(2026, 12, 31), false);

        // No owners yet: everyone with the permission imports and sends every type, exactly as before.
        var first = await items.ImportAsync(PlannerB, new([new(2, "2026-11-04", "X1", "鼎亚", "OEMA")]), ct);
        Assert.Equal(1, first.Created);
        Assert.Equal(1, (await items.SendQueueAsync(SenderB, ct)).Count);

        // Group A owns OEMA, group B owns ODM; each account is set on its own edit (import and send are separate lists).
        async Task Assign(CurrentUser user, ulong[]? import = null, ulong[]? send = null) =>
            await users.UpdateAsync(Admin, user.Id, new(OutsourceImportTypeIds: import, OutsourceSendTypeIds: send), ct);
        await Assign(PlannerA, import: [oema.Id]);
        await Assign(PlannerB, import: [odm.Id]);
        await Assign(SenderA, send: [oema.Id]);
        await Assign(SenderB, send: [odm.Id]);
        // A supervisor who may edit accounts (and holds the outsourcing settings) still cannot name owners without the dedicated permission.
        var denied = await Assert.ThrowsAsync<ApiException>(() => users.UpdateAsync(Supervisor, SenderA.Id, new(OutsourceSendTypeIds: [oema.Id, odm.Id]), ct));
        Assert.Equal(403, denied.Status);
        Assert.Equal([oema.Id], (await OutsourceTypeOwners.ForUserAsync(await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct), SenderA.Id, ct)).SendTypeIds);
        var typed = await settings.TypesAsync(Buyer, ct);
        Assert.Equal(["生管甲"], typed.Single(x => x.Id == oema.Id).ImportOwners.Select(x => x.RealName));
        Assert.Equal(["采购乙"], typed.Single(x => x.Id == odm.Id).SendOwners.Select(x => x.RealName));
        var owned = await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct);
        var sheet = await OutsourceTypeOwners.ForUserAsync(owned, PlannerA.Id, ct);
        Assert.Equal([oema.Id], sheet.ImportTypeIds);
        Assert.Empty(sheet.SendTypeIds);
        Assert.Equal(2, sheet.Options.Length);
        // Saving the account without the lists, or updating the type, keeps them.
        await users.UpdateAsync(Admin, PlannerA.Id, new(RealName: "生管甲"), ct);
        oema = await settings.UpdateTypeAsync(Buyer, oema.Id, new(oema.Code, "进料+制造", 5), ct);
        Assert.Single(oema.ImportOwners);
        Assert.Single(oema.SendOwners);

        // Import: a row of someone else's type fails on its own, the others go in; administrators are never limited.
        var mixed = await items.ImportAsync(PlannerB, new([new(2, "2026-11-04", "Y1", "鼎亚", "OEMA"), new(3, "2026-11-04", "Y2", "鼎亚", "ODM")]), ct);
        var byNo = mixed.Rows.ToDictionary(x => x.Key);
        Assert.Equal("FAILED", byNo["Y1"].Status);
        Assert.Contains("无权导入外发类型", byNo["Y1"].Message);
        Assert.Equal("CREATED", byNo["Y2"].Status);
        Assert.Equal(1, (await items.ImportAsync(PlannerA, new([new(2, "2026-11-04", "Y3", "鼎亚", "OEMA")]), ct)).Created);
        Assert.Equal(1, (await items.ImportAsync(Admin, new([new(2, "2026-11-04", "Y4", "鼎亚", "ODM")]), ct)).Created);
        // Moving an existing ODM work order to OEMA needs the import right for both types.
        var moved = await items.PreviewImportAsync(PlannerA, new([new(2, "2026-11-04", "Y2", "鼎亚", "OEMA")]), ct);
        var movedRow = Assert.Single(moved.Rows);
        Assert.Equal("INVALID", movedRow.Status);
        Assert.Contains("无权改动外发类型", movedRow.Message);

        // BOM时间与发图 follow the import owners too: PlannerB (ODM) cannot date an OEMA work order, the ODM one goes in.
        var dates = new OutsourceDateImportService(factory, audit);
        var dated = await dates.ImportAsync(PlannerB, new([new(2, "Y1", "2026-12-01", null), new(3, "Y2", "2026-12-01", "2026-12-02"), new(4, "Y3", "2026-12-01", null)]), ct);
        var datedRows = dated.Rows.ToDictionary(x => x.Key);
        Assert.Equal("SKIPPED", datedRows["Y1"].Status);
        Assert.Equal("CREATED", datedRows["Y2"].Status);
        Assert.Equal("FAILED", datedRows["Y3"].Status);
        Assert.Contains("无权导入外发类型", datedRows["Y3"].Message);
        var datedPreview = (await dates.PreviewAsync(PlannerA, new([new(2, "Y2", "2026-12-05", null), new(3, "Y3", "2026-12-05", null)]), ct)).Rows;
        Assert.Equal(["INVALID", "READY"], datedPreview.Select(x => x.Status));
        Assert.Equal(1, (await dates.ImportAsync(Admin, new([new(2, "Y3", "2026-12-06", null)]), ct)).Created);

        // Sending: each sender's queue holds only its own types, and a request with another group's item is refused whole.
        var list = (await items.ListAsync(Buyer, All(), 1, 50, 0, ct)).List.ToDictionary(x => x.WorkOrderNo);
        Assert.Equal(2, (await items.SendQueueAsync(SenderA, ct)).Count);
        Assert.Equal(2, (await items.SendQueueAsync(SenderB, ct)).Count);
        Assert.Equal(["X1", "Y3"], (await items.ListAsync(SenderA, All() with { SendQueue = true }, 1, 50, 0, ct)).List
            .Select(x => x.WorkOrderNo).Order(StringComparer.Ordinal));
        var refused = await Assert.ThrowsAsync<ApiException>(() => mails.PreviewAsync(SenderA, new([list["X1"].Id, list["Y2"].Id]), ct));
        Assert.Equal(403, refused.Status);
        Assert.Contains("Y2", refused.Message);
        var preview = await mails.PreviewAsync(SenderA, new([list["X1"].Id, list["Y3"].Id]), ct);
        Assert.Single(preview.Mails);
        Assert.Equal(403, await StatusOfAsync(() => mails.PreviewAsync(SenderB, new([list["X1"].Id]), ct)));
        Assert.Equal(403, await StatusOfAsync(() => items.SkipNoticeAsync(SenderB, new([new(list["X1"].Id, list["X1"].UpdatedAt)]), ct)));
        Assert.Equal(4, (await items.SendQueueAsync(Admin, ct)).Count);
        // The queue also tells the list which types to grey the send buttons out for; administrators have none.
        Assert.Single((await items.SendQueueAsync(SenderA, ct)).BlockedTypeCodes);
        Assert.Empty((await items.SendQueueAsync(Admin, ct)).BlockedTypeCodes);

        // An unknown type cannot be named; clearing the lists hands every type back to everyone holding the permission.
        Assert.Equal(400, await StatusOfAsync(() => users.UpdateAsync(Admin, SenderA.Id, new(OutsourceSendTypeIds: [123456]), ct)));
        Assert.Equal(409, await StatusOfAsync(() => users.UpdateAsync(Admin, SenderA.Id, new(OutsourceSendTypeIds: []), ct)));
        Assert.Equal([oema.Id], (await users.GetOutsourceTypesAsync(Admin, SenderA.Id, ct)).LastSendTypeIds);
        await users.UpdateAsync(Admin, SenderA.Id, new(OutsourceSendTypeIds: [], ConfirmedLastSendTypeIds: [oema.Id]), ct);
        await users.UpdateAsync(Admin, SenderB.Id, new(OutsourceSendTypeIds: [], ConfirmedLastSendTypeIds: [odm.Id]), ct);
        Assert.Equal(4, (await items.SendQueueAsync(SenderB, ct)).Count);
        Assert.Empty((await items.SendQueueAsync(SenderB, ct)).BlockedTypeCodes);

        // The mail records tell each sender whether a mail can be sent again: only by someone who may send every type on it.
        await Assign(SenderA, send: [oema.Id]);
        await Assign(SenderB, send: [odm.Id]);
        var toSend = new[] { list["X1"].Id, list["Y3"].Id };
        var draft = await mails.PreviewAsync(Admin, new(toSend), ct);
        await mails.SendAsync(Admin, new(toSend, draft.Fingerprint, "owner-test-0001", null), ct);
        Assert.True(Assert.Single((await mails.ListAsync(SenderA, null, null, 1, 50, 0, ct)).List).CanSend);
        Assert.False(Assert.Single((await mails.ListAsync(SenderB, null, null, 1, 50, 0, ct)).List).CanSend);
        Assert.True(Assert.Single((await mails.ListAsync(Admin, null, null, 1, 50, 0, ct)).List).CanSend);

        // The scope pools one connection: close it before calling services that open their own.
        ulong failedId;
        await using (var connection = await database.Database.OpenAsync(ct))
        {
            failedId = await connection.QuerySingleAsync<ulong>("SELECT id FROM outsource_mails WHERE batch_key='owner-test-0001'");
            await connection.ExecuteAsync("UPDATE outsource_mails SET status='FAILED' WHERE id=@failedId", new { failedId });
        }
        Assert.Equal(403, await StatusOfAsync(() => mails.RetryAsync(SenderB, failedId, ct)));
        Assert.Equal("QUEUED", (await mails.RetryAsync(SenderA, failedId, ct)).Status);
        await using var connection2 = await database.Database.OpenAsync(ct);
        var audits = (await connection2.QueryAsync<string>(
            "SELECT detail FROM audit_logs WHERE action='USER_UPDATE' ORDER BY id")).ToArray();
        Assert.Contains(audits, x => x.Contains("发送分工") && x.Contains("ODM"));

    }
}
