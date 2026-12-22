using System.Security.Cryptography;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Caching.Memory;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Readers;
using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Outsource;

public sealed record SpecArchiveResponse(string Version, SpecArchiveEntry[] Entries);
public sealed record SpecArchiveEntry(int Id, string Path, bool Directory, long SizeBytes, bool Encrypted);

internal static class SpecArchiveService
{
    private const int MaxEntries = 5000;
    private const long MaxMember = 50L * 1024 * 1024;
    private const long MaxArchive = 500L * 1024 * 1024;
    private const long MaxExpanded = 1024L * 1024 * 1024;
    private const string TempPrefix = "yf-spec-entry-";
    private static readonly SemaphoreSlim Slots = new(2, 2);
    // A 3D conversion can take minutes, so it never holds a slot that directory listings and other previews need. These
    // bound the extracted models waiting on disk for one of ModelMeshService's workers.
    private static readonly SemaphoreSlim ModelSlots = new(4, 4);
    private static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(30);
    // A solid rar/7z archive has to be decompressed from its start up to the wanted member.
    private static readonly TimeSpan SolidExtractLimit = TimeSpan.FromSeconds(90);
    private static int swept;
    private static readonly FileExtensionContentTypeProvider Types = new();
    private static readonly MemoryCache Listings = new(new MemoryCacheOptions { SizeLimit = 256 });

    internal static bool IsArchive(string name) => Path.GetExtension(name).ToLowerInvariant() is ".zip" or ".rar" or ".7z";

    internal static async Task<(OutsourceFunctionSpecContent Content, SpecArchiveResponse Listing)> ListAsync(
        OutsourceFunctionSpecContent parent, CancellationToken ct)
    {
        if (parent.Version is { } known && Listings.TryGetValue(known, out SpecArchiveResponse? cached) && cached != null) return (parent, cached);
        var listing = await ReadAsync(parent, (archive, entries) =>
            Task.FromResult(new SpecArchiveResponse(parent.Version!, entries.Select(x => x.Info).ToArray())), ct);
        // The version is the archive's SHA-256, so the listing can never be stale for the same version.
        Listings.Set(listing.Version, listing, new MemoryCacheEntryOptions().SetSize(1).SetSlidingExpiration(TimeSpan.FromHours(1)));
        return (parent, listing);
    }

    internal static async Task<OutsourceFunctionSpecContent> DownloadMemberAsync(OutsourceFunctionSpecContent parent,
        int entryId, string version, CancellationToken ct)
    {
        // Even a malformed request targeting a non-archive (e.g. a temporary Word original) owns its source.
        try { return await OpenAsync(parent, entryId, version, ct, download: true); }
        finally
        {
            if (parent.TemporaryDirectory is { } directory) DeleteTemporary(directory);
        }
    }

    internal static async Task<OutsourceFunctionSpecContent> OpenAsync(OutsourceFunctionSpecContent parent, int entryId,
        string version, CancellationToken ct, bool download = false)
    {
        if (string.IsNullOrEmpty(version) || version != parent.Version)
            throw ApiException.Conflict("压缩包已更新，请重新打开目录");
        var modelKey = version + ":" + entryId;
        if (!download && ModelMeshService.CachedMember(modelKey, parent, entryId) is { } cached) return cached;
        var member = await ReadAsync(parent, async (archive, entries) =>
        {
            if (entryId < 1 || entryId > entries.Count) throw ApiException.NotFound("压缩包中找不到此文件");
            var (entry, info) = entries[entryId - 1];
            if (info.Directory) throw ApiException.BadRequest("请选择文件");
            if (info.Encrypted) throw ApiException.BadRequest("加密文件无法单独读取");
            if (info.SizeBytes > MaxMember) throw ApiException.BadRequest("文件超过 50 MB，无法单独读取");
            var name = Path.GetFileName(info.Path);
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (!download && !ModelMeshService.Supports(name) && ext is not (".pdf" or ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp"
                or ".xls" or ".xlsx" or ".xlsm" or ".xlsb" or ".pptx" or ".docx" or ".dwg" or ".dxf"))
                throw ApiException.BadRequest("暂不支持在线预览该格式");

            // No member-controlled path is ever used on disk. The response stream owns this directory.
            var temp = CreateTemporary();
            try
            {
                var path = Path.Combine(temp, download ? "original.bin" : "preview" + ext);
                await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                {
                    if (archive.IsSolid)
                    {
                        using var reader = archive.ExtractAllEntries();
                        var found = false;
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        limit.CancelAfter(SolidExtractLimit);
                        try
                        {
                        while (reader.MoveToNextEntry())
                        {
                            limit.Token.ThrowIfCancellationRequested();
                            if (reader.Entry.IsDirectory || reader.Entry.Key != entry.Key) continue;
                            using var input = reader.OpenEntryStream();
                            await CopyAsync(input, output, info.SizeBytes, limit.Token);
                            found = true;
                            break;
                        }
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw ApiException.BadRequest("固实压缩包读取超时，请解压后单独上传该文件");
                        }
                        if (!found) throw ApiException.BadRequest("无法读取固实压缩包中的文件");
                    }
                    else
                    {
                        using var input = entry.OpenEntryStream();
                        await CopyAsync(input, output, info.SizeBytes, ct);
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (!download && ModelMeshService.Supports(name))
                {
                    // Only extracted here; it is converted below, after the archive slot is free again.
                    return new OutsourceFunctionSpecContent(path, name, "application/octet-stream", null,
                        parent.SpecificationName, parent.WorkOrderNo, parent.FileName + "/" + info.Path, entryId, version, temp);
                }
                var mime = Types.TryGetContentType(name, out var type) ? type : "application/octet-stream";
                if (ext == ".dxf") mime = "application/dxf";
                if (!download && SpecPreviewConverter.For(name) is { } conversion)
                {
                    try { conversion.Convert(path, path + conversion.Suffix); }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        throw ApiException.BadRequest("图纸无法转换为在线预览格式", e);
                    }
                    path += conversion.Suffix;
                    name = Path.ChangeExtension(name, conversion.Extension);
                    mime = conversion.ContentType;
                }
                await using var file = File.OpenRead(path);
                if (file.Length > MaxMember) throw ApiException.BadRequest("转换后的文件超过 50 MB，无法单独读取");
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
                return new OutsourceFunctionSpecContent(path, name, mime, hash, parent.SpecificationName, parent.WorkOrderNo,
                    parent.FileName + "/" + info.Path, entryId, version, temp);
            }
            catch
            {
                DeleteTemporary(temp);
                throw;
            }
        }, ct);
        return !download && ModelMeshService.Supports(member.FileName) ? await RenderMemberAsync(member, modelKey, ct) : member;
    }

    private static async Task<OutsourceFunctionSpecContent> RenderMemberAsync(OutsourceFunctionSpecContent member, string modelKey, CancellationToken ct)
    {
        try
        {
            if (!await ModelSlots.WaitAsync(SlotWait, ct)) throw ApiException.Busy("正在转换其他三维模型，请稍后重试");
            try { return await ModelMeshService.RenderAsync(member, modelKey, ct); }
            finally { ModelSlots.Release(); }
        }
        finally { DeleteTemporary(member.TemporaryDirectory!); }
    }

    private static async Task CopyAsync(Stream input, Stream output, long expected, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long size = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            size += read;
            if (size > expected || size > MaxMember) throw ApiException.BadRequest("压缩包内文件大小异常");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (size != expected) throw ApiException.BadRequest("压缩包内文件不完整");
    }

    private sealed record Member(IArchiveEntry Entry, SpecArchiveEntry Info);

    private static async Task<T> ReadAsync<T>(OutsourceFunctionSpecContent parent,
        Func<IArchive, List<Member>, Task<T>> read, CancellationToken ct)
    {
        if (!IsArchive(parent.FileName) || parent.Version == null) throw ApiException.BadRequest("请选择 ZIP、RAR 或 7Z 压缩包");
        SweepStaleTemporary();
        if (!await Slots.WaitAsync(SlotWait, ct)) throw ApiException.Busy("正在处理其他压缩包，请稍后重试");
        try
        {
            using var file = File.OpenRead(parent.Path);
            if (file.Length > MaxArchive) throw ApiException.BadRequest("压缩包超过 500 MB");
            // Open a single stream only. Never let a decoder probe adjacent files for other volumes.
            var options = ReaderOptions.ForExternalStream;
            using IArchive archive = Path.GetExtension(parent.FileName).ToLowerInvariant() switch
            {
                ".zip" => ZipArchive.OpenArchive(file, options),
                ".rar" => RarArchive.OpenArchive(file, options),
                _ => SevenZipArchive.OpenArchive(file, options),
            };
            var entries = new List<Member>();
            var paths = new HashSet<string>(StringComparer.Ordinal);
            long expanded = 0;
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entries.Count >= MaxEntries) throw ApiException.BadRequest("压缩包超过 5000 个条目");
                var path = entry.Key?.Replace('\\', '/').TrimEnd('/');
                if (string.IsNullOrEmpty(path) || path.Length > 1024 || path.Contains(':') || path.Any(char.IsControl)
                    || path.Split('/') is not { Length: <= 64 } parts || parts.Any(part => part is "" or "." or "..")
                    || !paths.Add(path) || entry.LinkTarget != null)
                    throw ApiException.BadRequest("压缩包包含不安全或重复的路径");
                if (entry.IsSplitAfter || !entry.IsComplete) throw ApiException.BadRequest("不支持分卷或不完整的压缩包");
                if (entry.Size < 0 || entry.Size > MaxExpanded - expanded) throw ApiException.BadRequest("压缩包展开后超过 1 GB");
                expanded += entry.Size;
                entries.Add(new(entry, new(entries.Count + 1, path, entry.IsDirectory, entry.Size, entry.IsEncrypted)));
            }
            if (entries.Count == 0 && archive.Type == SharpCompress.Common.ArchiveType.Rar)
                throw ApiException.BadRequest("RAR 压缩包为空或损坏");
            return await read(archive, entries);
        }
        catch (SharpCompress.Common.CryptographicException) { throw ApiException.BadRequest("压缩包已加密，无法预览"); }
        // The disk or the cached file failed, not the archive: the middleware answers a full disk, the rest may be retried.
        catch (IOException e) when ((e.HResult & 0xffff) is 0x70 or 0x27) { throw; }
        catch (Exception e) when (e is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw ApiException.Unavailable("暂时无法读取压缩包，请稍后重试", e);
        }
        catch (Exception e) when (e is not (OperationCanceledException or ApiException or OutOfMemoryException))
        {
            throw ApiException.BadRequest("压缩包已损坏、加密或格式不受支持", e);
        }
        finally { Slots.Release(); }
    }

    // A crash or restart between extraction and the end of the response leaves its directory behind; clear them once per process.
    private static void SweepStaleTemporary()
    {
        if (Interlocked.Exchange(ref swept, 1) == 1) return;
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var dir in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(TempPrefix + "*"))
                if (dir.CreationTimeUtc < cutoff) DeleteTemporary(dir.FullName);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string CreateTemporary()
    {
        SweepStaleTemporary();
        return Directory.CreateTempSubdirectory(TempPrefix).FullName;
    }

    internal static void DeleteTemporary(string directory)
    {
        var dir = new DirectoryInfo(directory);
        if (dir.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            || !dir.Name.StartsWith(TempPrefix, StringComparison.Ordinal) || !dir.Exists) return;
        try
        {
            foreach (var file in dir.EnumerateFiles()) file.Delete();
            dir.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
