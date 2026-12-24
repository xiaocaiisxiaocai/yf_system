using System.Net.Sockets;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.Outsource.Ipms;
using Yf.Api.Modules.SystemManagement;

namespace Yf.Api.Tests;

/// <summary>Vendor mails of the outsourcing list (外协清单契约 → 发送): preview, confirm, withdrawal, highlighting and delivery.</summary>
public sealed class OutsourceMailTests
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

    /// <summary>Records messages instead of talking to a server; refuses configured addresses or fails the connection.</summary>
    private sealed class FakeTransport : IOutsourceMailTransport
    {
        public List<MimeMessage> Sent { get; } = [];
        public HashSet<string> Refuse { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Offline { get; set; }

        public Task<OutsourceTransportResult> SendAsync(SmtpOptions options, MimeMessage message, CancellationToken ct)
        {
            if (Offline) throw new SocketException((int)SocketError.ConnectionRefused);
            Sent.Add(message);
            var rejected = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Select(x => x.Address).Where(Refuse.Contains).ToArray();
            return Task.FromResult(new OutsourceTransportResult(rejected));
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task PurchasingPreviewsConfirmsAndTheWorkerDeliversOneMailPerVendor()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_mail", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (90,'外协采购',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (91,'外协查看',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (92,'外协编辑',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code LIKE 'outsource%';
            INSERT INTO role_permissions(role_id,permission_id) SELECT 91,id FROM permissions WHERE code='outsource:view';
            -- Editing without the send permission (2026-11-19: editing and mailing vendors are separate).
            INSERT INTO role_permissions(role_id,permission_id) SELECT 92,id FROM permissions WHERE code IN ('outsource:view','outsource:fill','outsource:sync');
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9911,'om_buyer','unused','采购','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9912,'om_viewer','unused','主管','viewer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9913,'om_planner','unused','生管','planner@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9914,'om_editor','unused','编辑','editor@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9911,90),(9912,91),(9913,91),(9914,92);
            """, ct);
        var buyer = new CurrentUser(9911, "om_buyer", "INTERNAL", null);
        var viewer = new CurrentUser(9912, "om_viewer", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var signal = new OutsourceMailSignal();
        var mails = new OutsourceMailService(factory, audit, signal);

        var dingya = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        var duopu = await OutsourceTestVendors.CreateAsync(factory, "多普", ct);
        // Outsourcing mail goes to each vendor's explicitly selected outsourcing contacts.
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, dingya.Id, "d1@vendor.invalid", ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, dingya.Id, "d2@vendor.invalid", ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, duopu.Id, "p1@vendor.invalid", ct);
        await OutsourceTestVendors.AddContactAsync(factory, dingya.Id, "ODM窗口", "odm@vendor.invalid", ct, sortNo: 1);
        var oema = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, oema, ct, vendorIds: [dingya.Id, duopu.Id]);
        await settings.SetDefaultCcAsync(buyer, new([
            new(9913, [OutsourceDefaultCcModules.Notice, OutsourceDefaultCcModules.ElectricalHandoff]),
            new(9914, [OutsourceDefaultCcModules.ElectricalHandoff])]), ct);
        foreach (var (no, customer) in new[] { ("A1", "客户甲"), ("B1", "客户乙"), ("C1", "客户甲") })
            ipms.Orders[no] = new(no, customer, "ST-201L", null, null, null, 1, new DateOnly(2026, 12, 31), false);
        await items.ImportAsync(buyer, new([new(2, "2026-11-04", "A1", "鼎亚", "OEMA"), new(3, "2026-11-04", "B1", "鼎亚", "OEMA"), new(4, "2026-11-04", "C1", "多普", "OEMA")]), ct);
        var list = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List;
        ulong Id(string no) => list.Single(x => x.WorkOrderNo == no).Id;
        ulong[] all = [Id("A1"), Id("B1"), Id("C1")];

        // Preview: one mail per vendor, vendor recipients and the default copy list decided by the server.
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.PreviewAsync(viewer, new(all), ct))).Status);
        var editor = new CurrentUser(9914, "om_editor", "INTERNAL", null);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.PreviewAsync(editor, new(all), ct))).Status);
        var preview = await mails.PreviewAsync(buyer, new(all), ct);
        Assert.Equal(["NOTICE:" + dingya.Id, "NOTICE:" + duopu.Id], preview.Mails.Select(x => x.Key));
        var toDingya = preview.Mails[0];
        Assert.Equal(["d1@vendor.invalid", "d2@vendor.invalid"], toDingya.To.Select(x => x.Email));
        Assert.Equal(["planner@example.invalid"], toDingya.DefaultCc.Select(x => x.Email));
        Assert.Equal((2, 2), (toDingya.ItemIds.Length, toDingya.CustomerCount));
        Assert.StartsWith("【外发通知】鼎亚 ", toDingya.Subject, StringComparison.Ordinal);
        Assert.Contains("客户乙", toDingya.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("C1", toDingya.HtmlBody, StringComparison.Ordinal);

        // Confirm: a stale fingerprint is refused; extra copies apply to one mail only; a repeated key is idempotent.
        var stale = await Assert.ThrowsAsync<ApiException>(() => mails.SendAsync(buyer, new(all, "0000", "key-stale-0001", null), ct));
        Assert.Equal(40903, stale.Code);
        OutsourceExtraCc[] extra = [new(toDingya.Key, [9912], ["customer@client.invalid", "D1@vendor.invalid"])];
        var sent = await mails.SendAsync(buyer, new(all, preview.Fingerprint, "key-first-0001", extra), ct);
        Assert.Equal(2, sent.Mails.Length);
        Assert.All(sent.Mails, x => Assert.Equal("QUEUED", x.Status));
        var dingyaMail = sent.Mails.Single(x => x.VendorId == dingya.Id);
        Assert.Equal(["d1@vendor.invalid", "d2@vendor.invalid"], dingyaMail.Recipients.Where(x => x.Kind == "TO").Select(x => x.Email));
        Assert.Equal(["planner@example.invalid", "viewer@example.invalid", "customer@client.invalid"],
            dingyaMail.Recipients.Where(x => x.Kind == "CC").Select(x => x.Email));
        Assert.Equal(["planner@example.invalid"], sent.Mails.Single(x => x.VendorId == duopu.Id).Recipients.Where(x => x.Kind == "CC").Select(x => x.Email));
        Assert.Equal(2, (await mails.SendAsync(buyer, new(all, preview.Fingerprint, "key-first-0001", extra), ct)).Mails.Length);
        await using (var connection = await database.Database.OpenAsync(ct))
            Assert.Equal(2, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_mails"));
        list = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List;
        Assert.All(list, x => Assert.Equal("SENT", x.SendStatus));

        // Delivery: one message with every recipient; refused copies make it PARTIAL, all vendor addresses refused FAILED.
        var transport = new FakeTransport();
        transport.Refuse.Add("customer@client.invalid");
        transport.Refuse.Add("p1@vendor.invalid");
        var smtpOptions = new AppOptions { Smtp = new() { Host = "smtp.example.invalid", Port = 465, Username = "u", Password = "p", From = "noreply@example.invalid" } };
        var worker = new OutsourceMailWorker(factory, new SmtpSettingsService(database.Database, smtpOptions, audit), transport, signal,
            smtpOptions, audit, NullLogger<OutsourceMailWorker>.Instance);
        Assert.Equal(2, await worker.RunOnceAsync(ct));
        var message = transport.Sent.Single(x => x.Subject!.Contains("鼎亚", StringComparison.Ordinal));
        Assert.Equal((2, 3), (message.To.Count, message.Cc.Count));
        Assert.Equal(dingyaMail.AttachmentName, Assert.Single(message.Attachments).ContentDisposition!.FileName);
        // The mail records hold vendor addresses and content: senders only (2026-11-19).
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.ListAsync(viewer, null, null, 1, 20, 0, ct))).Status);
        var records = (await mails.ListAsync(buyer, null, null, 1, 20, 0, ct)).List;
        var partial = records.Single(x => x.VendorId == dingya.Id);
        Assert.Equal("PARTIAL", partial.Status);
        Assert.True(partial.Recipients.Single(x => x.Email == "customer@client.invalid").Rejected);
        var failed = records.Single(x => x.VendorId == duopu.Id);
        Assert.Equal(("FAILED", "厂商收件地址全部被拒收（抄送人已收到此邮件，重新发送会再抄送一次）"), (failed.Status, failed.LastError));
        // The notice that never reached the vendor must not leave its items looking delivered.
        list = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List;
        Assert.All(list.Where(x => x.VendorId == duopu.Id), x => Assert.Equal("PENDING_NOTICE", x.SendStatus));
        Assert.All(list.Where(x => x.VendorId == dingya.Id), x => Assert.Equal("SENT", x.SendStatus));
        // Releasing waiting items (at startup, or when a notice is switched off) and reverting must not call them sent either.
        Assert.Equal(0, await new OutsourceFieldService(factory, audit).ReleaseStalePendingAsync(ct));
        var unreached = list.Single(x => x.VendorId == duopu.Id);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(
            () => items.RevertToSentAsync(buyer, new([new(unreached.Id, unreached.UpdatedAt)]), ct))).Status);
        Assert.Equal("PENDING_NOTICE", (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List.Single(x => x.Id == unreached.Id).SendStatus);
        Assert.Equal(0, await worker.RunOnceAsync(ct));
        var attachment = await mails.AttachmentAsync(buyer, partial.Id, ct);
        Assert.Equal(partial.AttachmentName, attachment.Name);

        // Retry a failed mail; a connection failure keeps it queued for a later attempt.
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => mails.RetryAsync(buyer, partial.Id, ct))).Status);
        transport.Offline = true;
        Assert.Equal("QUEUED", (await mails.RetryAsync(buyer, failed.Id, ct)).Status);
        list = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List; // resending the notice puts its items back to sent
        Assert.All(list, x => Assert.Equal("SENT", x.SendStatus));
        await worker.RunOnceAsync(ct);
        var waiting = (await mails.ListAsync(buyer, duopu.Id, null, 1, 20, 0, ct)).List.Single();
        Assert.Equal(("QUEUED", 1, "无法连接 SMTP 服务器"), (waiting.Status, waiting.Attempts, waiting.LastError));

        // A send that died half way is not repeated by itself: it fails as "unknown" and its items wait to be told again.
        await using (var connection = await database.Database.OpenAsync(ct))
            await connection.ExecuteAsync("UPDATE outsource_mails SET status='SENDING', updated_at=UTC_TIMESTAMP(3) - INTERVAL 20 MINUTE WHERE id=" + failed.Id);
        await worker.RunOnceAsync(ct);
        var lost = (await mails.ListAsync(buyer, duopu.Id, null, 1, 20, 0, ct)).List.Single();
        Assert.Equal("FAILED", lost.Status);
        Assert.Contains("发送中断", lost.LastError, StringComparison.Ordinal);
        Assert.All((await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List.Where(x => x.VendorId == duopu.Id), x => Assert.Equal("PENDING_NOTICE", x.SendStatus));
        // Settling such an item by hand (无需通知) makes what it shows the baseline, so a later change can be reverted.
        var stuck = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List.Single(x => x.VendorId == duopu.Id);
        var settled = Assert.Single((await items.SkipNoticeAsync(buyer, new([new(stuck.Id, stuck.UpdatedAt)]), ct)).Items);
        var paused = await items.UpdateAsync(buyer, settled.Id, new("2026-11-04", duopu.Id, null, null, "PAUSED", settled.UpdatedAt), ct);
        Assert.Equal("PENDING_NOTICE", paused.SendStatus);
        var restored = Assert.Single((await items.RevertToSentAsync(buyer, new([new(paused.Id, paused.UpdatedAt)]), ct)).Items);
        Assert.Equal(("SENT", "NORMAL"), (restored.SendStatus, restored.Status));
        Assert.Equal("QUEUED", (await mails.RetryAsync(buyer, failed.Id, ct)).Status);
        list = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List;
        Assert.All(list.Where(x => x.VendorId == duopu.Id), x => Assert.Equal("SENT", x.SendStatus));

        // Changes after sending: the changed cell is yellow next time; moving an item adds a withdrawal for the old vendor.
        var a = list.Single(x => x.WorkOrderNo == "A1");
        await items.UpdateAsync(buyer, a.Id, new("2026-11-04", dingya.Id, null, "加急", "NORMAL", a.UpdatedAt), ct);
        var b = list.Single(x => x.WorkOrderNo == "B1");
        await items.UpdateAsync(buyer, b.Id, new("2026-11-04", duopu.Id, null, null, "NORMAL", b.UpdatedAt), ct);
        var again = await mails.PreviewAsync(buyer, new([a.Id, b.Id]), ct);
        Assert.Equal(["NOTICE:" + dingya.Id, "NOTICE:" + duopu.Id, "WITHDRAW:" + dingya.Id], again.Mails.Select(x => x.Key));
        Assert.Contains("background:#ffff00;\">加急", again.Mails[0].HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("#ffff00", again.Mails[1].HtmlBody, StringComparison.Ordinal);
        var withdrawal = again.Mails[2];
        Assert.StartsWith("【外发撤回】鼎亚 ", withdrawal.Subject, StringComparison.Ordinal);
        Assert.Equal(["B1"], withdrawal.WorkOrderNos);
        Assert.DoesNotContain("多普", withdrawal.HtmlBody, StringComparison.Ordinal);
        Assert.All(again.Mails, x => Assert.Equal(["planner@example.invalid"], x.DefaultCc.Select(recipient => recipient.Email)));
        var second = await mails.SendAsync(buyer, new([a.Id, b.Id], again.Fingerprint, "key-second-0001", null), ct);
        Assert.Null(second.Mails.Single(x => x.Kind == "WITHDRAW").AttachmentName);
        // Sent once to the new vendor, a later preview no longer withdraws from the old one.
        Assert.DoesNotContain((await mails.PreviewAsync(buyer, new([b.Id]), ct)).Mails, x => x.Kind == "WITHDRAW");

        // Items that would be refused by the type/vendor guard cannot be mailed.
        await settings.UpdateTypeSettingsAsync(buyer, oema, ct, vendorIds: [dingya.Id]);
        var blocked = await Assert.ThrowsAsync<ApiException>(() => mails.PreviewAsync(buyer, new([Id("C1")]), ct));
        Assert.Contains("外发类型与厂商不符", blocked.Message, StringComparison.Ordinal);
        // Sending alone grants neither recipient choices nor archived mail.
        await database.ExecuteAsync("""
            DELETE rp FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id
            WHERE rp.role_id=90 AND p.code<>'outsource:send'
            """, ct);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.ListAsync(buyer, null, null, 1, 20, 0, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.AttachmentAsync(buyer, partial.Id, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => settings.VendorsAsync(buyer, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => settings.DefaultCcAsync(buyer, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => settings.CcUserOptionsAsync(buyer, null, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.PreviewAsync(buyer, new([a.Id]), ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.SendAsync(buyer,
            new([a.Id, b.Id], again.Fingerprint, "key-second-0001", null), ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => items.SendQueueAsync(buyer, ct))).Status);
        await database.ExecuteAsync("INSERT INTO role_permissions(role_id,permission_id) SELECT 91,id FROM permissions WHERE code='outsource:send'", ct);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => mails.SendAsync(viewer,
            new([a.Id, b.Id], again.Fingerprint, "key-second-0001", null), ct))).Status);

        // A record reader needs an additional grant for attachments.
        await database.ExecuteAsync("""
            DELETE FROM role_permissions WHERE role_id=90;
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code='outsource:mail_view';
            """, ct);
        Assert.All((await mails.ListAsync(buyer, null, null, 1, 20, 0, ct)).List, mail => Assert.False(mail.CanSend));
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.AttachmentAsync(buyer, partial.Id, ct))).Status);
        await database.ExecuteAsync("INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code='outsource:mail_attachment'", ct);
        Assert.Equal(partial.AttachmentName, (await mails.AttachmentAsync(buyer, partial.Id, ct)).Name);
        Assert.NotEmpty(await settings.VendorsAsync(buyer, ct));
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => settings.DefaultCcAsync(buyer, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.RetryAsync(buyer, failed.Id, ct))).Status);
        await database.ExecuteAsync("""
            DELETE FROM role_permissions WHERE role_id=90;
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code='outsource:mail_retry';
            """, ct);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => mails.RetryAsync(buyer, failed.Id, ct))).Status);
    }

    [Fact]
    public void ElectricalHandoffMailLeavesOutColumnsHiddenFromTheVendor()
    {
        var item = new OutsourceItemResponse(1, 1, "WO-HIDDEN", new DateOnly(2026, 12, 1), 7, "厂商甲",
            "隐藏客户", "隐藏机型", null, null, null, null, null, null, "OEMA", 3, "外发类型标签", null, null, null,
            null, "NORMAL", "SENT", "MATCHED", false, null, DateTime.UtcNow, true, DateTime.UtcNow, "签名人甲");
        var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var hidden = OutsourceMailContent.ElectricalHandoff(item, "签名人甲", at, new HashSet<string>(StringComparer.Ordinal) { "type" });
        foreach (var secret in new[] { "隐藏客户", "隐藏机型", "客户", "机型" })
        {
            Assert.DoesNotContain(secret, hidden.Html, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, hidden.Text, StringComparison.Ordinal);
        }
        foreach (var shown in new[] { "WO-HIDDEN", "外发类型标签", "厂商甲", "签名人甲" })
            Assert.Contains(shown, hidden.Text, StringComparison.Ordinal);

        var visible = OutsourceMailContent.ElectricalHandoff(item, "签名人甲", at,
            new HashSet<string>(StringComparer.Ordinal) { "customer", "machineModel", "type" });
        Assert.Contains("隐藏客户", visible.Text, StringComparison.Ordinal);
        Assert.Contains("隐藏机型", visible.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void AttachmentNameTruncatesLongVendorNameWithinColumnLimit()
    {
        var day = new DateOnly(2026, 11, 25);
        Assert.Equal("外发清单_鼎亚_20261125.xlsx", OutsourceMailContent.AttachmentName("鼎亚", day));

        var longName = new string('厂', 128);
        var truncated = OutsourceMailContent.AttachmentName(longName, day);
        Assert.Equal(OutsourceMailContent.MaximumAttachmentNameLength, truncated.Length);
        Assert.StartsWith("外发清单_", truncated, StringComparison.Ordinal);
        Assert.EndsWith("_20261125.xlsx", truncated, StringComparison.Ordinal);

        var emojiName = string.Concat(Enumerable.Repeat("😀", 128));
        var emojiResult = OutsourceMailContent.AttachmentName(emojiName, day);
        Assert.True(emojiResult.Length <= OutsourceMailContent.MaximumAttachmentNameLength);
        Assert.EndsWith("_20261125.xlsx", emojiResult, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', emojiResult);
    }

    [Fact(Timeout = 180_000)]
    public async Task RetryingStaleSendingNoticeRestoresLinkedItemsToSent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_mail_stale_retry", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (90,'外协采购',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code LIKE 'outsource%';
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9921,'om_stale_buyer','unused','采购','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9921,90);
            """, ct);
        var buyer = new CurrentUser(9921, "om_stale_buyer", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var signal = new OutsourceMailSignal();
        var mails = new OutsourceMailService(factory, audit, signal);

        var vendor = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, vendor.Id, "d1@vendor.invalid", ct);
        var oema = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, oema, ct, vendorIds: [vendor.Id]);
        ipms.Orders["S1"] = new("S1", "客户甲", "ST-201L", null, null, null, 1, new DateOnly(2026, 12, 31), false);
        await items.ImportAsync(buyer, new([new(2, "2026-11-04", "S1", "鼎亚", "OEMA")]), ct);
        var item = Assert.Single((await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List);

        var preview = await mails.PreviewAsync(buyer, new([item.Id]), ct);
        var sent = await mails.SendAsync(buyer, new([item.Id], preview.Fingerprint, "key-stale-retry-01", null), ct);
        var mailId = Assert.Single(sent.Mails).Id;

        // The vendor handed the work order on while the notice was still queued: that later mail is not a newer notice,
        // so the failing notice still reopens the item.
        await using (var connection = await database.Database.OpenAsync(ct))
            await connection.ExecuteAsync("""
                UPDATE outsource_mails SET status='SENDING', updated_at=UTC_TIMESTAMP(3) - INTERVAL 20 MINUTE WHERE id=@mailId;
                INSERT INTO outsource_mails(batch_key,kind,vendor_id,subject,body_html,body_text,status,attempts,created_at,updated_at,sent_at)
                SELECT batch_key,'ELECTRICAL_HANDOFF',vendor_id,subject,body_html,body_text,'SENT',1,created_at,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)
                FROM outsource_mails WHERE id=@mailId;
                INSERT INTO outsource_mail_items(mail_id,item_id,work_order_no) VALUES(LAST_INSERT_ID(),@itemId,'S1');
                """, new { mailId, itemId = item.Id });

        var smtpOptions = new AppOptions { Smtp = new() { Host = "smtp.example.invalid", Port = 465, Username = "u", Password = "p", From = "noreply@example.invalid" } };
        var worker = new OutsourceMailWorker(factory, new SmtpSettingsService(database.Database, smtpOptions, audit), new FakeTransport(), signal,
            smtpOptions, audit, NullLogger<OutsourceMailWorker>.Instance);
        await worker.RunOnceAsync(ct);

        var failed = Assert.Single((await mails.ListAsync(buyer, vendor.Id, null, 1, 20, 0, ct)).List, x => x.Id == mailId);
        Assert.Equal("FAILED", failed.Status);
        Assert.Contains("发送中断", failed.LastError, StringComparison.Ordinal);
        Assert.Equal("PENDING_NOTICE", Assert.Single((await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List).SendStatus);
        await using (var connection = await database.Database.OpenAsync(ct))
        {
            var timestamps = await connection.QuerySingleAsync<(DateTime ItemUpdatedAt, DateTime MailUpdatedAt)>(
                "SELECT (SELECT updated_at FROM outsource_items WHERE id=@itemId) AS ItemUpdatedAt, " +
                "(SELECT updated_at FROM outsource_mails WHERE id=@mailId) AS MailUpdatedAt",
                new { itemId = item.Id, mailId });
            Assert.True(timestamps.ItemUpdatedAt <= timestamps.MailUpdatedAt);
        }

        // A retry uses the archived content and does not need authority to compose a new mail.
        await database.ExecuteAsync("""
            DELETE rp FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id
            WHERE rp.role_id=90 AND p.code NOT IN ('outsource:mail_view', 'outsource:mail_retry', 'outsource:view')
            """, ct);
        var retried = await mails.RetryAsync(buyer, mailId, ct);
        Assert.Equal("QUEUED", retried.Status);
        Assert.Equal("SENT", Assert.Single((await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List).SendStatus);
    }

    [Fact(Timeout = 180_000)]
    public async Task ResendingIsRefusedOnceTheWorkOrdersOfAMailHaveMovedOn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_mail_resend", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (90,'外协采购',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code LIKE 'outsource%';
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9951,'om_resend_buyer','unused','采购','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9951,90);
            """, ct);
        var buyer = new CurrentUser(9951, "om_resend_buyer", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var signal = new OutsourceMailSignal();
        var mails = new OutsourceMailService(factory, audit, signal);

        var dingya = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        var duopu = await OutsourceTestVendors.CreateAsync(factory, "多普", ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, dingya.Id, "d1@vendor.invalid", ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, duopu.Id, "p1@vendor.invalid", ct);
        var oema = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, oema, ct, vendorIds: [dingya.Id, duopu.Id]);
        string[] numbers = ["M1", "M2", "M3", "M4", "M5"];
        foreach (var no in numbers) ipms.Orders[no] = new(no, "客户甲", "ST-201L", null, null, null, 1, new DateOnly(2026, 12, 31), false);
        await items.ImportAsync(buyer, new([.. numbers.Select((no, index) => new OutsourceImportRow(index + 2, "2026-11-04", no, "鼎亚", "OEMA"))]), ct);

        async Task<OutsourceItemResponse> ItemAsync(string no) =>
            (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List.Single(x => x.WorkOrderNo == no);
        async Task<OutsourceMailResponse[]> ConfirmAsync(string key, params string[] workOrders)
        {
            var ids = (await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List
                .Where(x => workOrders.Contains(x.WorkOrderNo)).Select(x => x.Id).ToArray();
            var preview = await mails.PreviewAsync(buyer, new(ids), ct);
            return (await mails.SendAsync(buyer, new(ids, preview.Fingerprint, key, null), ct)).Mails;
        }
        async Task<string> RefusedAsync(ulong mailId)
        {
            var refused = await Assert.ThrowsAsync<ApiException>(() => mails.RetryAsync(buyer, mailId, ct));
            Assert.Equal(409, refused.Status);
            return refused.Message;
        }

        // 鼎亚's address is refused, so every mail to it ends as failed.
        var transport = new FakeTransport();
        transport.Refuse.Add("d1@vendor.invalid");
        var smtpOptions = new AppOptions { Smtp = new() { Host = "smtp.example.invalid", Port = 465, Username = "u", Password = "p", From = "noreply@example.invalid" } };
        var worker = new OutsourceMailWorker(factory, new SmtpSettingsService(database.Database, smtpOptions, audit), transport, signal,
            smtpOptions, audit, NullLogger<OutsourceMailWorker>.Instance);
        var bundle = Assert.Single(await ConfirmAsync("resend-bundle-0001", "M1", "M5")).Id;
        var shipped = Assert.Single(await ConfirmAsync("resend-shipped-0001", "M2")).Id;
        var older = Assert.Single(await ConfirmAsync("resend-older-0001", "M3")).Id;
        var removed = Assert.Single(await ConfirmAsync("resend-removed-0001", "M4")).Id;
        Assert.Equal(4, await worker.RunOnceAsync(ct));

        // M1 goes to another vendor, M2 ships, M3 is mailed again and M4 is deleted.
        var m1 = await ItemAsync("M1");
        await items.UpdateAsync(buyer, m1.Id, new("2026-11-04", duopu.Id, null, null, "NORMAL", m1.UpdatedAt), ct);
        await database.ExecuteAsync("UPDATE outsource_items SET closed_at=UTC_TIMESTAMP(3) WHERE work_order_no='M2'", ct);
        var newer = Assert.Single(await ConfirmAsync("resend-newer-0001", "M3")).Id;
        var m4 = await ItemAsync("M4");
        await items.BatchDeleteAsync(buyer, new([new(m4.Id, m4.UpdatedAt)]), ct);

        Assert.Equal("不能重新发送：工令 M1 已改派给其他厂商。仍需通知的工令请重新发起发送", await RefusedAsync(bundle));
        Assert.Equal("不能重新发送：工令 M2 已完成。仍需通知的工令请重新发起发送", await RefusedAsync(shipped));
        Assert.Equal("不能重新发送：工令 M3 之后已有更新的通知邮件。仍需通知的工令请重新发起发送", await RefusedAsync(older));
        Assert.Equal("不能重新发送：工令 M4 已删除。仍需通知的工令请重新发起发送", await RefusedAsync(removed));
        var records = (await mails.ListAsync(buyer, null, null, 1, 20, 0, ct)).List.ToDictionary(x => x.Id);
        Assert.All(new[] { bundle, shipped, older, removed }, id => Assert.Equal("FAILED", records[id].Status));
        // Nothing is sent in part: M5 is still 鼎亚's, and waits along with the refused mail.
        Assert.Equal("PENDING_NOTICE", (await ItemAsync("M5")).SendStatus);

        // Mailed afresh, a work order can be resent as usual; the older mail stays refused even once the newer one fails too.
        var fresh = Assert.Single(await ConfirmAsync("resend-fresh-0001", "M5")).Id;
        Assert.Equal(2, await worker.RunOnceAsync(ct));
        await RefusedAsync(older);
        Assert.Equal("QUEUED", (await mails.RetryAsync(buyer, newer, ct)).Status);
        Assert.Equal("QUEUED", (await mails.RetryAsync(buyer, fresh, ct)).Status);
        Assert.Equal("SENT", (await ItemAsync("M5")).SendStatus);

        // A withdrawal is wrong while its vendor holds the work order again, and right once the work order is elsewhere.
        var withdrawal = (await ConfirmAsync("resend-withdraw-0001", "M1")).Single(x => x.Kind == "WITHDRAW").Id;
        await worker.RunOnceAsync(ct);
        var away = await ItemAsync("M1");
        var back = await items.UpdateAsync(buyer, away.Id, new("2026-11-04", dingya.Id, null, null, "NORMAL", away.UpdatedAt), ct);
        Assert.Equal("不能重新发送撤回通知：工令 M1 现在由该厂商承接。这封撤回通知已过时", await RefusedAsync(withdrawal));
        await items.UpdateAsync(buyer, back.Id, new("2026-11-04", duopu.Id, null, null, "NORMAL", back.UpdatedAt), ct);
        Assert.Equal("QUEUED", (await mails.RetryAsync(buyer, withdrawal, ct)).Status);
    }

    [Fact(Timeout = 180_000)]
    public async Task DeliveredMailsLoseTheirContentAfterTheRetentionPeriodButKeepTheRecord()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_mail_retention", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (90,'外协采购',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code LIKE 'outsource%';
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9941,'om_retention_buyer','unused','采购','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9941,90);
            """, ct);
        var buyer = new CurrentUser(9941, "om_retention_buyer", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var signal = new OutsourceMailSignal();
        var mails = new OutsourceMailService(factory, audit, signal);
        var vendor = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, vendor.Id, "d1@vendor.invalid", ct);
        var oema = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, oema, ct, vendorIds: [vendor.Id]);
        ipms.Orders["S1"] = new("S1", "客户甲", "ST-201L", null, null, null, 1, new DateOnly(2026, 12, 31), false);
        await items.ImportAsync(buyer, new([new(2, "2026-11-04", "S1", "鼎亚", "OEMA")]), ct);
        var item = Assert.Single((await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List);
        var preview = await mails.PreviewAsync(buyer, new([item.Id]), ct);
        var old = Assert.Single((await mails.SendAsync(buyer, new([item.Id], preview.Fingerprint, "key-retention-0001", null), ct)).Mails).Id;
        var options = new AppOptions { Smtp = new() { Host = "smtp.example.invalid", Port = 465, Username = "u", Password = "p", From = "noreply@example.invalid" } };
        var worker = new OutsourceMailWorker(factory, new SmtpSettingsService(database.Database, options, audit), new FakeTransport(), signal,
            options, audit, NullLogger<OutsourceMailWorker>.Instance);
        await worker.RunOnceAsync(ct);

        // The delivered mail, a partly delivered one from the same day, a recent one, and a failed one that may still be resent.
        // SchemaDatabaseScope pools a single connection, so each direct read below closes it before a service opens its own.
        Dictionary<string, ulong> copies;
        await using (var connection = await database.Database.OpenAsync(ct))
        {
            await connection.ExecuteAsync("""
            UPDATE outsource_mails SET sent_at=UTC_TIMESTAMP(3) - INTERVAL 400 DAY, updated_at='2025-01-01 00:00:00.000' WHERE id=@old;
            INSERT INTO outsource_mails(batch_key,kind,vendor_id,subject,body_html,body_text,attachment_name,attachment,status,attempts,created_at,updated_at,sent_at)
            SELECT batch_key,kind,vendor_id,subject,body_html,body_text,attachment_name,attachment,s.status,attempts,created_at,updated_at,
                   CASE WHEN s.status='SENT' THEN UTC_TIMESTAMP(3) - INTERVAL 10 DAY ELSE sent_at END
            FROM outsource_mails CROSS JOIN (SELECT 'PARTIAL' AS status UNION ALL SELECT 'SENT' UNION ALL SELECT 'FAILED') s WHERE id=@old;
            """, new { old });
            copies = (await connection.QueryAsync<(ulong Id, string Status)>(
                "SELECT id, status FROM outsource_mails WHERE id<>@old", new { old })).ToDictionary(row => row.Status, row => row.Id);
        }
        var (partial, recent, failed) = (copies["PARTIAL"], copies["SENT"], copies["FAILED"]);

        // 0 keeps everything.
        options.OutsourceMailContentRetentionDays = 0;
        Assert.Equal(0, await worker.PurgeContentAsync(ct));
        options.OutsourceMailContentRetentionDays = 365;
        Assert.Equal(2, await worker.PurgeContentAsync(ct));
        Assert.Equal(0, await worker.PurgeContentAsync(ct));

        Dictionary<ulong, (ulong Id, string Html, string Text, bool HasAttachment, string? Name, DateTime? Purged, DateTime Updated)> rows;
        await using (var connection = await database.Database.OpenAsync(ct))
            rows = (await connection.QueryAsync<(ulong Id, string Html, string Text, bool HasAttachment, string? Name, DateTime? Purged, DateTime Updated)>(
                    "SELECT id, body_html, body_text, attachment IS NOT NULL, attachment_name, content_purged_at, updated_at FROM outsource_mails"))
                .ToDictionary(row => row.Id);
        foreach (var cleared in new[] { old, partial })
        {
            Assert.Equal(("", "", false), (rows[cleared].Html, rows[cleared].Text, rows[cleared].HasAttachment));
            Assert.NotNull(rows[cleared].Purged);
            Assert.NotNull(rows[cleared].Name);
        }
        // Clearing content is not a change of the mail's state (RetryAsync compares item and mail updated_at).
        Assert.Equal(new DateTime(2025, 1, 1), rows[old].Updated);
        foreach (var kept in new[] { recent, failed })
        {
            Assert.True(rows[kept].HasAttachment);
            Assert.NotEqual("", rows[kept].Html);
            Assert.Null(rows[kept].Purged);
        }

        // The record stays and says why the attachment is gone.
        var listed = (await mails.ListAsync(buyer, vendor.Id, null, 1, 20, 0, ct)).List.ToDictionary(mail => mail.Id);
        Assert.NotNull(listed[old].ContentPurgedAt);
        Assert.Equal(rows[old].Name, listed[old].AttachmentName);
        Assert.Contains(listed[old].Recipients, recipient => recipient.Email == "d1@vendor.invalid");
        Assert.Equal(["S1"], listed[old].WorkOrderNos);
        Assert.Null(listed[recent].ContentPurgedAt);
        var gone = await Assert.ThrowsAsync<ApiException>(() => mails.AttachmentAsync(buyer, old, ct));
        Assert.Contains("保留期限", gone.Message, StringComparison.Ordinal);
        Assert.NotEmpty((await mails.AttachmentAsync(buyer, recent, ct)).Content);
        await using (var connection = await database.Database.OpenAsync(ct))
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM audit_logs WHERE action='OUTSOURCE_MAIL_CONTENT_PURGE' AND JSON_EXTRACT(detail,'$.purged')=2"));
    }

    [Fact(Timeout = 180_000)]
    public async Task SkipNoticeAfterVendorReassignmentUpdatesNotifiedVendorAndSuppressesOldWithdrawal()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_skip_notice_vendor", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (90,'外协采购',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 90,id FROM permissions WHERE code LIKE 'outsource%';
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9931,'om_skip_buyer','unused','采购','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9931,90);
            """, ct);
        var buyer = new CurrentUser(9931, "om_skip_buyer", "INTERNAL", null);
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
        ipms.Orders["R1"] = new("R1", "客户甲", "ST-201L", null, null, null, 1, new DateOnly(2026, 12, 31), false);
        await items.ImportAsync(buyer, new([new(2, "2026-11-04", "R1", "鼎亚", "OEMA")]), ct);
        var imported = Assert.Single((await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List);

        // Send initial notice to vendor A.
        var initialPreview = await mails.PreviewAsync(buyer, new([imported.Id]), ct);
        await mails.SendAsync(buyer, new([imported.Id], initialPreview.Fingerprint, "key-skip-vendor-01", null), ct);
        var sent = Assert.Single((await items.ListAsync(buyer, Query(), 1, 20, 0, ct)).List);
        Assert.Equal("SENT", sent.SendStatus);

        // Reassign to vendor B -> item becomes PENDING_NOTICE.
        var moved = await items.UpdateAsync(buyer, sent.Id, new("2026-11-04", vendorB.Id, null, null, "NORMAL", sent.UpdatedAt), ct);
        Assert.Equal("PENDING_NOTICE", moved.SendStatus);

        // Skip notice: clears marks, sets SENT, and aligns notified_vendor_id to vendor B.
        var skipped = Assert.Single((await items.SkipNoticeAsync(buyer, new([new OutsourceItemVersion(moved.Id, moved.UpdatedAt)]), ct)).Items);
        Assert.Equal("SENT", skipped.SendStatus);
        Assert.Empty(skipped.ChangedFields ?? []);
        await using (var connection = await database.Database.OpenAsync(ct))
        {
            var row = await connection.QuerySingleAsync<(ulong? NotifiedVendorId, string SendStatus)>(
                "SELECT notified_vendor_id AS NotifiedVendorId, send_status AS SendStatus FROM outsource_items WHERE id=@id",
                new { id = moved.Id });
            Assert.Equal(((ulong?)vendorB.Id, "SENT"), (row.NotifiedVendorId, row.SendStatus));
        }

        // Subsequent mail preview must target vendor B only and emit no surprise withdrawal to vendor A.
        var nextPreview = await mails.PreviewAsync(buyer, new([moved.Id]), ct);
        Assert.Equal(["NOTICE:" + vendorB.Id], nextPreview.Mails.Select(x => x.Key));
    }

    private static OutsourceItemQuery Query() => new(null, null, null, null, null, null, null, false);
}
