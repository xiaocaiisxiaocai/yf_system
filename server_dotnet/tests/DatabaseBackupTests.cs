using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Identity;
using Yf.Api.Modules.SystemManagement;

namespace Yf.Api.Tests;

/// <summary>应用内定时数据库备份：mysqldump 调用、完整性校验、轮替只删自己创建的文件、设置校验与调度判断。</summary>
public sealed class DatabaseBackupTests
{
    [Fact]
    public void ScheduledRunIsDueOncePerBusinessDayAfterTheConfiguredTime()
    {
        // 02:00 UTC+8 is 18:00 UTC of the previous day.
        var beforeTime = new DateTime(2026, 12, 8, 17, 30, 0, DateTimeKind.Utc);
        var afterTime = new DateTime(2026, 12, 8, 18, 5, 0, DateTimeKind.Utc);
        Assert.False(DatabaseBackupService.IsDue("02:00", null, beforeTime, out var earlyDay));
        Assert.Equal(new DateOnly(2026, 12, 9), earlyDay);
        Assert.True(DatabaseBackupService.IsDue("02:00", null, afterTime, out var day));
        Assert.Equal(new DateOnly(2026, 12, 9), day);
        Assert.False(DatabaseBackupService.IsDue("02:00", day, afterTime, out _));
        Assert.True(DatabaseBackupService.IsDue("02:00", day.AddDays(-1), afterTime, out _));
    }

    [Fact]
    public async Task OnlyDumpsWithTheCompletionMarkerCount()
    {
        var sandbox = Sandbox();
        try
        {
            var complete = Path.Combine(sandbox, "ok.sql");
            await File.WriteAllTextAsync(complete, "CREATE TABLE t(a int);\n-- Dump completed on 2026-12-09  2:00:00\n");
            var truncated = Path.Combine(sandbox, "cut.sql");
            await File.WriteAllTextAsync(truncated, "CREATE TABLE t(a int);\nINSERT INTO t VALUES (1)");
            Assert.True(await DatabaseBackupService.HasCompletionMarkerAsync(complete, default));
            Assert.False(await DatabaseBackupService.HasCompletionMarkerAsync(truncated, default));
            // Only the final line counts: a marker quoted inside the data, a made-up date or trailing content is not a finished dump.
            var forged = Path.Combine(sandbox, "forged.sql");
            await File.WriteAllTextAsync(forged, "INSERT INTO t VALUES ('-- Dump completed on 2026-12-09  2:00:00');\nINSERT INTO t VALUES (2)");
            Assert.False(await DatabaseBackupService.HasCompletionMarkerAsync(forged, default));
            var made = Path.Combine(sandbox, "made.sql");
            await File.WriteAllTextAsync(made, "-- Dump completed on now\n");
            Assert.False(await DatabaseBackupService.HasCompletionMarkerAsync(made, default));
            var undated = Path.Combine(sandbox, "undated.sql");
            await File.WriteAllTextAsync(undated, "CREATE TABLE t(a int);\n-- Dump completed\n");
            Assert.True(await DatabaseBackupService.HasCompletionMarkerAsync(undated, default));
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 120_000)]
    public async Task ManualBackupWritesVerifiedArchiveAndRotatesOnlyItsOwnFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_run", ct);
                var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var directory = Path.Combine(sandbox, "backups");
            var runner = new FakeRunner();
            var (service, admin) = await ServiceAsync(database, app, runner, ct);
            await service.SaveSettingsAsync(admin, new(false, "02:30", directory, 2, null), null, ct);
            var foreign = Path.Combine(directory, "keep-me.txt");
            await File.WriteAllTextAsync(foreign, "not ours", ct);

            for (var i = 0; i < 3; i++)
            {
                var started = await service.StartManualAsync(admin, null, ct);
                Assert.Equal("RUNNING", started.Status);
                await service.WaitForIdleAsync();
            }

            var status = await service.StatusAsync(ct);
            Assert.Equal(3, status.Runs.Length);
            Assert.All(status.Runs, run => Assert.Equal("SUCCESS", run.Status));
            var files = Directory.GetFiles(directory, "yf-backup-*.sql.gz");
            Assert.Equal(2, files.Length);
            Assert.Equal(2, Directory.GetFiles(directory, "yf-backup-*.sha256").Length);
            Assert.True(File.Exists(foreign));
            Assert.Empty(Directory.GetFiles(directory, ".yf-*"));
            Assert.Single(status.Runs, run => run.FileRemoved);

            var newest = status.Runs[0];
            var path = Path.Combine(directory, newest.FileName!);
            Assert.Equal(newest.SizeBytes, new FileInfo(path).Length);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, ct))).ToLowerInvariant(), newest.Sha256);
            Assert.Contains(newest.Sha256!, await File.ReadAllTextAsync(path + ".sha256", ct));
            await using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            using var reader = new StreamReader(gz);
            Assert.Contains("-- Dump completed", await reader.ReadToEndAsync(ct));

            var request = runner.Requests[0];
            Assert.Contains("--single-transaction", request.Flags);
            Assert.Contains("--routines", request.Flags);
            Assert.Contains("--triggers", request.Flags);
            Assert.Contains("--events", request.Flags);
            Assert.DoesNotContain(request.Password, string.Join(' ', request.Flags));
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 120_000)]
    public async Task RotationDeletesAnOldBackupInTheDirectoryItWasWrittenToAndNeverTouchesUnattributedRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_dirs", ct);
        var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var first = Path.Combine(sandbox, "first");
            var second = Path.Combine(sandbox, "second");
            var runner = new FakeRunner();
            var (service, admin) = await ServiceAsync(database, app, runner, ct);

            await service.SaveSettingsAsync(admin, new(false, "02:30", first, 5, null), null, ct);
            await service.StartManualAsync(admin, null, ct);
            await service.WaitForIdleAsync();
            await service.StartManualAsync(admin, null, ct);
            await service.WaitForIdleAsync();
            var runs = (await service.StatusAsync(ct)).Runs;
            Assert.Equal(2, Directory.GetFiles(first, "yf-backup-*.sql.gz").Length);
            var oldest = runs[1].FileName!;
            // The second run is recorded as an unattributed (pre-upgrade) one: it must never be rotated by path.
            await using (var conn = await database.Database.OpenAsync(ct))
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE database_backup_runs SET backup_directory=NULL WHERE id=@id", new { id = runs[0].Id }, cancellationToken: ct));

            // The directory changes; a file with the same name in the new directory is not the old run's file.
            Directory.CreateDirectory(second);
            await File.WriteAllTextAsync(Path.Combine(second, oldest), "someone else's file", ct);
            await service.SaveSettingsAsync(admin, new(false, "02:30", second, 1, null), null, ct);
            await service.StartManualAsync(admin, null, ct);
            await service.WaitForIdleAsync();

            Assert.False(File.Exists(Path.Combine(first, oldest)));
            Assert.Equal("someone else's file", await File.ReadAllTextAsync(Path.Combine(second, oldest), ct));
            Assert.True(File.Exists(Path.Combine(first, runs[0].FileName!)));
            Assert.Equal(2, (await service.StatusAsync(ct)).Runs.Count(run => !run.FileRemoved));
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact]
    public async Task PublishingAnArchiveNeverLeavesAnArchiveWithoutItsChecksumOrOverwritesExistingFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var sandbox = Sandbox();
        try
        {
            var part = Path.Combine(sandbox, ".yf-zip-x.part");
            var final = Path.Combine(sandbox, "yf-backup-x.sql.gz");
            await File.WriteAllTextAsync(part, "archive", ct);
            await DatabaseBackupService.PublishArchiveAsync(part, final, new string('a', 64), ct);
            Assert.False(File.Exists(part));
            Assert.Equal("archive", await File.ReadAllTextAsync(final, ct));
            Assert.Equal($"{new string('a', 64)} *yf-backup-x.sql.gz\n", await File.ReadAllTextAsync(final + ".sha256", ct));

            // An existing checksum is never overwritten; the new archive stays a temporary file for the caller to remove.
            var other = Path.Combine(sandbox, "yf-backup-y.sql.gz");
            await File.WriteAllTextAsync(other + ".sha256", "stale", ct);
            var second = Path.Combine(sandbox, ".yf-zip-y.part");
            await File.WriteAllTextAsync(second, "archive-2", ct);
            await Assert.ThrowsAnyAsync<IOException>(() => DatabaseBackupService.PublishArchiveAsync(second, other, new string('b', 64), ct));
            Assert.False(File.Exists(other));
            Assert.Equal("stale", await File.ReadAllTextAsync(other + ".sha256", ct));
            Assert.Empty(Directory.GetFiles(sandbox, "*.part.sha256"));
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 120_000)]
    public async Task FailedOrIncompleteDumpsAreRecordedWithoutLeavingFilesOrSecrets()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_fail", ct);
                var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var directory = Path.Combine(sandbox, "backups");
            var runner = new FakeRunner();
            var (service, admin) = await ServiceAsync(database, app, runner, ct);
            await service.SaveSettingsAsync(admin, new(true, "02:00", directory, 5, null), null, ct);
            var password = new MySqlConnector.MySqlConnectionStringBuilder(database.Options.ConnectionString).Password;

            runner.Next = request => new(2, $"mysqldump: Got error: Access denied for password {request.Password}");
            await service.StartManualAsync(admin, null, ct);
            await service.WaitForIdleAsync();
            runner.Next = request =>
            {
                File.WriteAllText(request.OutputFile, "CREATE TABLE t(a int);\n");
                return new(0, "");
            };
            await service.StartManualAsync(admin, null, ct);
            await service.WaitForIdleAsync();

            var runs = (await service.StatusAsync(ct)).Runs;
            Assert.All(runs, run => Assert.Equal("FAILED", run.Status));
            Assert.DoesNotContain(password, runs[1].Error);
            Assert.Contains("***", runs[1].Error);
            Assert.Contains("完成标记", runs[0].Error);
            Assert.Empty(Directory.GetFileSystemEntries(directory));
            Assert.False((await service.StatusAsync(ct)).Running);
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 120_000)]
    public async Task KnownClientIncompatibilitiesRetryWithTheMatchingFlag()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_retry", ct);
                var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var runner = new FakeRunner();
            var (service, admin) = await ServiceAsync(database, app, runner, ct);
            await service.SaveSettingsAsync(admin, new(false, "02:00", Path.Combine(sandbox, "backups"), 5, null), null, ct);
            var attempt = 0;
            runner.Next = request =>
            {
                attempt++;
                if (attempt == 1) return new(2, "mysqldump: Error: 'Access denied; you need (at least one of) the PROCESS privilege(s)'");
                if (attempt == 2) return new(2, "mysqldump: Couldn't execute: Unknown table 'COLUMN_STATISTICS' in information_schema");
                File.WriteAllText(request.OutputFile, "-- Dump completed on 2026-12-09 2:00:00\n");
                return new(0, "");
            };
            await service.StartManualAsync(admin, null, ct);
            await service.WaitForIdleAsync();

            Assert.Equal("SUCCESS", (await service.StatusAsync(ct)).Runs[0].Status);
            Assert.Contains("--no-tablespaces", runner.Requests[^1].Flags);
            Assert.Contains("--column-statistics=0", runner.Requests[^1].Flags);
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact]
    public void OnlyMysqldumpFromTrustedDirectoriesMayBeConfigured()
    {
        var sandbox = Sandbox();
        try
        {
            var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
            var tools = Directory.CreateDirectory(Path.Combine(sandbox, "tools")).FullName;
            var tool = Path.Combine(tools, "mysqldump" + suffix);
            var planted = Path.Combine(sandbox, "mysqldump" + suffix);
            File.WriteAllText(tool, "");
            File.WriteAllText(planted, "");
            File.WriteAllText(Path.Combine(tools, "mysqldump.bat"), "");
            File.WriteAllText(Path.Combine(tools, "mysql" + suffix), "");

            Assert.Null(DatabaseBackupService.NormalizeToolPath("  ", []));
            Assert.Equal(tool, DatabaseBackupService.NormalizeToolPath($" {tool} ", [tools]));
            string Rejected(string path, params string[] directories) =>
                Assert.Throws<ApiException>(() => DatabaseBackupService.NormalizeToolPath(path, directories)).Message;
            // The right name in a directory nobody vouched for is not run, however the path is spelled.
            Rejected(planted);
            Rejected(planted, tools);
            Rejected(Path.Combine(tools, "..", "mysqldump" + suffix), tools);
            Rejected(Path.Combine(tools, "mysqldump.bat"), tools);
            Rejected(Path.Combine(tools, "mysql" + suffix), tools);
            Rejected(Path.Combine("tools", "mysqldump" + suffix), tools);
            Rejected(@"\\server\share\mysqldump.exe", @"\\server\share");
            // The system's program directories need no configuration: only the file itself is missing here.
            var programs = OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) : "/usr/local/bin";
            Assert.Contains("找不到", Rejected(Path.Combine(programs, "yf-missing-" + Guid.NewGuid().ToString("N"), "mysqldump" + suffix)));
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 120_000)]
    public async Task SettingsRejectUnsafeValuesAndASecondRunWhileOneIsActive()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_settings", ct);
                var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var directory = Path.Combine(sandbox, "backups");
            var runner = new FakeRunner();
            var (service, admin) = await ServiceAsync(database, app, runner, ct);

            await AssertBadRequestAsync(service.SaveSettingsAsync(admin, new(false, "25:00", directory, 5, null), null, ct));
            await AssertBadRequestAsync(service.SaveSettingsAsync(admin, new(false, "02:00", directory, 0, null), null, ct));
            await AssertBadRequestAsync(service.SaveSettingsAsync(admin, new(false, "02:00", Path.Combine(app, "backups"), 5, null), null, ct));
            await AssertBadRequestAsync(service.SaveSettingsAsync(admin, new(true, "02:00", null, 5, null), null, ct));
            await AssertBadRequestAsync(service.SaveSettingsAsync(admin, new(false, "02:00", directory, 5, Path.Combine(sandbox, "evil.exe")), null, ct));
            runner.VersionFails = true;
            await AssertBadRequestAsync(service.SaveSettingsAsync(admin, new(true, "02:00", directory, 5, null), null, ct));
            runner.VersionFails = false;

            await service.SaveSettingsAsync(admin, new(false, "02:00", directory, 5, null), null, ct);
            var gate = new TaskCompletionSource();
            runner.Block = gate.Task;
            await service.StartManualAsync(admin, null, ct);
            Assert.True((await service.StatusAsync(ct)).Running);
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => service.StartManualAsync(admin, null, ct))).Status);
            gate.SetResult();
            await service.WaitForIdleAsync();
            Assert.False((await service.StatusAsync(ct)).Running);
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 120_000)]
    public async Task ScheduledRunClaimsTheBusinessDayOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_schedule", ct);
                var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var runner = new FakeRunner();
            var (service, admin) = await ServiceAsync(database, app, runner, ct);
            Assert.Null(await service.RunScheduledAsync(new DateOnly(2026, 12, 9), ct)); // disabled
            await service.SaveSettingsAsync(admin, new(true, "02:00", Path.Combine(sandbox, "backups"), 5, null), null, ct);

            var first = await service.RunScheduledAsync(new DateOnly(2026, 12, 9), ct);
            Assert.Equal("SUCCESS", first?.Status);
            Assert.Equal("SCHEDULED", first?.Trigger);
            Assert.Null(await service.RunScheduledAsync(new DateOnly(2026, 12, 9), ct));
            Assert.Equal("SUCCESS", (await service.RunScheduledAsync(new DateOnly(2026, 12, 10), ct))?.Status);
            Assert.Equal(2, runner.Requests.Count);
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 120_000)]
    public async Task FailedScheduledRunMailsBackupManagersAndAFullDiskIsRefusedBeforeDumping()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_alert", ct);
        var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var runner = new FakeRunner();
            var (service, admin) = await ServiceAsync(database, app, runner, ct, availableBytes: 1024);
            await service.SaveSettingsAsync(admin, new(true, "00:00", Path.Combine(sandbox, "backups"), 5, null), null, ct);
            // The test pool holds one connection, so none stays open while the service works.
            await database.ExecuteAsync("UPDATE users SET email='admin@example.invalid' WHERE employee_no='admin'", ct);

            // A manual failure is seen by whoever started it and mails nobody.
            await service.StartManualAsync(admin, null, ct);
            await service.WaitForIdleAsync();
            await using (var check = await database.Database.OpenAsync(ct))
                Assert.Equal(0, await check.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM email_outbox"));

            var run = await service.RunScheduledAsync(new DateOnly(2026, 12, 21), ct);
            Assert.Equal("FAILED", run!.Status);
            Assert.Contains("空间不足", run.Error);
            Assert.Empty(runner.Requests);
            await using var conn = await database.Database.OpenAsync(ct);
            var mail = await conn.QuerySingleAsync<(string EventType, string Email, string Body, ulong UserId)>(
                "SELECT event_type,recipient_email,body,recipient_user_id FROM email_outbox");
            Assert.Equal(("BACKUP_FAILED", "admin@example.invalid", admin.Id), (mail.EventType, mail.Email, mail.UserId));
            Assert.DoesNotContain(sandbox, mail.Body);

            var policy = new DatabaseBackupMailPolicy();
            async Task<bool> AllowedAsync()
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                return (await policy.EvaluateAsync(conn, tx, new(1, mail.EventType, null, admin.Id, mail.Email, null, null, null), ct)).Allowed;
            }
            Assert.True(await AllowedAsync());
            await conn.ExecuteAsync("UPDATE users SET email='other@example.invalid' WHERE employee_no='admin'");
            Assert.False(await AllowedAsync());
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 180_000)]
    public async Task RestartClosesDanglingRunsAndReleasesTheLease()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_recover", ct);
                var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var (service, admin) = await ServiceAsync(database, app, new FakeRunner(), ct);
            await service.SaveSettingsAsync(admin, new(false, "02:00", Path.Combine(sandbox, "backups"), 5, null), null, ct);
            await using (var conn = await database.Database.OpenAsync(ct))
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO database_backup_runs(trigger_kind,status,started_at) VALUES('MANUAL','RUNNING',UTC_TIMESTAMP(3));
                    UPDATE database_backup_settings SET lease_until=DATE_ADD(UTC_TIMESTAMP(3), INTERVAL 1 HOUR) WHERE id=1;
                    """, cancellationToken: ct));
            }
            // What a crash leaves behind: this feature's partial files, next to files it does not own.
            var leftovers = Directory.CreateDirectory(Path.Combine(sandbox, "backups")).FullName;
            var id = new string('a', 32);
            string[] partial = [$".yf-dump-{id}.part", $".yf-zip-{id}.part", $".yf-zip-{id}.part.sha256"];
            string[] foreign = [".yf-dump-mine.part", "yf-backup-1.sql.gz"];
            foreach (var name in partial.Concat(foreign)) await File.WriteAllTextAsync(Path.Combine(leftovers, name), "x", ct);
            await using (var conn = await database.Database.OpenAsync(ct))
                await conn.ExecuteAsync("UPDATE database_backup_runs SET trigger_kind='SCHEDULED',backup_directory=@leftovers; UPDATE users SET email='admin@example.invalid' WHERE employee_no='admin'", new { leftovers });
            Assert.True((await service.StatusAsync(ct)).Running);
            await service.RecoverAsync(ct);
            Assert.Equal(foreign.Order(StringComparer.Ordinal), Directory.GetFiles(leftovers).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal));
            await using (var conn = await database.Database.OpenAsync(ct))
                Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM email_outbox WHERE event_type='BACKUP_FAILED'"));
            var status = await service.StatusAsync(ct);
            Assert.False(status.Running);
            Assert.Equal("FAILED", status.Runs[0].Status);
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 180_000)]
    public async Task ARunWhoseOutcomeWasNeverRecordedIsClosedAndReportedOnceItsLeaseIsOver()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_abandoned", ct);
        var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var (service, _) = await ServiceAsync(database, app, new FakeRunner(), ct);
            await using (var conn = await database.Database.OpenAsync(ct))
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE users SET email='admin@example.invalid' WHERE employee_no='admin';
                    INSERT INTO database_backup_runs(trigger_kind,status,started_at) VALUES
                        ('SCHEDULED','RUNNING',UTC_TIMESTAMP(3) - INTERVAL 3 HOUR),
                        ('MANUAL','RUNNING',UTC_TIMESTAMP(3) - INTERVAL 1 HOUR);
                    """, cancellationToken: ct));

            await service.CloseAbandonedRunsAsync(ct);
            await service.CloseAbandonedRunsAsync(ct);

            await using var check = await database.Database.OpenAsync(ct);
            Assert.Equal(new[] { "FAILED", "RUNNING" },
                (await check.QueryAsync<string>("SELECT status FROM database_backup_runs ORDER BY id")).ToArray());
            Assert.Equal(1, await check.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM email_outbox WHERE event_type='BACKUP_FAILED'"));
        }
        finally { Directory.Delete(sandbox, true); }
    }

    [Fact(Timeout = 180_000)]
    public async Task RealMysqldumpProducesACompleteArchiveWhenTheToolIsInstalled()
    {
        var ct = TestContext.Current.CancellationToken;
        var real = new MysqldumpProcessRunner();
        try { await real.VersionAsync("mysqldump", ct); }
        catch (InvalidOperationException) { return; } // the client tools are not installed on this machine
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("db_backup_real", ct);
        var sandbox = Sandbox();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(sandbox, "app")).FullName;
            var (service, admin) = await ServiceAsync(database, app, real, ct);
            await service.SaveSettingsAsync(admin, new(false, "02:00", Path.Combine(sandbox, "backups"), 3, null), null, ct);
            await service.StartManualAsync(admin, null, ct);
            await service.WaitForIdleAsync();

            var run = (await service.StatusAsync(ct)).Runs[0];
            Assert.True(run.Status == "SUCCESS", run.Error);
            await using var gz = new GZipStream(File.OpenRead(Path.Combine(sandbox, "backups", run.FileName!)), CompressionMode.Decompress);
            using var reader = new StreamReader(gz);
            var sql = await reader.ReadToEndAsync(ct);
            Assert.Contains("CREATE TABLE `database_backup_settings`", sql);
            Assert.Contains("-- Dump completed", sql);
        }
        finally { Directory.Delete(sandbox, true); }
    }

    private static async Task AssertBadRequestAsync(Task<DatabaseBackupStatusResponse> action) =>
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiException>(() => action)).Status);

    private static async Task<(DatabaseBackupService Service, CurrentUser Admin)> ServiceAsync(
        SchemaShapeTests.SchemaDatabaseScope database, string app, IMysqldumpRunner runner, CancellationToken ct,
        long availableBytes = long.MaxValue)
    {
        await database.InitializeAsync(ct);
        var service = new DatabaseBackupService(database.Database, database.Options, new AuditService([]), runner,
            new TestEnvironment(app), new TestLifetime(), NullLogger<DatabaseBackupService>.Instance)
        { AvailableBytes = _ => availableBytes };
        await using var conn = await database.Database.OpenAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE users SET must_change_password=0 WHERE employee_no='admin'", cancellationToken: ct));
        var adminId = await conn.ExecuteScalarAsync<ulong>(new CommandDefinition(
            "SELECT id FROM users WHERE employee_no='admin'", cancellationToken: ct));
        return (service, new CurrentUser(adminId, "admin", "INTERNAL", null));
    }

    private static string Sandbox() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "yf-backup-" + Guid.NewGuid().ToString("N"))).FullName;

    private sealed class FakeRunner : IMysqldumpRunner
    {
        public List<MysqldumpRequest> Requests { get; } = [];
        public Func<MysqldumpRequest, MysqldumpResult>? Next { get; set; }
        public Task? Block { get; set; }
        public bool VersionFails { get; set; }

        public async Task<MysqldumpResult> DumpAsync(MysqldumpRequest request, CancellationToken ct)
        {
            Requests.Add(request with { Flags = [.. request.Flags] });
            if (Block is { } block) await block;
            if (Next is { } next) return next(request);
            await File.WriteAllTextAsync(request.OutputFile, "CREATE TABLE t(a int);\n-- Dump completed on 2026-12-09  2:00:00\n", Encoding.UTF8, ct);
            return new(0, "");
        }

        public Task<string> VersionAsync(string executable, CancellationToken ct) =>
            VersionFails ? throw new InvalidOperationException("无法启动 mysqldump") : Task.FromResult("mysqldump  Ver 8.0");
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class TestEnvironment(string root) : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = Path.Combine(root, "wwwroot");
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "Yf.Api.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Production";
    }
}
