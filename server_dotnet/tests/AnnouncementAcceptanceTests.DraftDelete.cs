using System.Net;
using Yf.Api.Tests.Oem;

namespace Yf.Api.Tests;

public sealed partial class AnnouncementAcceptanceTests
{
    [Fact]
    public async Task WithdrawalAndDeletionAreIndependentAndDeletingAnOwnDraftOnlyNeedsPublish()
    {
        await w.EnsureAsync(Ct);
        const string account = "ann_delete_split";
        var author = await w.Staff(account, w.Department, ["announcement:publish"], Ct);
        var draft = await author.PostAsync(Manage, Draft("Draft held by author", "OWN", null), Ct).Ok();
        await author.DeleteAsync($"{Manage}/{draft.Id()}", Ct).Ok();
        var id = await Publish(author, "Withdraw only", externalScope: null);
        await w.SetGrant(account, "announcement:publish", false, Ct);
        await w.SetGrant(account, "announcement:withdraw", true, Ct);
        await author.PostAsync($"{Manage}/{id}/withdraw", null, Ct).Ok();
        var row = await author.GetAsync($"{Manage}/{id}", Ct).Ok();
        Assert.False(row["canDelete"]!.GetValue<bool>());
        var denied = await author.DeleteAsync($"{Manage}/{id}", Ct).Status(HttpStatusCode.Forbidden);
        Assert.Equal("没有删除已下架公告的权限", denied.Json!["message"]!.GetValue<string>());
        await w.SetGrant(account, "announcement:withdraw", false, Ct);
        await w.SetGrant(account, "announcement:delete", true, Ct);
        var visible = (await author.GetAsync(Manage, Ct).Ok())["list"]!.AsArray().Single()!;
        Assert.Equal(id, visible.Id());
        Assert.True(visible["canDelete"]!.GetValue<bool>());
        await author.DeleteAsync($"{Manage}/{id}", Ct).Ok();
    }

    [Fact]
    public async Task DraftsCanBeDeletedOnlyByTheirAuthorAndPublishedRowsMustBeWithdrawn()
    {
        await w.EnsureAsync(Ct);
        var draft = await w.Author.PostAsync(Manage, Draft("Draft to delete", "OWN", "SELECTED", companies: [w.Company]), Ct).Ok();
        var id = draft.Id();
        // Someone else's draft is neither visible nor deletable, and a stale version is refused without deleting.
        await Denied(w.Peer.DeleteAsync($"{Manage}/{id}", Ct));
        await w.Author.DeleteAsync($"{Manage}/{id}?version={draft.Id("version") + 1}", Ct).Status(HttpStatusCode.Conflict);
        await w.Author.GetAsync($"{Manage}/{id}", Ct).Ok();

        await w.Author.DeleteAsync($"{Manage}/{id}?version={draft.Id("version")}", Ct).Ok();
        await w.Author.GetAsync($"{Manage}/{id}", Ct).Status(HttpStatusCode.NotFound);
        await w.Author.DeleteAsync($"{Manage}/{id}", Ct).Status(HttpStatusCode.NotFound);

        var published = await Publish(w.Author, "Published stays", companies: [w.Company]);
        await w.Author.DeleteAsync($"{Manage}/{published}", Ct).Status(HttpStatusCode.Conflict);
        await Visible(w.Vendor, External, published, "Published stays");
    }

    [Fact]
    public async Task WithdrawnAnnouncementsAreDeletedByTheirPublisherOrAnAdministratorAndDraftsStayOutOfTheList()
    {
        await w.EnsureAsync(Ct);
        var mine = await Publish(w.Author, "Withdrawn mine", companies: [w.Company]);
        var staged = await w.Author.PostAsync(Manage, Draft("Hidden staging draft", "OWN", "SELECTED", companies: [w.Company]), Ct).Ok();
        // The unpublished staging row is not listed and not offered as a status filter; published rows must be withdrawn first.
        var list = await w.Author.GetAsync($"{Manage}?keyword={Uri.EscapeDataString("Hidden staging")}", Ct).Ok();
        Assert.Empty(list["list"]!.AsArray());
        await w.Author.GetAsync($"{Manage}?status=DRAFT", Ct).Status(HttpStatusCode.BadRequest);
        await w.Author.DeleteAsync($"{Manage}/{mine}", Ct).Status(HttpStatusCode.Conflict);

        await w.Author.PostAsync($"{Manage}/{mine}/withdraw", null, Ct).Ok();
        var row = (await w.Author.GetAsync($"{Manage}?keyword={Uri.EscapeDataString("Withdrawn mine")}", Ct).Ok())["list"]!.AsArray().Single()!;
        Assert.True(row["canDelete"]!.GetValue<bool>());
        await Denied(w.Peer.DeleteAsync($"{Manage}/{mine}", Ct));
        await w.Author.DeleteAsync($"{Manage}/{mine}", Ct).Ok();
        await w.Author.GetAsync($"{Manage}/{mine}", Ct).Status(HttpStatusCode.NotFound);

        var others = await Publish(w.Author, "Withdrawn for admin", companies: [w.Company]);
        await w.Author.PostAsync($"{Manage}/{others}/withdraw", null, Ct).Ok();
        await Denied(w.Peer.DeleteAsync($"{Manage}/{others}", Ct));
        await w.Admin.DeleteAsync($"{Manage}/{others}", Ct).Ok();
        await w.Author.GetAsync($"{Manage}/{others}", Ct).Status(HttpStatusCode.NotFound);
        await w.Author.DeleteAsync($"{Manage}/{staged.Id()}", Ct).Ok();
    }
}
