using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using static Yf.Api.Tests.Oem.OemTransferFlowTests;

namespace Yf.Api.Tests.Oem;

/// <summary>The internal sender takes back a transfer that no approver has approved yet.</summary>
public sealed class OemTransferWithdrawTests
{
    private const string Transfers = "/api/v1/oem/transfers";

    private static string Lifecycle(JsonNode detail) => detail["summary"]!["lifecycleStatus"]!.GetValue<string>();

    private static async Task<JsonNode> SendAsync(OutboundWorld world, string name, CancellationToken ct)
    {
        var draft = await world.Sender.PostAsync(Transfers, new { oemCompanyId = world.CompanyId, outsourceItemId = world.OutsourceItemId }, ct).Ok();
        var id = TransferId(draft);
        await world.Host.UploadAsync(world.Sender, id, name, OemTestHost.Pdf(name), ct);
        draft = await world.Sender.GetAsync($"{Transfers}/{id}", ct).Ok();
        return await world.Sender.PostAsync($"{Transfers}/{id}/send", new { version = Version(draft) }, ct).Ok();
    }

    [Fact(Timeout = 240_000)]
    public async Task CreateAloneAllowsSubmissionButNeitherDraftDeletionNorWithdrawal()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        await host.CreateInternalUserAsync("submit_only", "OnlySubmit#2026", ["oem:transfer_create"], world.Org.Section, ct);
        var sender = await host.LoginInternalAsync("submit_only", "OnlySubmit#2026", ct);
        var draft = await sender.PostAsync(Transfers, new { outsourceItemId = world.OutsourceItemId }, ct).Ok();
        var id = TransferId(draft);
        Assert.True(draft["capabilities"]!["canSend"]!.GetValue<bool>());
        Assert.False(draft["capabilities"]!["canDelete"]!.GetValue<bool>());
        await sender.DeleteAsync($"{Transfers}/{id}?version={Version(draft)}", ct).Status(HttpStatusCode.Forbidden);
        await host.UploadAsync(sender, id, "submit.pdf", OemTestHost.Pdf("submit"), ct);
        var latest = await sender.GetAsync($"{Transfers}/{id}", ct).Ok();
        var sent = await sender.PostAsync($"{Transfers}/{id}/send", new { version = Version(latest) }, ct).Ok();
        Assert.Equal("SEALED", Lifecycle(sent));
        Assert.False(sent["capabilities"]!["canWithdraw"]!.GetValue<bool>());
        await sender.PostAsync($"{Transfers}/{id}/withdraw", new { version = Version(sent) }, ct).Status(HttpStatusCode.Forbidden);
    }

    [Fact(Timeout = 240_000)]
    public async Task SenderWithdrawsWhileFilesAreStillBeingChecked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var sent = await SendAsync(world, "drawing.pdf", ct);
        var id = TransferId(sent);
        Assert.Equal("SEALED", Lifecycle(sent));
        Assert.True(sent["capabilities"]!["canWithdraw"]!.GetValue<bool>());
        var leaderView = await world.Leader.GetAsync($"{Transfers}/{id}", ct).Ok();
        Assert.False(leaderView["capabilities"]!["canWithdraw"]!.GetValue<bool>());

        var withdrawn = await world.Sender.PostAsync($"{Transfers}/{id}/withdraw", new { version = Version(sent) }, ct).Ok();
        Assert.Equal("CANCELLED", Lifecycle(withdrawn));
        Assert.Equal("发送人撤回", withdrawn["closedReason"]!.GetValue<string>());
        Assert.False(withdrawn["capabilities"]!["canWithdraw"]!.GetValue<bool>());

        // The flow is closed: the approver has nothing to decide and the vendor never saw the transfer.
        await host.RunOemJobsAsync(ct);
        Assert.Empty((await world.Leader.GetAsync("/api/v1/oem/approvals/pending", ct).Ok())["list"]!.AsArray());
        Assert.Empty((await world.Vendor.GetAsync(Transfers, ct).Ok())["list"]!.AsArray());
        await using var conn = await host.OpenAsync(ct);
        var key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_TRANSFER_WITHDRAW' AND target_id=@id", new { id = key }));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_TRANSFER_CANCEL' AND target_id=@id", new { id = key }));

        // A withdrawn transfer cannot be withdrawn again.
        await world.Sender.PostAsync($"{Transfers}/{id}/withdraw", new { version = Version(withdrawn) }, ct).Status(HttpStatusCode.Conflict);
    }

    [Fact(Timeout = 240_000)]
    public async Task SenderWithdrawsWhileTheApproverHasNotDecided()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var sent = await SendAsync(world, "drawing.pdf", ct);
        var id = TransferId(sent);
        await host.RunOemJobsAsync(ct);
        var pending = Assert.Single((await world.Leader.GetAsync("/api/v1/oem/approvals/pending", ct).Ok())["list"]!.AsArray())!;
        var current = await world.Sender.GetAsync($"{Transfers}/{id}", ct).Ok();

        await world.Sender.PostAsync($"{Transfers}/{id}/withdraw", new { version = Version(current) + 5 }, ct).Status(HttpStatusCode.Conflict, 40903);
        var withdrawn = await world.Sender.PostAsync($"{Transfers}/{id}/withdraw", new { version = Version(current) }, ct).Ok();
        Assert.Equal("CANCELLED", Lifecycle(withdrawn));

        // The approver's task is gone: deciding it now fails and nothing is released.
        await world.Leader.PostAsync($"/api/v1/oem/approvals/{pending.Id("taskId")}/approve",
            new { version = pending["version"]!.GetValue<ulong>() }, ct).Status(HttpStatusCode.Conflict);
        Assert.Empty((await world.Vendor.GetAsync(Transfers, ct).Ok())["list"]!.AsArray());
    }

    [Fact(Timeout = 240_000)]
    public async Task WithdrawIsRefusedAfterApprovalAndForOtherPeopleAndDrafts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);

        // A draft is not in approval yet; it is deleted, not withdrawn.
        var draft = await world.Sender.PostAsync(Transfers, new { oemCompanyId = world.CompanyId, outsourceItemId = world.OutsourceItemId }, ct).Ok();
        await world.Sender.PostAsync($"{Transfers}/{TransferId(draft)}/withdraw", new { version = Version(draft) }, ct).Status(HttpStatusCode.Conflict);

        var sent = await SendAsync(world, "released.pdf", ct);
        var id = TransferId(sent);
        // Someone else cannot withdraw it: without sending rights the call is refused, with them it is not their transfer.
        await world.Leader.PostAsync($"{Transfers}/{id}/withdraw", new { version = Version(sent) }, ct).Status(HttpStatusCode.Forbidden);
        await world.Admin.PostAsync($"{Transfers}/{id}/withdraw", new { version = Version(sent) }, ct).Status(HttpStatusCode.NotFound);
        await world.Vendor.PostAsync($"{Transfers}/{id}/withdraw", new { version = Version(sent) }, ct).Status(HttpStatusCode.Forbidden);

        await host.RunOemJobsAsync(ct);
        var task = Assert.Single((await world.Leader.GetAsync("/api/v1/oem/approvals/pending", ct).Ok())["list"]!.AsArray())!;
        var released = await world.Leader.PostAsync($"/api/v1/oem/approvals/{task.Id("taskId")}/approve",
            new { version = task["version"]!.GetValue<ulong>() }, ct).Ok();
        Assert.Equal("RELEASED", Lifecycle(released));
        Assert.False(released["capabilities"]!["canWithdraw"]!.GetValue<bool>());
        var after = await world.Sender.GetAsync($"{Transfers}/{id}", ct).Ok();
        await world.Sender.PostAsync($"{Transfers}/{id}/withdraw", new { version = Version(after) }, ct).Status(HttpStatusCode.Conflict);
    }
}
