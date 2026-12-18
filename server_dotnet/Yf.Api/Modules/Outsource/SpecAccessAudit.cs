using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Common;

namespace Yf.Api.Modules.Outsource;

public sealed record SpecEventRequest(string Action, string Result, string Ticket);

/// <summary>Only explicit HTTP requests enter this service. Background warm-ups never count as user activity.</summary>
public sealed class SpecAccessAudit(IDbContextFactory<YfDbContext> factory, AuditService audit)
{
    private const string Open = "OEM_SPEC_OPEN";
    private const string List = "OEM_SPEC_LIST";
    private sealed record Snapshot(ulong ItemId, string? WorkOrderNo, ulong? VendorId, string? VendorName,
        string? ActorName, string? SpecificationName, ulong? FileId, string? FileName, string? Version,
        string Result, string? TicketHash, string? Source = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? EntryId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ArchiveVersion = null);

    public static InternalOemActor Internal(HttpContext context)
    {
        var user = AccessService.GetCurrent(context);
        AccessService.RequireInternal(user);
        return new(user, user.SessionId ?? "");
    }

    internal async Task<OutsourceFunctionSpecResponse> ListAsync(OemActor actor, ulong id,
        Func<Task<OutsourceFunctionSpecResponse>> load, CancellationToken ct)
    {
        OutsourceFunctionSpecResponse response;
        try { response = await load(); }
        catch
        {
            await RecordAsync(actor, id, null, null, null, false, CancellationToken.None);
            throw;
        }
        await RecordAsync(actor, id, null, response.Name, null, true, ct);
        return response;
    }

    // Directory previews receive a ticket for the listing, never a stream of the archive itself.
    internal async Task<SpecArchiveResponse> ArchiveAsync(HttpContext context, OemActor actor, ulong id, ulong fileId,
        Func<Task<(OutsourceFunctionSpecContent Content, SpecArchiveResponse Listing, bool CanPreview)>> load, CancellationToken ct)
    {
        (OutsourceFunctionSpecContent Content, SpecArchiveResponse Listing, bool CanPreview) archive;
        try { archive = await load(); }
        catch
        {
            await RecordAsync(actor, id, fileId, null, null, false, CancellationToken.None);
            throw;
        }
        if (archive.CanPreview)
            await IssueTicketAsync(context, actor, id, fileId, archive.Content, ct);
        else
        {
            context.Response.Headers.CacheControl = "private, no-store";
            await RecordAsync(actor, id, null, archive.Content.SpecificationName, null, true, ct);
        }
        return archive.Listing;
    }

    private async Task IssueTicketAsync(HttpContext context, OemActor actor, ulong id, ulong fileId,
        OutsourceFunctionSpecContent content, CancellationToken ct)
    {
        context.Response.Headers["X-Spec-Ticket"] = await RecordAsync(actor, id, fileId, content.SpecificationName, content, true, ct);
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
    }

    // The result disposes its stream even when a transfer is aborted. Release the preview after closing
    // its file handle so that Windows can remove both the file and its temporary directory.
    private sealed class MemberStream(string path, string directory)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true)
    {
        private string? pending = directory;
        private void CleanUp()
        {
            if (Interlocked.Exchange(ref pending, null) is { } owned) SpecArchiveService.DeleteTemporary(owned);
        }

        protected override void Dispose(bool disposing)
        {
            try { base.Dispose(disposing); }
            finally { if (disposing) CleanUp(); }
        }

        public override async ValueTask DisposeAsync()
        {
            try { await base.DisposeAsync(); }
            finally { CleanUp(); }
        }
    }

    // OPEN means the server opened the stream for delivery. Browser rendering is reported separately.
    internal async Task<IResult> OpenAsync(HttpContext context, OemActor actor, ulong id, ulong fileId,
        Func<Task<OutsourceFunctionSpecContent>> load, CancellationToken ct)
    {
        OutsourceFunctionSpecContent? content = null;
        Stream stream;
        try
        {
            content = await load();
            if (SpecArchiveService.IsArchive(content.FileName))
                throw ApiException.Forbidden("压缩包仅支持在线查看目录和预览文件");
            if (content.Mesh is { } mesh)
            {
                var gzip = context.Request.GetTypedHeaders().AcceptEncoding?.Any(x =>
                    x.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && x.Quality != 0) == true;
                if (gzip) context.Response.Headers.ContentEncoding = "gzip";
                context.Response.Headers.Vary = "Accept-Encoding";
                stream = mesh.Open(gzip);
            }
            else
            {
                if (ModelMeshService.Supports(content.FileName)) throw ApiException.Forbidden("模型原文件不可下载");
                stream = content.TemporaryDirectory is { } directory
                    ? new MemberStream(content.Path, directory)
                    : new FileStream(content.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
            }
        }
        catch
        {
            if (content?.TemporaryDirectory is { } directory) SpecArchiveService.DeleteTemporary(directory);
            await RecordAsync(actor, id, fileId, content?.SpecificationName, content, false, CancellationToken.None);
            throw;
        }
        try
        {
            await IssueTicketAsync(context, actor, id, fileId, content, ct);
            return Results.File(stream, content.ContentType, enableRangeProcessing: content.Mesh == null);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    // Only the download endpoint can attest to server delivery. A browser preview receipt cannot.
    internal IResult Download(OemActor actor, ulong id, ulong fileId, Func<Task<OutsourceFunctionSpecContent>> load,
        int? entryId = null, string? archiveVersion = null) =>
        new DownloadResult(this, actor, id, fileId, load, entryId, archiveVersion);

    private sealed class DownloadResult(SpecAccessAudit owner, OemActor actor, ulong id, ulong fileId,
        Func<Task<OutsourceFunctionSpecContent>> load, int? entryId, string? archiveVersion) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            OutsourceFunctionSpecContent? content = null;
            var success = false;
            try
            {
                content = await load();
                context.Response.Headers.CacheControl = "private, no-store";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                await using var stream = new FileStream(content.Path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 81920, useAsync: true);
                // One request per file, without Range or a preview ticket. Never serve an active document inline.
                await Results.File(stream, "application/octet-stream", content.FileName).ExecuteAsync(context);
                success = context.Response.StatusCode == StatusCodes.Status200OK && !context.RequestAborted.IsCancellationRequested;
            }
            finally
            {
                if (content?.TemporaryDirectory is { } directory) SpecArchiveService.DeleteTemporary(directory);
                await owner.RecordAsync(actor, id, fileId, content?.SpecificationName, content, success, CancellationToken.None,
                    download: true, entryId, archiveVersion);
            }
        }
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private async Task<string?> RecordAsync(OemActor actor, ulong id, ulong? fileId, string? specName,
        OutsourceFunctionSpecContent? content, bool success, CancellationToken ct, bool download = false,
        int? entryId = null, string? archiveVersion = null)
    {
        await using var uow = await OemUnitOfWork.BeginAsync(factory, ct);
        var db = uow.Db;
        var companyId = (actor as OemAccountActor)?.CompanyId;
        var item = await (from row in db.OutsourceItems
                          join vendor in db.OemCompanies on row.VendorId equals vendor.Id
                          where row.Id == id && (companyId == null || row.VendorId == companyId)
                          select new { row.WorkOrderNo, row.VendorId, vendor.Name }).SingleOrDefaultAsync(ct);
        var actorName = actor.IsInternal
            ? await db.Users.Where(x => x.Id == actor.Id).Select(x => x.RealName).SingleOrDefaultAsync(ct)
            : await db.OemAccounts.Where(x => x.Id == actor.Id).Select(x => x.RealName).SingleOrDefaultAsync(ct);
        var secret = !download && success && fileId != null ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) : null;
        var snapshot = new Snapshot(id, content?.WorkOrderNo ?? item?.WorkOrderNo, item?.VendorId ?? companyId,
            item?.Name, actorName, specName, fileId, content?.OriginalFileName ?? content?.FileName, content?.Version,
            success ? "success" : "failure", secret == null ? null : Hash(secret),
            Source: download ? "server" : null,
            EntryId: content?.EntryId ?? entryId, ArchiveVersion: content?.ArchiveVersion ??
                (archiveVersion is { Length: 64 } && archiveVersion.All(Uri.IsHexDigit) ? archiveVersion : null));
        var auditId = await audit.WriteAsync(uow.Connection, uow.Transaction, actor.AuditUserId,
            download ? "OEM_SPEC_DOWNLOAD" : fileId == null ? List : Open, "outsource_item", id, snapshot, null, ct, realmActor: actor.AuditRealmActor);
        await uow.CommitAsync(ct);
        return secret == null ? null : $"{auditId}.{secret}";
    }

    // The client can only report outcomes for a recently opened stream belonging to this actor.
    // Lock the OPEN row to serialize duplicate callbacks. Its immutable snapshot survives replacement of the file.
    internal async Task<Microsoft.AspNetCore.Http.HttpResults.NoContent> ReportAsync(OemActor actor, ulong id, ulong fileId, SpecEventRequest request, CancellationToken ct)
    {
        var action = request.Action switch
        {
            "preview" => "OEM_SPEC_PREVIEW",
            _ => throw ApiException.BadRequest("无效的文件操作"),
        };
        if (request.Result is not ("success" or "failure") || request.Ticket is not { Length: <= 85 } ||
            request.Ticket.Split('.') is not [var key, { Length: 64 } secret] || !ulong.TryParse(key, out var openId) || key != openId.ToString())
            throw ApiException.BadRequest("无效的文件操作结果或凭证");
        await using var uow = await OemUnitOfWork.BeginAsync(factory, ct);
        var row = (await uow.Db.AuditLogs.FromSqlInterpolated($"SELECT * FROM audit_logs WHERE id = {openId} FOR UPDATE")
            .AsNoTracking().ToArrayAsync(ct)).SingleOrDefault();
        if (row is not { Action: Open, Detail: not null } || row.CreatedAt < uow.Now.AddHours(-2) ||
            row.UserId != actor.AuditUserId || row.ActorRealm != actor.AuditRealmActor?.Realm ||
            row.ActorAccountId != actor.AuditRealmActor?.AccountId ||
            JsonSerializer.Deserialize<Snapshot>(row.Detail, JsonDefaults.Web) is not { Result: "success" } snapshot ||
            snapshot.ItemId != id || snapshot.FileId != fileId || snapshot.TicketHash != Hash(secret) ||
            (actor is OemAccountActor account && snapshot.VendorId != account.CompanyId))
            throw ApiException.Forbidden("文件访问凭证无效或已过期");
        if (!await uow.Db.AuditLogs.AnyAsync(x => x.TargetType == "spec_open" && x.TargetId == key && x.Action == action, ct))
            await audit.WriteAsync(uow.Connection, uow.Transaction, actor.AuditUserId, action, "spec_open", openId,
                snapshot with { Result = request.Result, TicketHash = null, Source = "browser" }, null, ct, realmActor: actor.AuditRealmActor);
        await uow.CommitAsync(ct);
        return TypedResults.NoContent();
    }
}
