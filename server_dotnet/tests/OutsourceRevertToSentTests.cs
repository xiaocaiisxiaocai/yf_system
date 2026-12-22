using Dapper;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.Outsource.Ipms;

namespace Yf.Api.Tests;

/// <summary>回退到上次发送 (外协清单契约 → 回退到上次发送).</summary>
public sealed class OutsourceRevertToSentTests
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

    [Fact(Timeout = 180_000)]
    public async Task RevertRestoresEveryColumnTheVendorAndTheSpecificationToTheLastSend()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_revert_to_sent", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (90,'外协采购',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (91,'外协编辑',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code LIKE 'outsource%';
            INSERT INTO role_permissions(role_id,permission_id) SELECT 91,id FROM permissions
              WHERE code IN ('outsource:view','outsource:fill','outsource:send');
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9941,'rv_buyer','unused','采购','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9942,'rv_plain','unused','编辑','plain@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9941,90),(9942,91);
            """, ct);
        var buyer = new CurrentUser(9941, "rv_buyer", "INTERNAL", null);
        var plain = new CurrentUser(9942, "rv_plain", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var mails = new OutsourceMailService(factory, audit, new OutsourceMailSignal());

        var vendorA = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        var vendorB = await OutsourceTestVendors.CreateAsync(factory, "多普", ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, vendorA.Id, "a@vendor.invalid", ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, vendorB.Id, "b@vendor.invalid", ct);
        var oema = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, oema, ct, vendorIds: [vendorA.Id, vendorB.Id]);
        ipms.Orders["V1"] = new("V1", "客户甲", "ST-201L", null, null, null, 5, new DateOnly(2026, 12, 31), false);
        ipms.Orders["V2"] = new("V2", "客户乙", "ST-202L", null, null, null, 2, new DateOnly(2026, 12, 30), false);
        await items.ImportAsync(buyer, new([new(2, "2026-11-04", "V1", "鼎亚", "OEMA"), new(3, "2026-11-04", "V2", "鼎亚", "OEMA")]), ct);
        var listed = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List.ToDictionary(x => x.WorkOrderNo);

        // V1 is sent; V2 never is.
        var preview = await mails.PreviewAsync(buyer, new([listed["V1"].Id]), ct);
        await mails.SendAsync(buyer, new([listed["V1"].Id], preview.Fingerprint, "key-revert-sent-01", null), ct);
        var sent = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List.Single(x => x.WorkOrderNo == "V1");
        Assert.Equal("SENT", sent.SendStatus);

        // Afterwards the item is edited and moved to another vendor, and a specification appears.
        var edited = await items.UpdateAsync(buyer, sent.Id, new("2026-11-09", vendorB.Id, null, "改过的备注", "PAUSED", sent.UpdatedAt, "2027-01-15"), ct);
        Assert.Equal("PENDING_NOTICE", edited.SendStatus);
        await database.ExecuteAsync("""
            INSERT INTO mes_function_specs(work_order_no,specification_id,specification_name,work_id,label_json,approved,fingerprint,fetched_at)
            VALUES('V1','S1','新规范','W1','{}',1,'fp-new',UTC_TIMESTAMP(3));
            INSERT INTO mes_function_spec_files(work_order_no,sort,file_name,url,cache_path)
            VALUES('V1',0,'图纸.pdf','http://ipms.invalid/1','ipms-specs/0123456789abcdef0123456789abcdef.pdf');
            """, ct);

        // Without the permission nothing happens; items never sent cannot be reverted.
        await Assert.ThrowsAsync<ApiException>(() => items.RevertToSentAsync(plain, new([new(edited.Id, edited.UpdatedAt)]), ct));
        await Assert.ThrowsAsync<ApiException>(() => items.RevertToSentAsync(buyer, new([new(listed["V2"].Id, listed["V2"].UpdatedAt)]), ct));
        // A stale version is refused.
        await Assert.ThrowsAsync<ApiException>(() => items.RevertToSentAsync(buyer, new([new(edited.Id, edited.UpdatedAt.AddMinutes(-5))]), ct));

        var reverted = Assert.Single((await items.RevertToSentAsync(buyer, new([new(edited.Id, edited.UpdatedAt)]), ct)).Items);
        Assert.Equal("SENT", reverted.SendStatus);
        Assert.Equal(vendorA.Id, reverted.VendorId);
        Assert.Equal(DateOnly.Parse("2026-11-04"), reverted.OutsourceDate);
        Assert.Equal("NORMAL", reverted.Status);
        Assert.Null(reverted.Remark);
        Assert.Equal(new DateOnly(2026, 12, 31), reverted.LatestDueDate);
        Assert.Empty(reverted.ChangedFields ?? []);
        await using var connection = await database.Database.OpenAsync(ct);
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM mes_function_specs WHERE work_order_no='V1'"));
        // The replaced version is archived with its cached file, exactly as a sync does.
        var archived = await connection.ExecuteScalarAsync<string>("SELECT snapshot FROM mes_function_spec_revisions WHERE work_order_no='V1' AND fingerprint='fp-new'");
        Assert.Contains("ipms-specs/0123456789abcdef0123456789abcdef.pdf", archived);
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action='OUTSOURCE_ITEM_REVERT_TO_SENT' AND target_id=@id", new { id = edited.Id }));
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM outsource_item_changes WHERE item_id=@id AND field='sendStatus' AND new_value=@label",
            new { id = edited.Id, label = OutsourceItemService.RevertLabel }));

        await connection.CloseAsync();

        // Several at once: each item gets its own columns, custom value and specification back.
        await database.ExecuteAsync("""
            INSERT INTO outsource_fields(field_key,built_in,label,data_type,options,sort_no,status,editor_scope,vendor_visible,vendor_editable)
            VALUES('cphase',0,'工期','TEXT',NULL,9999,'ACTIVE','ALL',0,0);
            INSERT INTO outsource_item_values(item_id,field_id,value)
            SELECT i.id,f.id,CONCAT('原值',i.work_order_no) FROM outsource_items i JOIN outsource_fields f ON f.field_key='cphase';
            INSERT INTO mes_function_specs(work_order_no,specification_id,specification_name,work_id,label_json,approved,fingerprint,fetched_at)
            VALUES('V2','S2','原规范','W2','{}',1,'fp-old',UTC_TIMESTAMP(3));
            """, ct);
        ulong[] both = [listed["V1"].Id, listed["V2"].Id];
        // V1 is SENT, so make it due again to send both in one mail.
        await database.ExecuteAsync("UPDATE outsource_items SET send_status='PENDING_NOTICE' WHERE work_order_no='V1'", ct);
        preview = await mails.PreviewAsync(buyer, new(both), ct);
        await mails.SendAsync(buyer, new(both, preview.Fingerprint, "key-revert-sent-02", null), ct);
        await database.ExecuteAsync("""
            UPDATE outsource_items SET send_status='PENDING_NOTICE', remark=CONCAT('改',work_order_no), quantity=99;
            UPDATE outsource_item_values SET value='改过';
            UPDATE mes_function_specs SET fingerprint='fp-changed', specification_name='改过的规范' WHERE work_order_no='V2';
            """, ct);
        var changed = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List;
        var batch = (await items.RevertToSentAsync(buyer, new(changed.Select(x => new OutsourceItemVersion(x.Id, x.UpdatedAt)).ToArray()), ct)).Items
            .ToDictionary(x => x.WorkOrderNo);
        Assert.Equal(2, batch.Count);
        Assert.All(batch.Values, x => Assert.Equal(("SENT", (string?)null), (x.SendStatus, x.Remark)));
        Assert.Equal((5, 2), (batch["V1"].Quantity, batch["V2"].Quantity));
        await connection.OpenAsync(ct);
        Assert.Equal(["原值V1", "原值V2"], await connection.QueryAsync<string>(
            "SELECT v.value FROM outsource_item_values v JOIN outsource_items i ON i.id=v.item_id ORDER BY i.work_order_no"));
        Assert.Equal("fp-old", await connection.ExecuteScalarAsync<string>("SELECT fingerprint FROM mes_function_specs WHERE work_order_no='V2'"));
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM mes_function_spec_revisions WHERE work_order_no='V2' AND fingerprint='fp-changed'"));
        Assert.Equal(3, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OUTSOURCE_ITEM_REVERT_TO_SENT'"));
    }

    private static OutsourceItemQuery Query() => new(null, null, null, null, null, null, null, false);
}
