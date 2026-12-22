using System.IO.Compression;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Tests;

/// <summary>3D specification previews (STEP/STL/OBJ): converted once to a display mesh by a separate Node process, never served as the original.</summary>
public sealed class ModelMeshServiceTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "yf-mesh-" + Guid.NewGuid().ToString("N"));

    public ModelMeshServiceTests() => Directory.CreateDirectory(directory);

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private OutsourceFunctionSpecContent Source(string name, string text)
    {
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + Path.GetExtension(name));
        File.WriteAllText(path, text);
        return new(path, name, "application/octet-stream");
    }

    private const string Triangle = "solid t\nfacet normal 0 0 1\nouter loop\nvertex 0 0 0\nvertex 4 0 0\nvertex 0 3 0\nendloop\nendfacet\nendsolid t\n";

    internal static bool NodeAvailable()
    {
        try
        {
            using var node = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node", "--version")
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            node!.WaitForExit(10_000);
            return node.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    [Fact(Timeout = 120_000)]
    public async Task ConvertsOnceKeepsTheMeshAndRejectsWhatIsNotAModel()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.SkipUnless(NodeAvailable() || File.Exists(Path.Combine(AppContext.BaseDirectory, "ModelConversion", "node.exe")),
            "Node.js is needed to run the 3D model converter");
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "ModelConversion", "convert.cjs")), "convert.cjs must be copied to the output");

        var first = await ModelMeshService.RenderAsync(Source("零件.stl", Triangle), "key-a", ct);
        Assert.NotNull(first.Mesh);
        Assert.Equal(("application/vnd.yf.mesh", ""), (first.ContentType, first.Path));
        // The client reads the plain mesh: a length-prefixed JSON header, then positions and indices of every part.
        await using (var plain = first.Mesh.Open(gzip: false))
        {
            var bytes = new MemoryStream();
            await plain.CopyToAsync(bytes, ct);
            var data = bytes.ToArray();
            var headerLength = BitConverter.ToInt32(data, 0);
            var header = System.Text.Json.JsonDocument.Parse(data.AsMemory(4, headerLength)).RootElement;
            Assert.Equal(1, header.GetProperty("parts").GetArrayLength());
            Assert.Equal(3, header.GetProperty("parts")[0].GetProperty("vertices").GetInt32());
            Assert.Equal(4 + headerLength + 3 * 12 + 3 * 4, data.Length);
        }
        // The gzip form for the response is the same bytes, compressed.
        await using (var packed = new GZipStream(first.Mesh.Open(gzip: true), CompressionMode.Decompress))
        await using (var plain = first.Mesh.Open(gzip: false))
        {
            var a = new MemoryStream(); await packed.CopyToAsync(a, ct);
            var b = new MemoryStream(); await plain.CopyToAsync(b, ct);
            Assert.Equal(b.ToArray(), a.ToArray());
        }
        // The same key is served from memory: same mesh object, no second process.
        Assert.Same(first.Mesh, (await ModelMeshService.RenderAsync(Source("零件.stl", Triangle), "key-a", ct)).Mesh);

        // The mesh is also kept beside the original: after a restart (a new cache key) it is read back, not converted again.
        var stored = Source("零件.stl", Triangle);
        var viaSidecar = await ModelMeshService.RenderAsync(stored, "key-s1", ct);
        Assert.True(File.Exists(stored.Path + ModelMeshService.SidecarSuffix));
        var restarted = await ModelMeshService.RenderAsync(stored, "key-s2", ct);
        Assert.NotSame(viaSidecar.Mesh, restarted.Mesh);
        Assert.Equal(viaSidecar.Mesh!.Version, restarted.Mesh!.Version);
        // A damaged sidecar is ignored and rebuilt.
        File.WriteAllText(stored.Path + ModelMeshService.SidecarSuffix, "damaged");
        Assert.Equal(viaSidecar.Mesh.Version, (await ModelMeshService.RenderAsync(stored, "key-s3", ct)).Mesh!.Version);

        var obj = await ModelMeshService.RenderAsync(Source("盖板.obj", "v 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nf 1 2 3 4\n"), "key-b", ct);
        Assert.NotNull(obj.Mesh);

        var invalid = await Assert.ThrowsAsync<ApiException>(() => ModelMeshService.RenderAsync(Source("坏.stl", "this is not a model"), "key-c", ct));
        Assert.Equal(400, invalid.Status);
        Assert.Contains("exited with code", invalid.InnerException?.Message);
        var unsupported = await Assert.ThrowsAsync<ApiException>(() => ModelMeshService.RenderAsync(Source("图.pdf", "%PDF"), "key-d", ct));
        Assert.Equal(400, unsupported.Status);
    }

    [Fact(Timeout = 120_000)]
    public async Task AnArchiveMemberIsConvertedWithoutKeepingItsExtractedCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.SkipUnless(NodeAvailable() || File.Exists(Path.Combine(AppContext.BaseDirectory, "ModelConversion", "node.exe")),
            "Node.js is needed to run the 3D model converter");
        var path = Path.Combine(directory, "models.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var good = new StreamWriter(zip.CreateEntry("机构/零件.stl").Open())) good.Write(Triangle);
            using (var bad = new StreamWriter(zip.CreateEntry("坏.stl").Open())) bad.Write("this is not a model");
        }
        var parent = new OutsourceFunctionSpecContent(path, "models.zip", "application/zip", "mesh-" + Guid.NewGuid().ToString("N"));
        var member = await SpecArchiveService.OpenAsync(parent, 1, parent.Version!, ct);
        Assert.NotNull(member.Mesh);
        Assert.Equal(("零件.stl", "models.zip/机构/零件.stl", null, 1),
            (member.FileName, member.OriginalFileName, member.TemporaryDirectory, member.EntryId));
        // The second open is served from memory; a member that is no model reports the conversion, not a damaged archive.
        Assert.Same(member.Mesh, (await SpecArchiveService.OpenAsync(parent, 1, parent.Version!, ct)).Mesh);
        var invalid = await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.OpenAsync(parent, 2, parent.Version!, ct));
        Assert.Contains("模型转换失败", invalid.Message);
    }

    [Fact]
    public void TheConvertersErrorOutputIsBoundedToItsEnd()
    {
        using var tail = new ModelMeshService.OutputTail();
        tail.Write(System.Text.Encoding.UTF8.GetBytes(new string('a', 10_000)));
        tail.Write("the reason"u8);
        var message = tail.Failure("exited with code 2").Message;
        Assert.EndsWith("the reason", message);
        Assert.InRange(message.Length, ModelMeshService.OutputTail.Capacity, ModelMeshService.OutputTail.Capacity + 100);
    }

    [Theory]
    [InlineData("a.STEP", true)]
    [InlineData("a.stp", true)]
    [InlineData("a.Stl", true)]
    [InlineData("a.obj", true)]
    [InlineData("a.dwg", false)]
    [InlineData("a.step.zip", false)]
    public void RecognisesTheModelFormats(string name, bool supported) => Assert.Equal(supported, ModelMeshService.Supports(name));
}
