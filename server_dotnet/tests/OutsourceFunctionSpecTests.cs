using Microsoft.Extensions.Logging.Abstractions;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Storage;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.Outsource.Ipms;
using Yf.Api.Modules.Outsource.Ipms.Mes;

namespace Yf.Api.Tests;

/// <summary>生产任务单-研发 and 功能规范书 (外协清单契约 → 生产任务单-研发与功能规范书): listed at sync, fetched once on first open.</summary>
public sealed class OutsourceFunctionSpecTests
{
    [Fact]
    public async Task OneUnexpectedFailureDoesNotStopTheOtherBackgroundPreparations()
    {
        var factory = new BrokenFactory();
        var service = new OutsourceFunctionSpecService(factory, new OemStorage(new AppOptions()), new FakeTasks(),
            NullLogger<OutsourceFunctionSpecService>.Instance);
        service.WarmUp("W1", new("规范书", [new(0, "规范书.pdf", "EXPORT", null), new(7, "说明.doc", "ATTACHMENT", null)]));
        await service.BackgroundIdle;
        Assert.Equal(2, factory.Opened);
    }

    private sealed class BrokenFactory : Microsoft.EntityFrameworkCore.IDbContextFactory<YfDbContext>
    {
        public int Opened;
        public YfDbContext CreateDbContext()
        {
            Interlocked.Increment(ref Opened);
            throw new InvalidOperationException("database is gone");
        }
    }

    internal sealed class FakeTasks : IIpmsTaskSource
    {
        public List<IpmsProductionTask> Tasks { get; } = [];
        public Dictionary<string, IpmsSpecDetail> Specs { get; } = new(StringComparer.Ordinal);
        public List<string> Calls { get; } = [];
        public Dictionary<string, byte[]> Bytes { get; } = new(StringComparer.Ordinal);
        public bool Unavailable { get; set; }
        public TimeSpan SpecDelay { get; set; }
        public int MaxConcurrentSpecs;
        private int specsNow;

        public Task<bool> IsConfiguredAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<IReadOnlyList<IpmsProductionTask>> FetchProductionTasksAsync(IReadOnlyCollection<string> workOrderNos, CancellationToken ct)
        {
            Calls.Add("tasks:" + string.Join(',', workOrderNos.Order(StringComparer.Ordinal)));
            if (Unavailable) throw new IpmsUnavailableException("IPMS 暂时无法连接，请稍后再试");
            return Task.FromResult<IReadOnlyList<IpmsProductionTask>>(Tasks.Where(x => workOrderNos.Contains(x.WorkOrderNo)).ToArray());
        }

        public async Task<IpmsSpecDetail> FetchSpecAsync(string specificationId, string workId, CancellationToken ct)
        {
            lock (Calls) Calls.Add($"spec:{specificationId}/{workId}");
            var now = Interlocked.Increment(ref specsNow);
            int seen;
            while ((seen = Volatile.Read(ref MaxConcurrentSpecs)) < now && Interlocked.CompareExchange(ref MaxConcurrentSpecs, now, seen) != seen) { }
            try
            {
                if (SpecDelay > TimeSpan.Zero) await Task.Delay(SpecDelay, ct);
                if (!Specs.TryGetValue(specificationId, out var spec)) throw new IpmsUnavailableException("IPMS 请求超时");
                return spec;
            }
            finally { Interlocked.Decrement(ref specsNow); }
        }

        public async Task<IpmsDownload> DownloadSpecExportAsync(string specificationId, string workId, string labelJson, Stream destination,
            long maximumBytes, CancellationToken ct)
        {
            Calls.Add("export:" + specificationId);
            await destination.WriteAsync("%PDF export"u8.ToArray(), ct);
            return new("功能规范书_23000079.pdf", "application/pdf", 11);
        }

        public async Task<IpmsDownload> DownloadAttachmentPdfAsync(string url, Stream destination, long maximumBytes, CancellationToken ct)
        {
            Calls.Add("pdf:" + url);
            await destination.WriteAsync("%PDF-1.6 converted by IPMS"u8.ToArray(), ct);
            return new(null, "application/pdf", 26);
        }

        public async Task<IpmsDownload> DownloadAttachmentAsync(string url, Stream destination, long maximumBytes, CancellationToken ct)
        {
            Calls.Add("file:" + url);
            var bytes = Bytes.GetValueOrDefault(url) ?? System.Text.Encoding.UTF8.GetBytes(url);
            await destination.WriteAsync(bytes, ct);
            return new(null, "application/octet-stream", bytes.Length);
        }
    }

    private static IpmsSpecDetail Spec(string fingerprint, params string[] files) => new("""{"orderApplyState":"3","applyId":"9"}""", true,
        files.Select(name => new IpmsSpecAttachment(name, $"http://ipms.invalid:6015/2026/04/16/{name}")).ToArray(), fingerprint);

    [Fact(Timeout = 180_000)]
    public async Task SyncListsTheSpecificationAndOpeningCachesEachFileOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_function_spec", ct);
        await database.InitializeAsync(ct);
        var root = Path.Combine(Path.GetTempPath(), "yf-spec-" + Guid.NewGuid().ToString("N"));
        try
        {
            var factory = EfTestSupport.DbContextFactory(database.Options);
            var ipms = new FakeTasks();
            var service = new OutsourceFunctionSpecService(factory, new OemStorage(new AppOptions { OemStorageRoot = root }), ipms,
                NullLogger<OutsourceFunctionSpecService>.Instance);
            ipms.Tasks.AddRange([
                new("11", "23000079", "研发-机构", "何敏辉", "徐朝辉", "S1", "Test-2026-1", "W1"),
                new("12", "23000079", "研发-电控", "周银平", "刘刚", "S1", "Test-2026-1", "W1"),
                new("21", "NO-SPEC", "研发-机构", "何敏辉", null, null, null, null),
            ]);
            ipms.Specs["S1"] = Spec("v1", "a.rar", "b.pdf");

            var initial = new OutsourceSyncProgress();
            Assert.Null(await service.SyncAsync(["23000079", "NO-SPEC"], () => Task.CompletedTask, ct, progress: initial));
            Assert.Equal((3, 1, 1), (initial.TaskCount, initial.Report().SpecsAdded, initial.Report().SpecsAbsent));
            await service.BackgroundIdle;
            // The sync also generates the specification export in the background, so the first opener does not wait for IPMS.
            Assert.Equal(["tasks:23000079,NO-SPEC", "spec:S1/W1", "export:S1"], ipms.Calls);
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                Assert.Equal(3, db.MesProductionTasks.Count());
                var names = await OutsourceFunctionSpecService.NamesAsync(db, ["23000079", "NO-SPEC"], ct);
                Assert.Equal("Test-2026-1", Assert.Single(names).Value);
                var listed = await OutsourceFunctionSpecService.ListAsync(db, "23000079", ct);
                // The export comes first, named after the specification; an approved one is a PDF.
                Assert.Equal([("Test-2026-1.pdf", "EXPORT"), ("a.rar", "ATTACHMENT"), ("b.pdf", "ATTACHMENT")],
                    listed.Files.Select(x => (x.Name, x.Kind)));
                Assert.Equal(new OutsourceFunctionSpecResponse(null, []), await OutsourceFunctionSpecService.ListAsync(db, "NO-SPEC", ct));
            }

            // A recent read of the same version is not read again.
            ipms.Calls.Clear();
            var scheduled = new OutsourceSyncProgress();
            Assert.Null(await service.SyncAsync(["23000079"], () => Task.CompletedTask, ct, progress: scheduled));
            Assert.Equal(1, scheduled.Report().SpecsCached);
            Assert.Equal(["tasks:23000079"], ipms.Calls);

            // The export was prepared by the sync; attachments are fetched on first open and cached.
            ipms.Calls.Clear();
            var export = await service.OpenAsync("23000079", OutsourceFunctionSpecService.ExportFileId, ct);
            Assert.Equal(("Test-2026-1.pdf", "application/pdf", "%PDF export"), (export.FileName, export.ContentType, await File.ReadAllTextAsync(export.Path, ct)));
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                var listed = await OutsourceFunctionSpecService.ListAsync(db, "23000079", ct);
                Assert.Equal(("Test-2026-1.pdf", 11L), (listed.Files[0].Name, listed.Files[0].SizeBytes));
                var dwg = listed.Files.Single(x => x.Name == "a.rar");
                var first = await service.OpenAsync("23000079", dwg.Id, ct);
                var again = await service.OpenAsync("23000079", dwg.Id, ct);
                Assert.Equal(first.Path, again.Path);
                Assert.StartsWith(Path.Combine(Path.GetFullPath(root), OutsourceFunctionSpecService.CacheArea), first.Path, StringComparison.OrdinalIgnoreCase);
                await service.OpenAsync("23000079", OutsourceFunctionSpecService.ExportFileId, ct);
                Assert.Equal(["file:http://ipms.invalid:6015/2026/04/16/a.rar"], ipms.Calls);
                // Another work order's file id is not found through this one.
                Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() => service.OpenAsync("NO-SPEC", dwg.Id, ct))).Status);

                // Manual refresh bypasses the 20-hour window, retaining the old bytes and manifest.
                ipms.Specs["S1"] = Spec("v2", "b.pdf", "c.xlsx");
                var manual = new OutsourceSyncProgress();
                Assert.Null(await service.SyncAsync(["23000079"], () => Task.CompletedTask, ct, force: true, progress: manual));
                Assert.Equal(1, manual.Report().SpecsUpdated);
                await service.BackgroundIdle; // the new version's export is generated again in the background
                Assert.True(File.Exists(export.Path));
                Assert.True(File.Exists(first.Path));
                Assert.Equal(64, first.Version?.Length);
                await using var history = await factory.CreateDbContextAsync(ct);
                var revision = Assert.Single(history.MesFunctionSpecRevisions);
                Assert.Contains(Path.GetFileName(export.Path), revision.Snapshot);
                Assert.Contains(Path.GetFileName(first.Path), revision.Snapshot);
            }
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                var listed = await OutsourceFunctionSpecService.ListAsync(db, "23000079", ct);
                Assert.Equal([("Test-2026-1.pdf", (long?)11), ("b.pdf", null), ("c.xlsx", null)], listed.Files.Select(x => (x.Name, x.SizeBytes)));
            }

            ipms.Specs.Clear();
            var failed = new OutsourceSyncProgress();
            Assert.NotNull(await service.SyncAsync(["23000079"], () => Task.CompletedTask, ct, force: true, progress: failed));
            var issue = Assert.Single(failed.Report().Issues);
            Assert.Equal(("23000079", "功能规范书", "IPMS 请求超时"), (issue.WorkOrderNo, issue.Stage, issue.Reason));
            Assert.Contains("网络", issue.Suggestion);

            // IPMS down: what was fetched stays, the sync reports why.
            ipms.Unavailable = true;
            var down = new OutsourceSyncProgress();
            down.BeginBatch(["23000079"]);
            Assert.Equal("生产任务单抓取失败：IPMS 暂时无法连接，请稍后再试",
                await service.SyncAsync(["23000079"], () => Task.CompletedTask, ct, progress: down));
            Assert.True(down.HasFailed("23000079"));
            await using (var db = await factory.CreateDbContextAsync(ct))
                Assert.Equal(2, db.MesProductionTasks.Count(x => x.WorkOrderNo == "23000079"));

            // A work order whose tasks no longer carry a specification loses it.
            ipms.Unavailable = false;
            ipms.Tasks.RemoveAll(x => x.WorkOrderNo == "23000079");
            Assert.Null(await service.SyncAsync(["23000079"], () => Task.CompletedTask, ct));
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                Assert.Empty(db.MesProductionTasks.Where(x => x.WorkOrderNo == "23000079"));
                Assert.Empty(db.MesFunctionSpecFiles);
                Assert.Null((await OutsourceFunctionSpecService.ListAsync(db, "23000079", ct)).Name);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task SpecificationsOfASyncAreReadSeveralAtOnceButWithinTheLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_spec_parallel", ct);
        await database.InitializeAsync(ct);
        var root = Path.Combine(Path.GetTempPath(), "yf-spec-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ipms = new FakeTasks { SpecDelay = TimeSpan.FromMilliseconds(150) };
            var service = new OutsourceFunctionSpecService(EfTestSupport.DbContextFactory(database.Options),
                new OemStorage(new AppOptions { OemStorageRoot = root }), ipms, NullLogger<OutsourceFunctionSpecService>.Instance);
            var orders = Enumerable.Range(1, 12).Select(i => "P" + i).ToArray();
            foreach (var no in orders)
            {
                ipms.Tasks.Add(new("t" + no, no, "研发-机构", "何敏辉", null, "S" + no, "规范" + no, "W" + no));
                ipms.Specs["S" + no] = Spec("v1", "a.pdf");
            }
            var progress = new OutsourceSyncProgress();
            Assert.Null(await service.SyncAsync(orders, () => Task.CompletedTask, ct, progress: progress));
            Assert.Equal(12, progress.Report().SpecsAdded);
            Assert.InRange(ipms.MaxConcurrentSpecs, 2, 4);
            await service.BackgroundIdle;
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task DrawingsConvertAndLegacyWordComesAsIpmsPdfOnceForThePreview()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_spec_preview", ct);
        await database.InitializeAsync(ct);
        var root = Path.Combine(Path.GetTempPath(), "yf-spec-" + Guid.NewGuid().ToString("N"));
        try
        {
            var factory = EfTestSupport.DbContextFactory(database.Options);
            var ipms = new FakeTasks();
            var service = new OutsourceFunctionSpecService(factory, new OemStorage(new AppOptions { OemStorageRoot = root }), ipms,
                NullLogger<OutsourceFunctionSpecService>.Instance);
            // A real AutoCAD drawing with a line and Chinese text.
            var drawing = new ACadSharp.CadDocument(ACadSharp.ACadVersion.AC1032);
            drawing.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(0, 0, 0), new CSMath.XYZ(100, 50, 0)));
            drawing.Entities.Add(new ACadSharp.Entities.TextEntity { Value = "放板机", Height = 5 });
            using (var dwg = new MemoryStream())
            {
                using (var writer = new ACadSharp.IO.DwgWriter(dwg, drawing)) writer.Write();
                ipms.Bytes["http://ipms.invalid:6015/2026/04/16/图纸.dwg"] = dwg.ToArray();
            }
            ipms.Tasks.Add(new("11", "W-CAD", "研发-机构", "何敏辉", "徐朝辉", "S9", "图纸规范", "W9"));
            ipms.Bytes["http://ipms.invalid:6015/2026/04/16/零件.stl"] = "solid t\nfacet normal 0 0 1\nouter loop\nvertex 0 0 0\nvertex 4 0 0\nvertex 0 3 0\nendloop\nendfacet\nendsolid t\n"u8.ToArray();
            ipms.Specs["S9"] = Spec("v1", "图纸.dwg", "协议.doc", "零件.stl");
            Assert.Null(await service.SyncAsync(["W-CAD"], () => Task.CompletedTask, ct));
            OutsourceFunctionSpecFileResponse[] files;
            await using (var db = await factory.CreateDbContextAsync(ct))
                files = (await OutsourceFunctionSpecService.ListAsync(db, "W-CAD", ct)).Files;

            var dwgId = files.Single(x => x.Name == "图纸.dwg").Id;
            var preview = await service.OpenAsync("W-CAD", dwgId, ct);
            Assert.Equal(("图纸.dxf", "application/dxf"), (preview.FileName, preview.ContentType));
            Assert.EndsWith(".dwg.preview2.dxf", preview.Path, StringComparison.Ordinal);
            var dxf = await File.ReadAllTextAsync(preview.Path, ct);
            Assert.Contains("LINE", dxf, StringComparison.Ordinal);
            Assert.Contains("放板机", dxf, StringComparison.Ordinal);
            // The second open reuses both the original and its conversion.
            Assert.Equal(preview.Path, (await service.OpenAsync("W-CAD", dwgId, ct)).Path);
            Assert.Single(ipms.Calls, call => call.EndsWith("图纸.dwg", StringComparison.Ordinal));
            // A preview made by the first conversion version (lossy for Chinese text) is never served: it is made anew.
            var original = preview.Path[..^".preview2.dxf".Length];
            await File.WriteAllTextAsync(original + ".preview.dxf", "STALE", ct);
            File.Delete(preview.Path);
            var remade = await service.OpenAsync("W-CAD", dwgId, ct);
            Assert.Contains("放板机", await File.ReadAllTextAsync(remade.Path, ct), StringComparison.Ordinal);
            Assert.EndsWith(".preview2.dxf", remade.Path, StringComparison.Ordinal);

            // Legacy Word preview fetches only the IPMS PDF.
            var docId = files.Single(x => x.Name == "协议.doc").Id;
            var word = await service.OpenAsync("W-CAD", docId, ct);
            Assert.Equal(("协议.pdf", "application/pdf", "%PDF-1.6 converted by IPMS"), (word.FileName, word.ContentType, await File.ReadAllTextAsync(word.Path, ct)));
            Assert.Equal(word.Path, (await service.OpenAsync("W-CAD", docId, ct)).Path);
            Assert.Single(ipms.Calls, call => call.StartsWith("pdf:", StringComparison.Ordinal));
            Assert.DoesNotContain(ipms.Calls, call => call == "file:http://ipms.invalid:6015/2026/04/16/协议.doc");

            // Explicit downloads deliver the source even after a preview has populated a converted cache.
            ipms.Bytes["http://ipms.invalid:6015/2026/04/16/协议.doc"] = "original DOC"u8.ToArray();
            foreach (var item in files.Where(x => x.Kind == OutsourceFunctionSpecService.AttachmentKind))
            {
                var source = await service.DownloadAsync("W-CAD", item.Id, ct);
                try
                {
                    Assert.Null(source.Mesh);
                    Assert.Equal(item.Name, source.FileName);
                    Assert.Equal(ipms.Bytes["http://ipms.invalid:6015/2026/04/16/" + item.Name], await File.ReadAllBytesAsync(source.Path, ct));
                }
                finally
                {
                    if (source.TemporaryDirectory is { } directory) SpecArchiveService.DeleteTemporary(directory);
                }
            }
            Assert.Equal("%PDF-1.6 converted by IPMS", await File.ReadAllTextAsync((await service.OpenAsync("W-CAD", docId, ct)).Path, ct));

            // Previewing a model still delivers its display mesh.
            if (ModelMeshServiceTests.NodeAvailable())
            {
                var stlId = files.Single(x => x.Name == "零件.stl").Id;
                var model = await service.OpenAsync("W-CAD", stlId, ct);
                Assert.NotNull(model.Mesh);
                Assert.Same(model.Mesh, (await service.OpenAsync("W-CAD", stlId, ct)).Mesh);
                Assert.Single(ipms.Calls, call => call.EndsWith("零件.stl", StringComparison.Ordinal));
            }

            // A drawing that cannot be converted is refused with a message, and nothing half-written is kept.
            ipms.Bytes["http://ipms.invalid:6015/2026/04/16/坏图.dwg"] = "not a drawing"u8.ToArray();
            ipms.Specs["S9"] = Spec("v1b", "图纸.dwg", "协议.doc", "零件.stl", "坏图.dwg");
            await database.ExecuteAsync("UPDATE mes_function_specs SET fetched_at=UTC_TIMESTAMP(3) - INTERVAL 1 DAY", ct);
            Assert.Null(await service.SyncAsync(["W-CAD"], () => Task.CompletedTask, ct));
            await using (var db = await factory.CreateDbContextAsync(ct))
                files = (await OutsourceFunctionSpecService.ListAsync(db, "W-CAD", ct)).Files;
            var broken = await Assert.ThrowsAsync<ApiException>(() => service.OpenAsync("W-CAD", files.Single(x => x.Name == "坏图.dwg").Id, ct));
            Assert.Equal((400, "该文件无法转换为在线预览格式"), (broken.Status, broken.Message));
            Assert.DoesNotContain(Directory.EnumerateFiles(Path.Combine(root, OutsourceFunctionSpecService.CacheArea)),
                path => path.EndsWith(".part", StringComparison.Ordinal) || path.EndsWith("坏图.dwg.preview2.dxf", StringComparison.Ordinal));

            // Previous revisions retain the converted preview even after the drawing leaves the current listing.
            await database.ExecuteAsync("UPDATE mes_function_specs SET fetched_at=UTC_TIMESTAMP(3) - INTERVAL 1 DAY", ct);
            ipms.Specs["S9"] = Spec("v2", "协议.doc", "坏图.dwg");
            Assert.Null(await service.SyncAsync(["W-CAD"], () => Task.CompletedTask, ct));
            Assert.True(File.Exists(preview.Path));
            await service.BackgroundIdle; // pre-converting the model in the background must finish before the folder is removed
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheExportBodyIsTheDialogsExportRequest()
    {
        var body = MesHttpSource.ExportBody("S1", "W1", """
            {"deviceModels":"CSLR-8831HF","item":9,"deviceNum":1,"orderApplyState":"3","applyId":"24409806","orderContactName":null}
            """);
        Assert.Equal("xd2-salesItem-funStaModel", (string?)body["excelTemplateCode"]);
        Assert.Equal("2", (string?)body["exportType"]);
        Assert.Equal("24409806", (string?)body["params"]!["XyjTaskHistory"]![0]!["value"]);
        Assert.Equal("W1", (string?)body["params"]!["ExportFunStaBookVO"]![1]!["value"]);
        var variables = body["variables"]!.AsArray().ToDictionary(x => (string)x!["fieldName"]!, x => x!["value"]?.ToJsonString());
        Assert.Equal(("\"CSLR-8831HF\"", "9", null), (variables["deviceModels"], variables["itemNum"], variables["contactName"]));
        Assert.Equal("1", (string?)MesHttpSource.ExportBody("S1", "W1", """{"orderApplyState":"1"}""")["exportType"]);
    }
}
