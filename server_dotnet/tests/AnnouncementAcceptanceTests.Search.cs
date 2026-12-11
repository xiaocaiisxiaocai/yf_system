using Yf.Api.Tests.Oem;

namespace Yf.Api.Tests;

public sealed partial class AnnouncementAcceptanceTests
{
    [Fact]
    public async Task SearchMatchesEveryWordInTitleBodyOrDepartmentAndFiltersByIssuerAndDay()
    {
        await w.EnsureAsync(Ct);
        var id = await Publish(w.Author, "Zebra crossing rules", "ALL", companies: [w.Company]);

        // Words may come in any order and from the body ("Notice: ..."); every word must match somewhere.
        foreach (var keyword in new[] { "rules zebra", "notice crossing", "zebra crossing rules" })
            Assert.Contains(id, Ids(await List(w.OtherStaff, Internal, keyword)));
        Assert.DoesNotContain(id, Ids(await List(w.OtherStaff, Internal, "zebra giraffe")));
        Assert.Contains(id, Ids(await List(w.Author, Manage, "notice zebra")));

        var page = await w.OtherStaff.GetAsync($"{Internal}?keyword=zebra&page=1&pageSize=100", Ct).Ok();
        var department = page["list"]!.AsArray().Single(row => row!.Id() == id)!["departmentName"]!.GetValue<string>();
        Assert.Contains(department, page["departments"]!.AsArray().Select(name => name!.GetValue<string>()));
        var byDepartment = await w.OtherStaff.GetAsync(
            $"{Internal}?keyword=zebra&department={Uri.EscapeDataString(department)}&page=1&pageSize=100", Ct).Ok();
        Assert.Contains(id, Ids(byDepartment));
        var otherDepartment = await w.OtherStaff.GetAsync($"{Internal}?keyword=zebra&department=nobody&page=1&pageSize=100", Ct).Ok();
        Assert.DoesNotContain(id, Ids(otherDepartment));

        // Business days are UTC+8: today's announcement is inside today's range and outside yesterday's.
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        var day = $"publishedFrom={today:yyyy-MM-dd}&publishedTo={today:yyyy-MM-dd}";
        Assert.Contains(id, Ids(await w.OtherStaff.GetAsync($"{Internal}?keyword=zebra&{day}&page=1&pageSize=100", Ct).Ok()));
        Assert.Contains(id, Ids(await w.Author.GetAsync($"{Manage}?keyword=zebra&{day}&page=1&pageSize=100", Ct).Ok()));
        var yesterday = today.AddDays(-1);
        Assert.DoesNotContain(id, Ids(await w.OtherStaff.GetAsync(
            $"{Internal}?keyword=zebra&publishedFrom={yesterday:yyyy-MM-dd}&publishedTo={yesterday:yyyy-MM-dd}&page=1&pageSize=100", Ct).Ok()));
        await w.OtherStaff.GetAsync($"{Internal}?publishedFrom={today:yyyy-MM-dd}&publishedTo={yesterday:yyyy-MM-dd}", Ct)
            .Status(System.Net.HttpStatusCode.BadRequest);
    }
}
