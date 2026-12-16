using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
        string Result, string? TicketHash, string? Source = null);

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

    // OPEN means the server opened the stream for delivery. Browser rendering is reported separately.
    internal async Task<IResult> OpenAsync(HttpContext context, OemActor actor, ulong id, ulong fileId,
        Func<Task<OutsourceFunctionSpecContent>> load, CancellationToken ct)
    {
        OutsourceFunctionSpecContent? content = null;
        FileStream stream;
        try
        {
            content = await load();
            stream = new FileStream(content.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
        }
        catch
        {
            await RecordAsync(actor, id, fileId, content?.SpecificationName, content, false, CancellationToken.None);
            throw;
        }
        try
        {
            context.Response.Headers["X-Spec-Ticket"] = await RecordAsync(actor, id, fileId, content.SpecificationName, content, true, ct);
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(stream, content.ContentType, enableRangeProcessing: true);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private async Task<string?> RecordAsync(OemActor actor, ulong id, ulong? fileId, string? specName,
        OutsourceFunctionSpecContent? content, bool success, CancellationToken ct)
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
        var secret = success && fileId != null ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) : null;
        var snapshot = new Snapshot(id, content?.WorkOrderNo ?? item?.WorkOrderNo, item?.VendorId ?? companyId,
            item?.Name, actorName, specName, fileId, content?.OriginalFileName ?? content?.FileName, content?.Version,
            success ? "success" : "failure", secret == null ? null : Hash(secret));
        var auditId = await audit.WriteAsync(uow.Connection, uow.Transaction, actor.AuditUserId,
            fileId == null ? List : Open, "outsource_item", id, snapshot, null, ct, realmActor: actor.AuditRealmActor);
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
            "download" => "OEM_SPEC_DOWNLOAD",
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
