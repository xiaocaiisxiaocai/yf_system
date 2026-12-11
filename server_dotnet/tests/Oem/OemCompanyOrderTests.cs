using System.Net;
using System.Text.Json.Nodes;

namespace Yf.Api.Tests.Oem;

/// <summary>The vendor order set on the directory drives every vendor list (outsourcing, transfers, announcements).</summary>
public sealed class OemCompanyOrderTests
{
    [Fact(Timeout = 180_000)]
    public async Task ReorderedVendorsListInThatOrderEverywhereAndNewVendorsGoLast()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var a = (await admin.PostAsync("/api/v1/oem/companies", new { name = "排序甲" }, ct).Ok()).Id();
        var b = (await admin.PostAsync("/api/v1/oem/companies", new { name = "排序乙" }, ct).Ok()).Id();
        var c = (await admin.PostAsync("/api/v1/oem/companies", new { name = "排序丙" }, ct).Ok()).Id();
        static ulong[] Ids(JsonNode node) => node.AsArray().Select(row => row!.Id()).ToArray();
        ulong[] Ours(ulong[] ids) => ids.Where(id => id == a || id == b || id == c).ToArray();

        // Created in order, so they list in creation order.
        var initial = Ids(await admin.GetAsync("/api/v1/oem/companies/order", ct).Ok());
        Assert.Equal([a, b, c], Ours(initial));

        var reordered = initial.Where(id => id != c).Prepend(c).ToArray();
        var saved = Ids(await admin.PutAsync("/api/v1/oem/companies/order", new { ids = reordered }, ct).Ok());
        Assert.Equal(reordered, saved);
        Assert.Equal([c, a, b], Ours(Ids((await admin.GetAsync("/api/v1/oem/companies?pageSize=100", ct).Ok())["list"]!)));
        Assert.Equal([c, a, b], Ours(Ids(await admin.GetAsync("/api/v1/oem/company-options", ct).Ok())));
        Assert.Equal([c, a, b], Ours(Ids(await admin.GetAsync("/api/v1/outsource/settings/vendors", ct).Ok())));
        Assert.Equal([c, a, b], Ours(Ids((await admin.GetAsync("/api/v1/announcements/manage/options", ct).Ok())["companies"]!)));

        // A new vendor goes last; an order that misses it is stale and refused.
        var d = (await admin.PostAsync("/api/v1/oem/companies", new { name = "排序丁" }, ct).Ok()).Id();
        Assert.Equal(d, Ids(await admin.GetAsync("/api/v1/oem/companies/order", ct).Ok()).Last());
        await admin.PutAsync("/api/v1/oem/companies/order", new { ids = reordered }, ct).Status(HttpStatusCode.Conflict, 40903);
        await admin.PutAsync("/api/v1/oem/companies/order", new { ids = reordered.Append(d).Append(d).ToArray() }, ct)
            .Status(HttpStatusCode.BadRequest);
    }
}
