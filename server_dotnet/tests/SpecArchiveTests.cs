using System.IO.Compression;
using System.Security.Cryptography;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Tests;

public sealed class SpecArchiveTests
{
    private static OutsourceFunctionSpecContent Sample(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "SpecArchives", name);
        return new(path, name, "application/octet-stream", Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), "样本", "WO1");
    }

    [Theory]
    [InlineData("sample.zip")]
    [InlineData("sample.rar")]
    [InlineData("sample.7z")]
    public async Task ReadsOnlyTheSelectedMemberOfEachFormat(string name)
    {
        var ct = TestContext.Current.CancellationToken;
        var archive = Sample(name);
        var (_, listing) = await SpecArchiveService.ListAsync(archive, ct);
        Assert.Equal(3, listing.Entries.Length);
        var image = listing.Entries.Single(x => x.Path == "图纸/装配/样图.png");
        Assert.Equal(502, image.SizeBytes);
        Assert.False(image.Encrypted);
        var file = await SpecArchiveService.OpenAsync(archive, image.Id, listing.Version, ct);
        try
        {
            Assert.Equal("image/png", file.ContentType);
            Assert.Equal("A864A6744112A1C4CC575DFF1E8129D9DB63DA986F70C0F301AA7564B3145EF2", file.Version);
            Assert.Equal(listing.Version, file.ArchiveVersion);
            Assert.Equal(image.Id, file.EntryId);
            Assert.Equal(name + "/" + image.Path, file.OriginalFileName);
            Assert.Single(Directory.EnumerateFiles(file.TemporaryDirectory!));
        }
        finally { SpecArchiveService.DeleteTemporary(file.TemporaryDirectory!); }
        Assert.False(Directory.Exists(file.TemporaryDirectory));
        var binary = listing.Entries.Single(x => x.Path.EndsWith(".bin", StringComparison.Ordinal));
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.OpenAsync(archive, binary.Id, listing.Version, ct))).Status);
        var raw = await SpecArchiveService.DownloadMemberAsync(archive, binary.Id, listing.Version, ct);
        try
        {
            Assert.Equal(Path.GetFileName(binary.Path), raw.FileName);
            Assert.Equal(binary.SizeBytes, new FileInfo(raw.Path).Length);
            Assert.Equal(name + "/" + binary.Path, raw.OriginalFileName);
            Assert.Equal(binary.Id, raw.EntryId);
            Assert.Equal(listing.Version, raw.ArchiveVersion);
        }
        finally { SpecArchiveService.DeleteTemporary(raw.TemporaryDirectory!); }
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.DownloadMemberAsync(archive, binary.Id, "stale", ct))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.OpenAsync(archive, 99, listing.Version, ct))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.OpenAsync(archive, image.Id, "stale", ct))).Status);
    }

    [Fact]
    public async Task ConvertsDwgAndRefusesOversizedAndNestedFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.GetTempFileName();
        try
        {
            var drawing = new ACadSharp.CadDocument(ACadSharp.ACadVersion.AC1032);
            drawing.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(0, 0, 0), new CSMath.XYZ(100, 50, 0)));
            byte[] original;
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                using var dwg = new MemoryStream();
                using (var writer = new ACadSharp.IO.DwgWriter(dwg, drawing)) writer.Write();
                original = dwg.ToArray();
                using (var target = zip.CreateEntry("图纸/大板.DWG").Open()) target.Write(original);
                zip.CreateEntry("内部.zip");
                using var large = zip.CreateEntry("大文件.pdf").Open();
                var block = new byte[1024 * 1024];
                for (var i = 0; i < 51; i++) large.Write(block);
            }
            var parent = new OutsourceFunctionSpecContent(path, "图纸.ZIP", "application/zip", "test");
            var preview = await SpecArchiveService.OpenAsync(parent, 1, "test", ct);
            try
            {
                Assert.Equal(("大板.dxf", "application/dxf"), (preview.FileName, preview.ContentType));
                Assert.Contains("LINE", await File.ReadAllTextAsync(preview.Path, ct));
            }
            finally { SpecArchiveService.DeleteTemporary(preview.TemporaryDirectory!); }
            var download = await SpecArchiveService.DownloadMemberAsync(parent, 1, "test", ct);
            try
            {
                Assert.Equal("大板.DWG", download.FileName);
                Assert.Equal(original, await File.ReadAllBytesAsync(download.Path, ct));
            }
            finally { SpecArchiveService.DeleteTemporary(download.TemporaryDirectory!); }
            Assert.Contains("50 MB", (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.DownloadMemberAsync(parent, 3, "test", ct))).Message);
            Assert.Contains("不支持", (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.OpenAsync(parent, 2, "test", ct))).Message);
            Assert.Contains("50 MB", (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.OpenAsync(parent, 3, "test", ct))).Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RejectsEncryptedEntriesAndBrokenArchives()
    {
        var ct = TestContext.Current.CancellationToken;
        var encrypted = Sample("encrypted.zip");
        var (_, listing) = await SpecArchiveService.ListAsync(encrypted, ct);
        Assert.True(Assert.Single(listing.Entries).Encrypted);
        Assert.Contains("加密", (await Assert.ThrowsAsync<ApiException>(() =>
            SpecArchiveService.OpenAsync(encrypted, 1, listing.Version, ct))).Message);
        await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.ListAsync(Sample("broken.rar"), ct));

        // A file that vanished is not a damaged archive, and what really happened stays available for the log.
        var missing = await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.ListAsync(
            new(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), "x.zip", "application/zip", "missing"), ct));
        Assert.Equal(503, missing.Status);
        Assert.IsType<FileNotFoundException>(missing.InnerException);
        var damaged = await ListingFailureAsync(_ => { }, "x.7z");
        Assert.Equal(400, damaged.Status);
        Assert.NotNull(damaged.InnerException);
    }

    [Theory]
    [InlineData("../danger.pdf")]
    [InlineData("/root/file.png")]
    [InlineData("C:\\folder\\secret.jpg")]
    [InlineData("a\\..\\b.png")]
    public async Task RejectsUnsafeMemberPaths(string key)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update)) zip.CreateEntry(key);
            var parent = new OutsourceFunctionSpecContent(path, "sample.zip", "application/zip", "test");
            await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.ListAsync(parent, TestContext.Current.CancellationToken));
        }
        finally { File.Delete(path); }
    }

    private static async Task<ApiException> ListingFailureAsync(Action<ZipArchive> fill, string name = "x.zip")
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update)) fill(zip);
            var parent = new OutsourceFunctionSpecContent(path, name, "application/zip", "limits-" + Guid.NewGuid().ToString("N"));
            return await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.ListAsync(parent, TestContext.Current.CancellationToken));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RefusesTooManyEntriesDuplicatesAndOddPaths()
    {
        Assert.Contains("5000", (await ListingFailureAsync(zip => { for (var i = 0; i <= 5000; i++) zip.CreateEntry("f" + i); })).Message);
        Assert.Contains("不安全或重复", (await ListingFailureAsync(zip => { zip.CreateEntry("a.png"); zip.CreateEntry("a.png"); })).Message);
        Assert.Contains("不安全或重复", (await ListingFailureAsync(zip => zip.CreateEntry("a\u0007b.png"))).Message);
        Assert.Contains("不安全或重复", (await ListingFailureAsync(zip => zip.CreateEntry(new string('x', 1025) + ".png"))).Message);
        Assert.Contains("不安全或重复", (await ListingFailureAsync(zip => zip.CreateEntry(string.Join('/', Enumerable.Repeat("d", 65)) + "/a.png"))).Message);
        Assert.Contains("不安全或重复", (await ListingFailureAsync(zip => zip.CreateEntry("a/./b.png"))).Message);
    }

    [Fact]
    public async Task RefusesWrongTypesHugeArchivesAndBadEntryRequests()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.GetTempFileName();
        try
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update)) zip.CreateEntry("a.png");
            Assert.Contains("ZIP", (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.ListAsync(
                new(path, "x.pdf", "application/pdf", "t1"), ct))).Message);
            var parent = new OutsourceFunctionSpecContent(path, "x.zip", "application/zip", "t2");
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.OpenAsync(parent, 1, "", ct))).Status);
            Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.OpenAsync(parent, 0, "t2", ct))).Status);
            Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.OpenAsync(parent, -1, "t2", ct))).Status);
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write)) file.SetLength(501L * 1024 * 1024);
            Assert.Contains("500 MB", (await Assert.ThrowsAsync<ApiException>(() => SpecArchiveService.ListAsync(
                new(path, "x.zip", "application/zip", "t3"), ct))).Message);
        }
        finally { File.Delete(path); }
    }
}
