using System.Net;
using Yf.Api.Tests.Oem;

namespace Yf.Api.Tests;

public sealed partial class AnnouncementAcceptanceTests
{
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
}
