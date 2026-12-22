using System.Net;
using Dapper;

namespace Yf.Api.Tests.Oem;

public sealed class OemIdentitySessionTests
{
    [Fact(Timeout = 180_000)]
    public async Task ConcurrentLoginsEnforceTheSharedPerAccountSessionCap()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct, args =>
        {
            args.Add("--App:MaxActiveSessionsPerUser=2");
            args.Add("--App:AbsoluteSessionLifetimeDays=30");
        });
        var admin = await host.LoginAdminAsync(ct);
        var companyId = (await admin.PostAsync("/api/v1/oem/companies", new { name = "并发会话厂商" }, ct).Ok()).Id();
        var accountId = (await admin.PostAsync($"/api/v1/oem/companies/{companyId}/accounts", new
        {
            employeeNo = "session_vendor",
            password = "Vendor#2026",
        }, ct).Ok()).Id();

        // Create the clients before starting the requests because the host tracks clients
        // in a non-concurrent collection. The account row lock must serialize the logins.
        var clients = Enumerable.Range(0, 4).Select(_ => host.Anonymous()).ToArray();
        await Task.WhenAll(clients.Select(async client =>
        {
            var login = await client.PostAsync("/api/v1/oem/auth/login",
                new { employeeNo = "session_vendor", password = "Vendor#2026" }, ct).Ok();
            client.Bearer(login["accessToken"]!.GetValue<string>());
        }));

        await using var connection = await host.OpenAsync(ct);
        var activeFamilies = await connection.ExecuteScalarAsync<int>("""
            SELECT COUNT(DISTINCT session_id)
            FROM oem_refresh_tokens
            WHERE account_id=@accountId AND revoked=0
              AND expires_at>UTC_TIMESTAMP(3) AND session_expires_at>UTC_TIMESTAMP(3)
            """, new { accountId });
        Assert.Equal(2, activeFamilies);

        var results = await Task.WhenAll(clients.Select(client => client.GetAsync("/api/v1/oem/auth/me", ct)));
        Assert.Equal(2, results.Count(result => result.Status == HttpStatusCode.OK));
        Assert.Equal(2, results.Count(result => result.Status == HttpStatusCode.Unauthorized));
    }

    [Fact(Timeout = 180_000)]
    public async Task RefreshInheritsAndCannotOutliveTheSessionFamilyDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct, args =>
        {
            args.Add("--App:RefreshTtlDays=7");
            args.Add("--App:AbsoluteSessionLifetimeDays=30");
        });
        var admin = await host.LoginAdminAsync(ct);
        var companyId = (await admin.PostAsync("/api/v1/oem/companies", new { name = "绝对期限厂商" }, ct).Ok()).Id();
        var accountId = (await admin.PostAsync($"/api/v1/oem/companies/{companyId}/accounts", new
        {
            employeeNo = "deadline_vendor",
            password = "Vendor#2026",
        }, ct).Ok()).Id();
        var vendor = await host.LoginOemAsync("deadline_vendor", "Vendor#2026", ct);

        await using var connection = await host.OpenAsync(ct);
        await connection.ExecuteAsync("""
            UPDATE oem_refresh_tokens
            SET session_expires_at=DATE_ADD(UTC_TIMESTAMP(3), INTERVAL 10 MINUTE),
                expires_at=DATE_ADD(UTC_TIMESTAMP(3), INTERVAL 10 MINUTE)
            WHERE account_id=@accountId AND revoked=0
            """, new { accountId });
        var family = await connection.QuerySingleAsync<RefreshState>("""
            SELECT session_id SessionId,session_expires_at SessionExpiresAt
            FROM oem_refresh_tokens WHERE account_id=@accountId AND revoked=0
            """, new { accountId });

        await vendor.PostAsync("/api/v1/oem/auth/refresh", null, ct).Ok();
        var rotated = await connection.QuerySingleAsync<RefreshState>("""
            SELECT session_id SessionId,session_expires_at SessionExpiresAt,expires_at ExpiresAt
            FROM oem_refresh_tokens WHERE account_id=@accountId AND revoked=0
            """, new { accountId });
        Assert.Equal(family.SessionId, rotated.SessionId);
        Assert.Equal(family.SessionExpiresAt, rotated.SessionExpiresAt);
        Assert.True(rotated.ExpiresAt <= rotated.SessionExpiresAt);

        // A still-unexpired token cannot revive a family whose absolute deadline passed.
        await connection.ExecuteAsync("""
            UPDATE oem_refresh_tokens
            SET session_expires_at=DATE_SUB(UTC_TIMESTAMP(3), INTERVAL 1 SECOND),
                expires_at=DATE_ADD(UTC_TIMESTAMP(3), INTERVAL 1 DAY)
            WHERE account_id=@accountId AND revoked=0
            """, new { accountId });
        await vendor.PostAsync("/api/v1/oem/auth/refresh", null, ct).Status(HttpStatusCode.Unauthorized);
        await vendor.GetAsync("/api/v1/oem/auth/me", ct).Status(HttpStatusCode.Unauthorized);
    }

    [Theory(Timeout = 180_000)]
    [InlineData("INSERT INTO outsource_items(work_order_no,serial_no,outsource_date,vendor_id,status,created_by) VALUES('KEEP-1',1,'2026-12-01',@companyId,'NORMAL',@userId)")]
    [InlineData("INSERT INTO outsource_items(work_order_no,serial_no,outsource_date,vendor_id,status,modified_by) VALUES('KEEP-2',2,'2026-12-01',@companyId,'NORMAL',@userId)")]
    [InlineData("INSERT INTO outsource_vendor_contact_sheets(vendor_id,header_note,vendor_header_note,version,updated_by,updated_at) VALUES(@companyId,'','',1,@userId,UTC_TIMESTAMP(3))")]
    public async Task AnAccountWithOutsourcingHistoryCannotBeDeleted(string record)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "历史厂商", "history_vendor", ct);
        var companyId = await host.CompanyIdOfAsync("history_vendor", ct);
        var userId = await host.CreateInternalUserAsync("outsource_history_user", "History#2026", ["dashboard"], null, ct);
        await using var connection = await host.OpenAsync(ct);
        await connection.ExecuteAsync(record, new { userId, companyId });
        await admin.DeleteAsync($"/api/v1/admin/users/{userId}", ct).Status(HttpStatusCode.BadRequest);
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM users WHERE id=@userId", new { userId }));
        // Only that record held the account back.
        await connection.ExecuteAsync("DELETE FROM outsource_items; DELETE FROM outsource_vendor_contact_sheets;");
        await admin.DeleteAsync($"/api/v1/admin/users/{userId}", ct).Ok();
    }

    [Fact(Timeout = 180_000)]
    public async Task InternalRecipientWithOnlyOemMailHistoryCanBeDeletedAndKeepsTheHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var userId = await host.CreateInternalUserAsync(
            "mail_history_user", "MailUser#2026", ["dashboard"], null, ct);
        await using var connection = await host.OpenAsync(ct);
        await connection.ExecuteAsync("""
            INSERT INTO email_outbox(
                event_type,recipient_email,subject,body,status,retry_count,
                recipient_realm,recipient_account_id)
            VALUES('OEM_APPROVAL_PENDING','mail-history@example.invalid','ODM/OEMA历史','历史','SENT',0,'internal',@userId),
                  ('OEM_APPROVAL_PENDING','mail-history@example.invalid','ODM/OEMA待发','待发','PENDING',0,'internal',@userId)
            """, new { userId });

        // Mail records are logs, not business references: delivered mail stays, undelivered mail is cancelled.
        await admin.DeleteAsync($"/api/v1/admin/users/{userId}", ct).Ok();

        Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM users WHERE id=@userId", new { userId }));
        Assert.Equal(["CANCELLED", "SENT"], (await connection.QueryAsync<string>(
            "SELECT status FROM email_outbox WHERE recipient_account_id=@userId ORDER BY status", new { userId })).ToArray());
    }

    private sealed class RefreshState
    {
        public string SessionId { get; init; } = "";
        public DateTime SessionExpiresAt { get; init; }
        public DateTime ExpiresAt { get; init; }
    }
}
