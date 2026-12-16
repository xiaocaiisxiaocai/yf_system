using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Tests;

public sealed class SpecAccessAuditTests
{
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
        var audit = new SpecAccessAudit(factory, new AuditService([]));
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
            await Assert.IsType<FileStreamHttpResult>(result).FileStream.DisposeAsync();
            var ticket = http.Response.Headers["X-Spec-Ticket"].ToString();
            var report = new SpecEventRequest("preview", "success", ticket);
            await Assert.ThrowsAsync<ApiException>(() => audit.ReportAsync(other, 99, 10, report, ct));
            await Assert.ThrowsAsync<ApiException>(() => audit.ReportAsync(actor, 100, 10, report, ct));
            await Assert.ThrowsAsync<ApiException>(() => audit.ReportAsync(actor, 99, 11, report, ct));
            await Assert.ThrowsAsync<ApiException>(() => audit.ReportAsync(actor, 99, 10, report with { Ticket = "0" + ticket }, ct));
            await Task.WhenAll(audit.ReportAsync(actor, 99, 10, report, ct), audit.ReportAsync(actor, 99, 10, report, ct));
            await audit.ReportAsync(actor, 99, 10, report with { Action = "download", Result = "failure" }, ct);
            await Assert.ThrowsAsync<ApiException>(() => audit.OpenAsync(http, other, 99, 10, () => throw ApiException.Forbidden(), ct));
            await using var db = await factory.CreateDbContextAsync(ct);
            var logs = await db.AuditLogs.Where(x => x.Action.StartsWith("OEM_SPEC_")).OrderBy(x => x.Id).ToArrayAsync(ct);
            Assert.Equal(["OEM_SPEC_OPEN", "OEM_SPEC_PREVIEW", "OEM_SPEC_DOWNLOAD", "OEM_SPEC_OPEN"], logs.Select(x => x.Action));
            var filter = new DefaultHttpContext().Request;
            filter.QueryString = new("?action=OEM_SPEC_PREVIEW&actorName=V42&workOrderNo=W1");
            var matched = await Yf.Api.Modules.Oem.Maintenance.OemAuditQueryService.FilterAuditFields(db.AuditLogs, filter).SingleAsync(ct);
            Assert.Equal(logs[1].Id, matched.Id);
            Assert.Null(logs[1].UserId);
            Assert.Equal(actor.Id, logs[1].ActorAccountId);
            Assert.Equal(other.Id, logs[3].UserId);
            using var detail = JsonDocument.Parse(logs[1].Detail!);
            Assert.Equal("v1", detail.RootElement.GetProperty("version").GetString());
            Assert.Equal("W1", detail.RootElement.GetProperty("workOrderNo").GetString());
            Assert.Equal("sample.pdf", detail.RootElement.GetProperty("fileName").GetString());
            Assert.DoesNotContain(ticket, logs[0].Detail!);
            foreach (var outcome in new[] { "success", "failure" })
            {
                var opened = await audit.OpenAsync(http, actor, 99, 10, () => Task.FromResult(content), ct);
                await Assert.IsType<FileStreamHttpResult>(opened).FileStream.DisposeAsync();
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
            Assert.False(summary.TryGetProperty("version", out _));
            using var failure = JsonDocument.Parse(logs[3].Detail!);
            Assert.Equal("failure", failure.RootElement.GetProperty("result").GetString());
        }
        finally { File.Delete(path); }
    }
}
