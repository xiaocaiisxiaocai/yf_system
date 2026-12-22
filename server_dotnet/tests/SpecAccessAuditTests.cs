using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Maintenance;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Tests;

public sealed class SpecAccessAuditTests
{
    [Theory]
    [InlineData("&entryId=1")]
    [InlineData("&archiveVersion=v1")]
    [InlineData("&entryId=-1&archiveVersion=v1")]
    public void MemberReadFilterRequiresAValidVersionAndEntry(string parameters)
    {
        using var db = new YfDbContext(new DbContextOptionsBuilder<YfDbContext>()
            .UseMySql("Server=127.0.0.1;Database=offline", EfDb.ServerVersion).Options);
        var request = new DefaultHttpContext().Request;
        request.QueryString = new("?action=OEM_SPEC&itemId=99&fileId=10" + parameters);
        Assert.Equal(400, Assert.Throws<ApiException>(() => OemAuditQueryService.FilterAuditFields(db.AuditLogs, request)).Status);
    }

    [Fact(Timeout = 180_000)]
    public async Task ArchiveListingAndMembersHaveSeparateReceiptsAndNoRawArchiveStream()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("spec_entries", ct);
        await database.InitializeAsync(ct);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new SpecAccessAudit(factory, new AuditService([]), new SpecTransferGuard(new()));
        var actor = new OemAccountActor(42, "V42", 7, "session");
        var http = new DefaultHttpContext();
        var version = new string('A', 64);
        var previous = new string('B', 64);
        var archive = new OutsourceFunctionSpecContent("unused", "图纸.rar", "application/vnd.rar",
            Version: version, SpecificationName: "sample", WorkOrderNo: "W1");
        foreach (var name in new[] { "图纸.rar", "图纸.ZIP", "图纸.7z" })
        {
            var denied = await Assert.ThrowsAsync<ApiException>(() => audit.OpenAsync(http, actor, 99, 10,
                () => Task.FromResult(archive with { FileName = name }), ct));
            Assert.Equal(403, denied.Status);
            Assert.False(http.Response.Headers.ContainsKey("X-Spec-Ticket"));
        }

        async Task ReportRenderedAsync()
        {
            var ticket = http.Response.Headers["X-Spec-Ticket"].ToString();
            Assert.NotEmpty(ticket);
            await audit.ReportAsync(actor, 99, 10, new("preview", "success", ticket), ct);
            http.Response.Headers.Remove("X-Spec-Ticket");
        }

        var listing = new SpecArchiveResponse(version, []);
        Assert.Same(listing, await audit.ArchiveAsync(http, actor, 99, 10, () => Task.FromResult((archive, listing, false)), ct));
        Assert.False(http.Response.Headers.ContainsKey("X-Spec-Ticket"));
        Assert.Same(listing, await audit.ArchiveAsync(http, actor, 99, 10, () => Task.FromResult((archive, listing, true)), ct));
        await ReportRenderedAsync();
        foreach (var (entryId, hash) in new[] { (1, version), (1, version), (2, version), (1, previous) })
        {
            var directory = Directory.CreateTempSubdirectory("yf-spec-entry-").FullName;
            try
            {
                var path = Path.Combine(directory, "render.pdf");
                await File.WriteAllTextAsync(path, "sample", ct);
                var member = new OutsourceFunctionSpecContent(path, "render.pdf", "application/pdf", WorkOrderNo: "W1",
                    OriginalFileName: $"图纸.rar/目录{entryId}/render.pdf", EntryId: entryId, ArchiveVersion: hash, TemporaryDirectory: directory);
                var result = await audit.OpenAsync(http, actor, 99, 10, () => Task.FromResult(member), ct);
                Assert.Equal(6, await DeliverAsync(http, result));
                Assert.False(Directory.Exists(directory));
                await ReportRenderedAsync();
            }
            finally { SpecArchiveService.DeleteTemporary(directory); }
        }
        var missing = Directory.CreateTempSubdirectory("yf-spec-entry-").FullName;
        var unavailable = new OutsourceFunctionSpecContent(Path.Combine(missing, "missing.pdf"), "missing.pdf",
            "application/pdf", EntryId: 1, ArchiveVersion: version, TemporaryDirectory: missing);
        await Assert.ThrowsAsync<FileNotFoundException>(() => audit.OpenAsync(http, actor, 99, 10, () => Task.FromResult(unavailable), ct));
        Assert.False(Directory.Exists(missing));

        await using var db = await factory.CreateDbContextAsync(ct);
        async Task<OemPageResponse<OemAuditLogResponse>> Reads(string query)
        {
            var request = new DefaultHttpContext().Request;
            request.QueryString = new("?action=OEM_SPEC" + query);
            var filtered = OemAuditQueryService.FilterAuditFields(db.AuditLogs, request);
            return await OemAuditQueryService.SpecificationReadsAsync(filtered, 1, 10, 0, ct);
        }
        const string parent = "&itemId=99&fileId=10";
        Assert.Equal(4UL, (await Reads("")).Total);
        Assert.Equal("图纸.rar", Assert.Single((await Reads(parent)).List).Detail!.Value.GetProperty("fileName").GetString());
        var selected = await Reads(parent + "&entryId=1&archiveVersion=" + version);
        Assert.Equal("图纸.rar/目录1/render.pdf", Assert.Single(selected.List).Detail!.Value.GetProperty("fileName").GetString());
        Assert.Empty((await Reads(parent + "&entryId=2&archiveVersion=" + previous)).List);
    }

    /// <summary>Sends the guarded stream, which closes the file and frees its slot; returns the delivered bytes.</summary>
    private static async Task<long> DeliverAsync(HttpContext http, IResult result)
    {
        using var body = new MemoryStream();
        http.RequestServices = SpecTransferGuardTests.Services;
        http.Response.Body = body;
        await Assert.IsType<Yf.Api.Modules.Files.GuardedFileResult>(result).ExecuteAsync(http);
        return body.Length;
    }

    [Fact]
    public void RecordFiltersTranslateToMySqlWithoutReadingUnrelatedJsonFields()
    {
        using var db = new YfDbContext(new DbContextOptionsBuilder<YfDbContext>()
            .UseMySql("Server=127.0.0.1;Database=offline", EfDb.ServerVersion).Options);
        var request = new DefaultHttpContext().Request;
        request.QueryString = new("?action=OEM_SPEC&actorName=V42&workOrderNo=W1&vendorName=test");
        var sql = Yf.Api.Modules.Oem.Maintenance.OemAuditQueryService.FilterAuditFields(db.AuditLogs, request).ToQueryString();
        foreach (var name in new[] { "$.actorName", "$.vendorName", "$.workOrderNo", "employee_no", "JSON_EXTRACT" })
            Assert.Contains(name, sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 180_000)]
    public async Task FileTicketBindsActorItemAndVersionAndDeduplicatesBrowserReports()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("spec_access", ct);
        await database.InitializeAsync(ct);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new SpecAccessAudit(factory, new AuditService([]), new SpecTransferGuard(new()));
        var actor = new OemAccountActor(42, "V42", 7, "session");
        var other = new InternalOemActor(new CurrentUser(42, "E42", UserTypes.Internal, null), "internal");
        var http = new DefaultHttpContext();
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "test", ct);
            var content = new OutsourceFunctionSpecContent(path, "sample.pdf", "application/pdf",
                Version: "v1", SpecificationName: "sample", WorkOrderNo: "W1");
            var result = await audit.OpenAsync(http, actor, 99, 10, () => Task.FromResult(content), ct);
            await DeliverAsync(http, result);
            var ticket = http.Response.Headers["X-Spec-Ticket"].ToString();
            var report = new SpecEventRequest("preview", "success", ticket);
            await Assert.ThrowsAsync<ApiException>(() => audit.ReportAsync(other, 99, 10, report, ct));
            await Assert.ThrowsAsync<ApiException>(() => audit.ReportAsync(actor, 100, 10, report, ct));
            await Assert.ThrowsAsync<ApiException>(() => audit.ReportAsync(actor, 99, 11, report, ct));
            await Assert.ThrowsAsync<ApiException>(() => audit.ReportAsync(actor, 99, 10, report with { Ticket = "0" + ticket }, ct));
            await Task.WhenAll(audit.ReportAsync(actor, 99, 10, report, ct), audit.ReportAsync(actor, 99, 10, report, ct));
            await Assert.ThrowsAsync<ApiException>(() => audit.ReportAsync(actor, 99, 10, report with { Action = "download" }, ct));
            await Assert.ThrowsAsync<ApiException>(() => audit.OpenAsync(http, other, 99, 10, () => throw ApiException.Forbidden(), ct));
            await using var db = await factory.CreateDbContextAsync(ct);
            var logs = await db.AuditLogs.Where(x => x.Action.StartsWith("OEM_SPEC_")).OrderBy(x => x.Id).ToArrayAsync(ct);
            Assert.Equal(["OEM_SPEC_OPEN", "OEM_SPEC_PREVIEW", "OEM_SPEC_OPEN"], logs.Select(x => x.Action));
            var filter = new DefaultHttpContext().Request;
            filter.QueryString = new("?action=OEM_SPEC_PREVIEW&actorName=V42&workOrderNo=W1");
            var matched = await Yf.Api.Modules.Oem.Maintenance.OemAuditQueryService.FilterAuditFields(db.AuditLogs, filter).SingleAsync(ct);
            Assert.Equal(logs[1].Id, matched.Id);
            Assert.Null(logs[1].UserId);
            Assert.Equal(actor.Id, logs[1].ActorAccountId);
            Assert.Equal(other.Id, logs[2].UserId);
            using var detail = JsonDocument.Parse(logs[1].Detail!);
            Assert.Equal("v1", detail.RootElement.GetProperty("version").GetString());
            Assert.Equal("W1", detail.RootElement.GetProperty("workOrderNo").GetString());
            Assert.Equal("sample.pdf", detail.RootElement.GetProperty("fileName").GetString());
            Assert.DoesNotContain(ticket, logs[0].Detail!);
            foreach (var outcome in new[] { "success", "failure" })
            {
                var opened = await audit.OpenAsync(http, actor, 99, 10, () => Task.FromResult(content), ct);
                await DeliverAsync(http, opened);
                await audit.ReportAsync(actor, 99, 10, new("preview", outcome, http.Response.Headers["X-Spec-Ticket"].ToString()), ct);
            }
            filter.QueryString = new("?action=OEM_SPEC&itemId=99&fileId=0");
            Assert.Empty(await Yf.Api.Modules.Oem.Maintenance.OemAuditQueryService.FilterAuditFields(db.AuditLogs, filter).ToArrayAsync(ct));
            filter.QueryString = new("?action=OEM_SPEC&itemId=99&fileId=10");
            var scoped = Yf.Api.Modules.Oem.Maintenance.OemAuditQueryService.FilterAuditFields(db.AuditLogs, filter);
            var reads = await Yf.Api.Modules.Oem.Maintenance.OemAuditQueryService.SpecificationReadsAsync(scoped, 1, 1, 0, ct);
            Assert.Equal(1UL, reads.Total);
            var reader = Assert.Single(reads.List);
            Assert.Equal(actor.Id, reader.ActorId);
            var summary = reader.Detail!.Value;
            Assert.Equal(logs[1].CreatedAt, summary.GetProperty("firstReadAt").GetDateTime());
            Assert.True(summary.GetProperty("lastReadAt").GetDateTime() >= logs[1].CreatedAt);
            Assert.Equal(2, summary.GetProperty("readCount").GetInt32());
            Assert.False(summary.TryGetProperty("version", out _));
            using var failure = JsonDocument.Parse(logs[2].Detail!);
            Assert.Equal("failure", failure.RootElement.GetProperty("result").GetString());
        }
        finally { File.Delete(path); }
    }
}
