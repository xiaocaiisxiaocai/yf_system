using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;
using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Outsource;

/// <summary>Only the triangulated display mesh crosses the HTTP boundary.</summary>
public sealed class ModelMesh(byte[] compressed, string version, string memberName)
{
    internal string Version => version;
    internal string MemberName => memberName;
    internal Stream Open(bool gzip)
    {
        var data = new MemoryStream(compressed, writable: false);
        return gzip ? data : new GZipStream(data, CompressionMode.Decompress);
    }
}

internal static class ModelMeshService
{
    private const int MiB = 1024 * 1024;
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 192 * MiB });
    private static readonly SemaphoreSlim Workers = new(2, 2);
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>The converted mesh kept next to a cached original, so a restart does not repeat a conversion that can take half a minute.</summary>
    internal const string SidecarSuffix = ".mesh1";

    internal static bool Supports(string name) => Path.GetExtension(name).ToLowerInvariant() is ".step" or ".stp" or ".stl" or ".obj";

    // The storage layer gives every download a new GUID path and atomically renames it into place.
    internal static async Task<string> VersionAsync(string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        var key = (path, info.Length, info.LastWriteTimeUtc);
        if (Cache.TryGetValue(key, out string? version) && version != null) return version;
        await using var input = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
        return Cache.Set(key, hash, new MemoryCacheEntryOptions().SetSize(1024).SetSlidingExpiration(TimeSpan.FromMinutes(30)));
    }

    private static OutsourceFunctionSpecContent Result(OutsourceFunctionSpecContent source, ModelMesh mesh) =>
        source with { Path = "", ContentType = "application/vnd.yf.mesh", Version = mesh.Version, Mesh = mesh, TemporaryDirectory = null };

    // Called only after re-authorizing the parent and comparing its actual SHA-256 with the listing version.
    internal static OutsourceFunctionSpecContent? CachedMember(string key, OutsourceFunctionSpecContent parent, int entryId)
    {
        if (!Cache.TryGetValue(key, out ModelMesh? mesh) || mesh == null) return null;
        return Result(parent with
        {
            EntryId = entryId, ArchiveVersion = parent.Version, FileName = Path.GetFileName(mesh.MemberName),
            OriginalFileName = parent.FileName + "/" + mesh.MemberName,
        }, mesh);
    }

    internal static async Task<OutsourceFunctionSpecContent> RenderAsync(OutsourceFunctionSpecContent source, string key, CancellationToken ct)
    {
        if (new FileInfo(source.Path).Length > 50L * MiB) throw ApiException.BadRequest("模型超过 50 MB，无法在线预览");
        var ext = Path.GetExtension(source.FileName).TrimStart('.').ToLowerInvariant();
        if (!Supports(source.FileName)) throw ApiException.BadRequest("模型格式不受支持");
        if (source.EntryId == null) key += ":" + ext;
        if (Cache.TryGetValue(key, out ModelMesh? cached) && cached != null) return Result(source, cached);
        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(key) % Gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (Cache.TryGetValue(key, out cached) && cached != null) return Result(source, cached);
            var name = source.EntryId == null ? source.FileName : source.OriginalFileName!.Split('/', 2)[1];
            if (source.EntryId == null && await ReadSidecarAsync(source.Path + SidecarSuffix, name, ct) is { } stored)
            {
                Cache.Set(key, stored.Mesh, new MemoryCacheEntryOptions().SetSize(stored.Length + 1024).SetSlidingExpiration(TimeSpan.FromHours(4)));
                return Result(source, stored.Mesh);
            }
            await Workers.WaitAsync(ct);
            try
            {
                var bytes = await ConvertAsync(source.Path, ext, ct);
                var hash = Convert.ToHexString(SHA256.HashData(bytes));
                using var output = new MemoryStream();
                await using (var compressor = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                    await compressor.WriteAsync(bytes, ct);
                var mesh = new ModelMesh(output.ToArray(), hash, name);
                if (source.EntryId == null) await WriteSidecarAsync(source.Path + SidecarSuffix, hash, output.ToArray());
                // Kept for hours: the background warm-up converts when the list opens and people look at it later.
                Cache.Set(key, mesh, new MemoryCacheEntryOptions().SetSize(output.Length + 1024)
                    .SetSlidingExpiration(TimeSpan.FromHours(4)));
                return Result(source, mesh);
            }
            finally { Workers.Release(); }
        }
        finally { gate.Release(); }
    }

    // 64 hex characters of the mesh hash, then the gzip bytes served to the browser.
    private static async Task<(ModelMesh Mesh, long Length)?> ReadSidecarAsync(string path, string name, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var data = await File.ReadAllBytesAsync(path, ct);
            if (data.Length < 64 + 18 || data[64] != 0x1f || data[65] != 0x8b) return null;
            var hash = System.Text.Encoding.ASCII.GetString(data, 0, 64);
            return (new ModelMesh(data[64..], hash, name), data.Length - 64);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static async Task WriteSidecarAsync(string path, string hash, byte[] gzip)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                await file.WriteAsync(System.Text.Encoding.ASCII.GetBytes(hash));
                await file.WriteAsync(gzip);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A missing sidecar only costs one more conversion.
            try { File.Delete(temporary); } catch (IOException) { }
        }
    }

    private static async Task<byte[]> ConvertAsync(string path, string ext, CancellationToken ct)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "ModelConversion");
        var binary = Path.Combine(folder, "node.exe");
        var scratch = Directory.CreateTempSubdirectory("yf-spec-entry-").FullName;
        try
        {
            var target = Path.Combine(scratch, "display.mesh");
            var start = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() && File.Exists(binary) ? binary : "node",
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true,
                ArgumentList = { "--max-old-space-size=512", Path.Combine(folder, "convert.cjs"), Path.GetFullPath(path), ext, target },
            };
            foreach (var key in start.Environment.Keys.ToArray())
                if (key.ToUpperInvariant() is not ("SYSTEMROOT" or "WINDIR" or "PATH" or "TEMP" or "TMP" or "TMPDIR"))
                    start.Environment.Remove(key);
            using var process = Process.Start(start) ?? throw ApiException.Unavailable("三维预览服务不可用");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // A 20 MB assembly measured about 25 s in OpenCascade; budget grows with the input, up to 3 minutes for the 50 MB limit.
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(30 + 3 * new FileInfo(path).Length / MiB, 60, 180)));
            var diagnostics = new OutputTail();
            try
            {
                var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                var stderr = process.StandardError.BaseStream.CopyToAsync(diagnostics, timeout.Token);
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                ct.ThrowIfCancellationRequested();
                throw ApiException.Unavailable("模型转换超时，请简化模型后重试", diagnostics.Failure("timed out"));
            }
            if (process.ExitCode != 0)
                throw ApiException.BadRequest(process.ExitCode switch
                {
                    3 => "模型过于复杂，请简化模型后重试",
                    4 => "暂不支持该三维模型格式",
                    _ => "模型转换失败，请确认文件完整且包含有效几何数据",
                }, diagnostics.Failure($"exited with code {process.ExitCode}"));
            if (new FileInfo(target).Length is < 8 or > 64L * MiB)
                throw ApiException.BadRequest("三维模型数据大小异常");
            return await File.ReadAllBytesAsync(target, ct);
        }
        catch (System.ComponentModel.Win32Exception e) { throw ApiException.Unavailable("三维预览组件未就绪，请联系管理员", e); }
        finally { SpecArchiveService.DeleteTemporary(scratch); }
    }

    /// <summary>Keeps the end of the converter's error output for the log, however much it writes.</summary>
    internal sealed class OutputTail : Stream
    {
        internal const int Capacity = 4096;
        private byte[] tail = [];
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> data)
        {
            if (data.Length > Capacity) data = data[^Capacity..];
            var kept = tail.AsSpan(Math.Max(0, tail.Length + data.Length - Capacity));
            var next = new byte[kept.Length + data.Length];
            kept.CopyTo(next);
            data.CopyTo(next.AsSpan(kept.Length));
            tail = next;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Write(data.Span);
            return ValueTask.CompletedTask;
        }

        internal InvalidOperationException Failure(string outcome) =>
            new($"The 3D converter {outcome}. {System.Text.Encoding.UTF8.GetString(tail).Trim()}");
    }
}
