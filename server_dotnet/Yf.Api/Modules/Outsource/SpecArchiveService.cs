using System.Security.Cryptography;
using Microsoft.AspNetCore.StaticFiles;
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
    private static readonly FileExtensionContentTypeProvider Types = new();

    internal static bool IsArchive(string name) => Path.GetExtension(name).ToLowerInvariant() is ".zip" or ".rar" or ".7z";

    internal static async Task<(OutsourceFunctionSpecContent Content, SpecArchiveResponse Listing)> ListAsync(
        OutsourceFunctionSpecContent parent, CancellationToken ct)
    {
        var listing = await ReadAsync(parent, (archive, entries) =>
            Task.FromResult(new SpecArchiveResponse(parent.Version!, entries.Select(x => x.Info).ToArray())), ct);
        return (parent, listing);
    }

    internal static Task<OutsourceFunctionSpecContent> OpenAsync(OutsourceFunctionSpecContent parent, int entryId,
        string version, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(version) || version != parent.Version)
            throw ApiException.Conflict("压缩包已更新，请重新打开目录");
        return ReadAsync(parent, async (archive, entries) =>
        {
            if (entryId < 1 || entryId > entries.Count) throw ApiException.NotFound("压缩包中找不到此文件");
            var (entry, info) = entries[entryId - 1];
            if (info.Directory) throw ApiException.BadRequest("请选择文件");
            if (info.Encrypted) throw ApiException.BadRequest("加密文件无法在线预览");
            if (info.SizeBytes > MaxMember) throw ApiException.BadRequest("文件超过 50 MB，无法在线预览");
            var name = Path.GetFileName(info.Path);
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (ext is not (".pdf" or ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp"
                or ".xls" or ".xlsx" or ".xlsm" or ".xlsb" or ".pptx" or ".docx" or ".dwg" or ".dxf"))
                throw ApiException.BadRequest("暂不支持在线预览该格式");

            // No member-controlled path is ever used on disk. The response stream owns this directory.
            var temp = Directory.CreateTempSubdirectory(TempPrefix).FullName;
            try
            {
                var path = Path.Combine(temp, "preview" + ext);
                await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                {
                    if (archive.IsSolid)
                    {
                        using var reader = archive.ExtractAllEntries();
                        var found = false;
                        while (reader.MoveToNextEntry())
                        {
                            ct.ThrowIfCancellationRequested();
                            if (reader.Entry.IsDirectory || reader.Entry.Key != entry.Key) continue;
                            using var input = reader.OpenEntryStream();
                            await CopyAsync(input, output, info.SizeBytes, ct);
                            found = true;
                            break;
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
                var mime = Types.TryGetContentType(name, out var type) ? type : "application/octet-stream";
                if (ext == ".dxf") mime = "application/dxf";
                if (SpecPreviewConverter.For(name) is { } conversion)
                {
                    try { conversion.Convert(path, path + conversion.Suffix); }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        throw ApiException.BadRequest("图纸无法转换为在线预览格式");
                    }
                    path += conversion.Suffix;
                    name = Path.ChangeExtension(name, conversion.Extension);
                    mime = conversion.ContentType;
                }
                await using var file = File.OpenRead(path);
                if (file.Length > MaxMember) throw ApiException.BadRequest("转换后的文件超过 50 MB，无法在线预览");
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
        await Slots.WaitAsync(ct);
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
        catch (Exception e) when (e is not (OperationCanceledException or ApiException or OutOfMemoryException))
        {
            throw ApiException.BadRequest("压缩包已损坏、加密或格式不受支持");
        }
        finally { Slots.Release(); }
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
