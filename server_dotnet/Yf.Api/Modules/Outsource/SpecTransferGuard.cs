using Yf.Api.Infrastructure;
using Yf.Api.Modules.Files;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Delivery;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Bounds 功能规范书 previews and downloads like every other file response: starts per account and minute, and
/// concurrent streams (an attachment may be 500 MB). Internal users and vendor accounts have separate id spaces,
/// so each realm owns its stream budget. In memory: single instance only.
/// </summary>
public sealed class SpecTransferGuard(OemDownloadRateLimiter starts)
{
    internal const string PreviewScope = "spec-preview";
    internal const string DownloadScope = "spec-download";

    private readonly FileStreamLimiter internalStreams = new();
    private readonly FileStreamLimiter vendorStreams = new();

    /// <summary>Counts one opened file or archive listing; 429/42902 once this minute's budget is spent.</summary>
    internal void RequirePreview(OemActor actor) => Require(actor, PreviewScope, OemDownloadRateLimiter.EntryPerMinute, "预览过于频繁，请稍后再试");

    /// <summary>Counts one started download (a batch is one); 429/42902 once this minute's budget is spent.</summary>
    internal void RequireDownload(OemActor actor) => Require(actor, DownloadScope, OemDownloadRateLimiter.TransferStartPerMinute, "下载过于频繁，请稍后再试");

    /// <summary>Takes a stream slot; dispose it when the response has ended.</summary>
    internal IDisposable AcquireStream(OemActor actor) => (actor.IsInternal ? internalStreams : vendorStreams).Acquire(actor.Id);

    private void Require(OemActor actor, string scope, int perMinute, string message)
    {
        if (!starts.Allow(actor.Realm, actor.Id, perMinute, scope)) throw ApiException.TooManyRequests(message);
    }
}
