using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.SystemManagement;

/// <summary>
/// In-app nightly database backup (system settings → 数据库备份). A run calls mysqldump into a temporary file, checks
/// the dump's completion marker, gzips it next to a SHA-256 sidecar and rotates only the files it created itself.
/// Only the database is saved; uploaded files and the OEM store are not part of it.
/// </summary>
public sealed partial class DatabaseBackupService(
    AppDb db,
    AppOptions options,
    AuditService audit,
    IMysqldumpRunner runner,
    IWebHostEnvironment environment,
    IHostApplicationLifetime lifetime,
    ILogger<DatabaseBackupService> logger)
{
    internal const string ViewPermission = "backup:view";
    private const string ManagePermission = "backup:manage";
    private const string RunPermission = "backup:run";
    internal const string FilePrefix = "yf-backup-";
    internal const string FileSuffix = ".sql.gz";
    internal const int MaximumRetention = 365;
    internal static readonly TimeSpan DumpTimeout = TimeSpan.FromHours(2);
    private static readonly TimeSpan Lease = DumpTimeout + TimeSpan.FromMinutes(30);
    private const int KeptRunRecords = 300;

    private Task running = Task.CompletedTask;

    /// <summary>Free bytes of the volume holding a directory; replaced in tests.</summary>
    internal Func<string, long> AvailableBytes { get; init; } = directory => new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace;
    /// <summary>Kept free on the backup volume after the estimated dump and archive.</summary>
    internal const long FreeSpaceReserve = 256L * 1024 * 1024;

    /// <summary>Test seam: completes when the background run that a manual start launched has finished.</summary>
    internal Task WaitForIdleAsync() => running;

    public async Task<DatabaseBackupStatusResponse> StatusAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var context = EfDb.Use(conn);
        await EnsureRowAsync(context, ct);
        var settings = await context.DatabaseBackupSettings.AsNoTracking().SingleAsync(x => x.Id == 1, ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var runs = await context.DatabaseBackupRuns.AsNoTracking().OrderByDescending(x => x.Id).Take(30).ToListAsync(ct);
        return new(ToResponse(settings), settings.LeaseUntil is { } lease && lease > now,
            settings.Enabled && !string.IsNullOrWhiteSpace(settings.BackupDirectory) ? NextRunAt(settings, now) : null,
            runs.Select(ToResponse).ToArray());
    }

    public async Task<DatabaseBackupStatusResponse> SaveSettingsAsync(
        CurrentUser actor, DatabaseBackupSettingsUpdate request, string? ip, CancellationToken ct)
    {
        var time = NormalizeTime(request.BackupTime);
        if (request.RetentionCount is < 1 or > MaximumRetention)
            throw ApiException.BadRequest($"保留份数需为 1 到 {MaximumRetention}");
        string[] others;
        await using (var read = await db.OpenAsync(ct))
        {
            // Check both grants before any path or tool validation, then recheck inside the write transaction.
            AccessService.RequireInternal(actor);
            await AccessService.RequirePermissionAsync(read, null, actor, ViewPermission, ct);
            await AccessService.RequirePermissionAsync(read, null, actor, ManagePermission, ct);
            await using var context = EfDb.Use(read);
            others = (await context.StorageLocations.AsNoTracking().ToArrayAsync(ct))
                .SelectMany(item => new[] { item.Path, item.PreviousPath, item.PendingPath })
                .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!).ToArray();
        }
        // Only after the grants: even asking whether a file exists can reach out of the server.
        var tool = NormalizeToolPath(request.MysqldumpPath, options.MysqldumpDirectories);
        var directory =string.IsNullOrWhiteSpace(request.BackupDirectory) ? null
            : await Task.Run(() => StoragePathPolicy.ValidateBackupDirectory(
                request.BackupDirectory, environment.ContentRootPath, environment.WebRootPath, others), ct);
        if (request.Enabled && directory is null) throw ApiException.BadRequest("启用定时备份前请先填写备份目录");
        if (request.Enabled)
        {
            try { await runner.VersionAsync(tool ?? "mysqldump", ct); }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException)
            { throw ApiException.BadRequest($"无法运行 mysqldump：{Scrub(error.Message, "")}"); }
        }

        {
            await using var conn = await db.OpenAsync(ct);
            await using var tx = await AppDb.BeginTransactionAsync(conn, ct);
            var current = await LockAsync(conn, tx, actor, ManagePermission, ct);
            await using var write = EfDb.Use(conn, tx);
            await EnsureRowAsync(write, ct);
            var row = await write.DatabaseBackupSettings.SingleAsync(x => x.Id == 1, ct);
            var before = new { row.Enabled, row.BackupTime, row.BackupDirectory, row.RetentionCount, row.MysqldumpPath };
            if (request.Enabled && !row.Enabled) row.ScheduledFor = null;
            row.Enabled = request.Enabled;
            row.BackupTime = time;
            row.BackupDirectory = directory;
            row.RetentionCount = request.RetentionCount;
            row.MysqldumpPath = tool;
            row.UpdatedAt = await DbClock.UtcNowAsync(write, ct, 3);
            row.UpdatedBy = current.Id;
            await write.SaveChangesAsync(ct);
            await audit.WriteAsync(conn, tx, current.Id, "DATABASE_BACKUP_SETTINGS", "database_backup", null,
                new { before, after = new { row.Enabled, row.BackupTime, row.BackupDirectory, row.RetentionCount, row.MysqldumpPath } }, ip, ct);
            await tx.CommitAsync(ct);
        }
        return await StatusAsync(ct);
    }

    /// <summary>Starts a manual run in the background and returns its RUNNING record at once.</summary>
    public async Task<DatabaseBackupRunResponse> StartManualAsync(CurrentUser actor, string? ip, CancellationToken ct)
    {
        var started = await ClaimAsync("MANUAL", null, actor, ct)
            ?? throw ApiException.Conflict("已有备份正在进行，请稍后再试");
        running = Task.Run(() => ExecuteAsync(started.Run.Id, started.Settings, "MANUAL", actor.Id, ip, lifetime.ApplicationStopping), CancellationToken.None);
        return ToResponse(started.Run);
    }

    /// <summary>Scheduled entry: claims the business day once and runs inline. Returns null when nothing was started.</summary>
    internal async Task<DatabaseBackupRunResponse?> RunScheduledAsync(DateOnly day, CancellationToken ct)
    {
        var started = await ClaimAsync("SCHEDULED", day, null, ct);
        if (started is null) return null;
        var run = await ExecuteAsync(started.Run.Id, started.Settings, "SCHEDULED", null, null, ct);
        return ToResponse(run);
    }

    /// <summary>
    /// After a restart nothing can still be running: closes dangling runs, releases the lease, reports an interrupted
    /// scheduled run and removes the partial (uncompressed) dump it left behind.
    /// </summary>
    internal async Task RecoverAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var tx = await AppDb.BeginTransactionAsync(conn, ct);
        await using var context = EfDb.Use(conn, tx);
        await EnsureRowAsync(context, ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var dangling = await context.DatabaseBackupRuns.AsNoTracking().Where(x => x.Status == "RUNNING").ToArrayAsync(ct);
        await context.DatabaseBackupRuns.Where(x => x.Status == "RUNNING")
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "FAILED").SetProperty(x => x.FinishedAt, now)
                .SetProperty(x => x.Error, "服务重启，备份被中断"), ct);
        await context.DatabaseBackupSettings.Where(x => x.Id == 1).ExecuteUpdateAsync(set => set.SetProperty(x => x.LeaseUntil, (DateTime?)null), ct);
        foreach (var run in dangling.Where(x => x.Trigger == "SCHEDULED"))
            await DatabaseBackupAlerts.EnqueueAsync(context, run, options.WebBaseUrl, now, ct);
        await tx.CommitAsync(ct);
        foreach (var directory in dangling.Select(x => x.BackupDirectory).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            SweepPartialFiles(directory, TimeSpan.Zero);
    }

    /// <summary>
    /// A run still marked RUNNING after its lease ran out has no one left to finish it (writing its outcome failed).
    /// It is closed here rather than at the next restart, so a failed nightly backup is still reported.
    /// </summary>
    internal async Task CloseAbandonedRunsAsync(CancellationToken ct)
    {
        if (!running.IsCompleted) return; // a manual run of this process is still working, however long it takes
        await using var conn = await db.OpenAsync(ct);
        await using var tx = await AppDb.BeginTransactionAsync(conn, ct);
        await using var context = EfDb.Use(conn, tx);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var cutoff = now - Lease;
        var abandoned = await context.DatabaseBackupRuns.AsNoTracking()
            .Where(x => x.Status == "RUNNING" && x.StartedAt < cutoff).ToArrayAsync(ct);
        foreach (var run in abandoned)
        {
            var closed = await context.DatabaseBackupRuns.Where(x => x.Id == run.Id && x.Status == "RUNNING")
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "FAILED").SetProperty(x => x.FinishedAt, now)
                    .SetProperty(x => x.Error, "备份结果没有记录下来，请检查备份目录里的文件"), ct);
            if (closed == 1 && run.Trigger == "SCHEDULED")
                await DatabaseBackupAlerts.EnqueueAsync(context, run, options.WebBaseUrl, now, ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Removes this feature's temporary files older than <paramref name="minimumAge"/>; a file still in use stays for the
    /// next run. Other files, and directories reached through a link, are never touched.
    /// </summary>
    private void SweepPartialFiles(string backupDirectory, TimeSpan minimumAge)
    {
        try
        {
            var directory = StoragePathPolicy.NormalizeFormat(backupDirectory);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!Directory.Exists(directory) || !directory.Equals(AppOptions.ResolveComparisonPath(directory), comparison)) return;
            var cutoff = DateTime.UtcNow - minimumAge;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(".yf-*", SearchOption.TopDirectoryOnly))
            {
                if (!PartialFileName().IsMatch(file.Name) || file.LastWriteTimeUtc > cutoff
                    || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                try { file.Delete(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(error, "Could not delete the leftover backup file {File}.", file.Name);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ApiException or InvalidOperationException)
        {
            logger.LogWarning(error, "Could not look for leftover backup files.");
        }
    }

    [GeneratedRegex(@"\A\.yf-(?:dump-[0-9a-f]{32}\.part|zip-[0-9a-f]{32}\.part(?:\.sha256)?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex PartialFileName();

    /// <summary>
    /// The uncompressed dump and its archive exist side by side: needs the size of the table data (a dump holds no indexes)
    /// plus the last archive's size, so a full disk is reported before mysqldump fills it.
    /// </summary>
    private async Task EnsureFreeSpaceAsync(string directory, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var context = EfDb.Use(conn);
        var data = await context.Database.SqlQuery<long>($"""
            SELECT CAST(COALESCE(SUM(data_length),0) AS SIGNED) AS Value FROM information_schema.tables WHERE table_schema=DATABASE()
            """).SingleAsync(ct);
        var archive = await context.DatabaseBackupRuns.AsNoTracking().Where(x => x.Status == "SUCCESS")
            .OrderByDescending(x => x.Id).Select(x => x.SizeBytes).FirstOrDefaultAsync(ct) ?? data / 4;
        var required = data + archive + FreeSpaceReserve;
        var available = AvailableBytes(directory);
        if (available < required)
            throw ApiException.Conflict($"备份磁盘空间不足：预计需要 {Megabytes(required)} MB，可用 {Megabytes(available)} MB，请清理或更换备份目录");
    }

    private static long Megabytes(long bytes) => bytes / (1024 * 1024);

    internal async Task<(DatabaseBackupSettings Settings, DateTime Now)> ScheduleSnapshotAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var context = EfDb.Use(conn);
        await EnsureRowAsync(context, ct);
        var settings = await context.DatabaseBackupSettings.AsNoTracking().SingleAsync(x => x.Id == 1, ct);
        return (settings, await DbClock.UtcNowAsync(context, ct, 3));
    }

    private sealed record Started(DatabaseBackupRun Run, DatabaseBackupSettings Settings);

    private async Task<Started?> ClaimAsync(string trigger, DateOnly? day, CurrentUser? actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var tx = await AppDb.BeginTransactionAsync(conn, ct);
        if (day is null)
            actor = await LockAsync(conn, tx, actor ?? throw ApiException.Forbidden(), RunPermission, ct);
        await using var context = EfDb.Use(conn, tx);
        await EnsureRowAsync(context, ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var until = now + Lease;
        var claimed = day is { } scheduled
            ? await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE database_backup_settings SET scheduled_for={scheduled}, lease_until={until}
                WHERE id=1 AND enabled=1 AND backup_directory IS NOT NULL AND (scheduled_for IS NULL OR scheduled_for<{scheduled})
                  AND (lease_until IS NULL OR lease_until<{now})
                """, ct)
            : await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE database_backup_settings SET lease_until={until}
                WHERE id=1 AND (lease_until IS NULL OR lease_until<{now})
                """, ct);
        if (claimed == 0) return null;
        var settings = await context.DatabaseBackupSettings.AsNoTracking().SingleAsync(x => x.Id == 1, ct);
        if (string.IsNullOrWhiteSpace(settings.BackupDirectory))
        {
            if (trigger == "MANUAL") throw ApiException.BadRequest("请先在页面填写备份目录并保存");
            return null;
        }
        var run = new DatabaseBackupRun
        {
            Trigger = trigger, Status = "RUNNING", StartedAt = now, RequestedBy = actor?.Id,
            BackupDirectory = settings.BackupDirectory,
        };
        context.DatabaseBackupRuns.Add(run);
        await context.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(run, settings);
    }

    private async Task<DatabaseBackupRun> ExecuteAsync(
        ulong runId, DatabaseBackupSettings settings, string trigger, ulong? actorId, string? ip, CancellationToken ct)
    {
        string? fileName = null, hash = null, error = null;
        long? size = null;
        try
        {
            (fileName, size, hash) = await DumpAsync(settings, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { error = "服务停止，备份被中断"; }
        catch (ApiException failure) { error = failure.Message; }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "Database backup failed.");
            error = Scrub(failure.Message, Password());
        }

        DatabaseBackupRun run;
        {
            await using var conn = await db.OpenAsync(CancellationToken.None);
            await using var tx = await AppDb.BeginTransactionAsync(conn, CancellationToken.None);
            await using var context = EfDb.Use(conn, tx);
            var now = await DbClock.UtcNowAsync(context, CancellationToken.None, 3);
            run = await context.DatabaseBackupRuns.SingleAsync(x => x.Id == runId, CancellationToken.None);
            run.Status = error is null ? "SUCCESS" : "FAILED";
            run.FinishedAt = now;
            run.FileName = fileName;
            run.SizeBytes = size;
            run.Sha256 = hash;
            run.Error = error is null ? null : Truncate(error, 1000);
            await context.SaveChangesAsync(CancellationToken.None);
            // Whoever started a manual run is watching it; a failed nightly run would otherwise go unnoticed.
            if (error is not null && trigger == "SCHEDULED")
                await DatabaseBackupAlerts.EnqueueAsync(context, run, options.WebBaseUrl, now, CancellationToken.None);
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE database_backup_settings SET lease_until=NULL WHERE id=1", CancellationToken.None);
            await audit.WriteAsync(conn, tx, actorId, error is null ? "DATABASE_BACKUP_OK" : "DATABASE_BACKUP_FAILED", "database_backup", null,
                new { trigger, file = fileName, sizeBytes = size, error = run.Error }, ip, CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);
        }
        if (error is null)
        {
            try { await RotateAsync(settings, CancellationToken.None); }
            catch (Exception failure) { logger.LogWarning(failure, "Database backup rotation failed."); }
        }
        return run;
    }

    private async Task<(string FileName, long Size, string Hash)> DumpAsync(DatabaseBackupSettings settings, CancellationToken ct)
    {
        var directory = settings.BackupDirectory!;
        if (!Directory.Exists(directory)) throw ApiException.BadRequest("备份目录不存在，请检查磁盘或重新保存设置");
        SweepPartialFiles(directory, Lease);
        await EnsureFreeSpaceAsync(directory, ct);
        var connection = new MySqlConnectionStringBuilder(options.ConnectionString);
        // Checked again before every run: the stored path may predate the rule or come from a restored database.
        var tool = NormalizeToolPath(settings.MysqldumpPath, options.MysqldumpDirectories) ?? "mysqldump";
        var token = Guid.NewGuid().ToString("N");
        var dumpPart = Path.Combine(directory, $".yf-dump-{token}.part");
        var stamp = DateTime.UtcNow.AddHours(8).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var baseName = $"{FilePrefix}{stamp}-{SafeName(connection.Database)}";
        var finalName = baseName + FileSuffix;
        for (var n = 2; Path.Exists(Path.Combine(directory, finalName)) || Path.Exists(Path.Combine(directory, finalName + ".sha256")); n++)
            finalName = $"{baseName}-{n}{FileSuffix}";
        var zipPart = Path.Combine(directory, $".yf-zip-{token}.part");
        var finalPath = Path.Combine(directory, finalName);
        try
        {
            var flags = new List<string>
            {
                "--single-transaction", "--routines", "--triggers", "--events", "--default-character-set=utf8mb4", "--set-gtid-purged=OFF",
            };
            var tried = new HashSet<string>();
            while (true)
            {
                var result = await runner.DumpAsync(new MysqldumpRequest(
                    tool, connection.Server, (int)connection.Port, connection.UserID, connection.Password, connection.Database,
                    SslModeFor(connection), SslCaFor(connection), dumpPart, flags, DumpTimeout), ct);
                if (result.ExitCode == 0) break;
                var message = result.StandardError;
                if (message.Contains("PROCESS privilege", StringComparison.OrdinalIgnoreCase) && tried.Add("tablespaces")) flags.Add("--no-tablespaces");
                else if (message.Contains("COLUMN_STATISTICS", StringComparison.OrdinalIgnoreCase) && tried.Add("stats")) flags.Add("--column-statistics=0");
                else if (message.Contains("set-gtid-purged", StringComparison.OrdinalIgnoreCase) && tried.Add("gtid")) flags.Remove("--set-gtid-purged=OFF");
                else throw new InvalidOperationException($"mysqldump 失败（退出码 {result.ExitCode}）：{Scrub(message, connection.Password).Trim()}");
                File.Delete(dumpPart);
            }
            if (!File.Exists(dumpPart) || new FileInfo(dumpPart).Length == 0) throw new InvalidOperationException("mysqldump 没有产生内容");
            if (!await HasCompletionMarkerAsync(dumpPart, ct)) throw new InvalidOperationException("导出文件缺少完成标记，疑似不完整");

            await using (var input = File.OpenRead(dumpPart))
            await using (var output = new FileStream(zipPart, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
                await input.CopyToAsync(gzip, ct);
            string hash;
            await using (var read = File.OpenRead(zipPart))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(read, ct)).ToLowerInvariant();
            var size = new FileInfo(zipPart).Length;
            await PublishArchiveAsync(zipPart, finalPath, hash, ct);
            return (finalName, size, hash);
        }
        finally
        {
            TryDelete(dumpPart);
            TryDelete(zipPart);
        }
    }

    // Publish the checksum first, without overwriting any existing file. If writing
    // or renaming it fails, the archive remains a temporary file owned by DumpAsync.
    internal static async Task PublishArchiveAsync(string zipPart, string finalPath, string hash, CancellationToken ct)
    {
        var checksum = finalPath + ".sha256";
        var pending = zipPart + ".sha256";
        await using var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        try
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"{hash} *{Path.GetFileName(finalPath)}\n"), ct);
            await stream.DisposeAsync();
            ct.ThrowIfCancellationRequested();
            File.Move(pending, checksum);
            try { File.Move(zipPart, finalPath); }
            catch
            {
                TryDelete(checksum);
                throw;
            }
        }
        finally
        {
            await stream.DisposeAsync();
            TryDelete(pending);
        }
    }

    /// <summary>mysqldump ends a complete dump with "-- Dump completed on ..."; a truncated file lacks it.</summary>
    internal static async Task<bool> HasCompletionMarkerAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var length = (int)Math.Min(stream.Length, 4096);
        stream.Seek(-length, SeekOrigin.End);
        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer, ct);
        var tail = Encoding.UTF8.GetString(buffer).TrimEnd();
        var start = tail.LastIndexOf('\n') + 1;
        if (start == 0 && stream.Length > length) return false;
        var line = tail[start..].TrimStart('\uFEFF');
        const string prefix = "-- Dump completed on ";
        return line == "-- Dump completed" || line.StartsWith(prefix, StringComparison.Ordinal)
            && DateTime.TryParseExact(line[prefix.Length..], "yyyy-MM-dd H:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.AllowInnerWhite, out _);
    }

    /// <summary>Keeps the newest N successful backups and deletes only the files this feature created.</summary>
    private async Task RotateAsync(DatabaseBackupSettings settings, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var context = EfDb.Use(conn);
        var expired = await context.DatabaseBackupRuns
            .Where(x => x.Status == "SUCCESS" && !x.FileRemoved && x.FileName != null && x.BackupDirectory != null)
            .OrderByDescending(x => x.Id).Skip(Math.Max(1, settings.RetentionCount)).ToListAsync(ct);
        foreach (var run in expired)
        {
            var name = run.FileName!;
            if (name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !name.StartsWith(FilePrefix, StringComparison.Ordinal) || !name.EndsWith(FileSuffix, StringComparison.Ordinal))
                continue;
            try
            {
                var directory = StoragePathPolicy.NormalizeFormat(run.BackupDirectory);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!Directory.Exists(directory) || !directory.Equals(AppOptions.ResolveComparisonPath(directory), comparison))
                    continue;
                var path = Path.Combine(directory, name);
                if (!await MatchesRunAsync(run, path, ct)) continue;
                File.Delete(path);
                run.FileRemoved = true;
                File.Delete(path + ".sha256");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ApiException or InvalidOperationException)
            {
                logger.LogWarning(error, "Could not delete the rotated backup {File}.", name);
            }
        }
        var oldestKept = await context.DatabaseBackupRuns.OrderByDescending(x => x.Id).Skip(KeptRunRecords).Select(x => (ulong?)x.Id).FirstOrDefaultAsync(ct);
        await context.SaveChangesAsync(ct);
        // Retention can exceed the history window. Keep the provenance needed for
        // later rotation, including while an old volume is temporarily offline.
        if (oldestKept is { } cutoff)
            await context.DatabaseBackupRuns.Where(x => x.Id <= cutoff && x.Status != "RUNNING"
                && (x.Status != "SUCCESS" || x.FileRemoved || x.BackupDirectory == null)).ExecuteDeleteAsync(ct);
    }

    private static async Task<bool> MatchesRunAsync(DatabaseBackupRun run, string path, CancellationToken ct)
    {
        var archive = new FileInfo(path);
        var checksum = new FileInfo(path + ".sha256");
        if (run.Sha256 is not { Length: 64 } || !archive.Exists || archive.Length != run.SizeBytes
            || !checksum.Exists || checksum.Length > 1024
            || ((archive.Attributes | checksum.Attributes) & FileAttributes.ReparsePoint) != 0)
            return false;
        if ((await File.ReadAllTextAsync(checksum.FullName, ct)).TrimEnd() != $"{run.Sha256} *{run.FileName}")
            return false;
        await using var stream = archive.OpenRead();
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).Equals(run.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsDue(string backupTime, DateOnly? scheduledFor, DateTime utcNow, out DateOnly businessDay)
    {
        var local = utcNow.AddHours(8);
        businessDay = DateOnly.FromDateTime(local);
        if (!TimeOnly.TryParseExact(backupTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) at = new(2, 0);
        return TimeOnly.FromDateTime(local) >= at && (scheduledFor is null || scheduledFor < businessDay);
    }

    private static DateTime NextRunAt(DatabaseBackupSettings settings, DateTime utcNow)
    {
        var due = IsDue(settings.BackupTime, settings.ScheduledFor, utcNow, out var day);
        if (due) return utcNow;
        TimeOnly.TryParseExact(settings.BackupTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at);
        var target = settings.ScheduledFor is { } done && done >= day ? day.AddDays(1) : day;
        return DateTime.SpecifyKind(target.ToDateTime(at).AddHours(-8), DateTimeKind.Utc);
    }

    private static string NormalizeTime(string? value)
    {
        var text = value?.Trim() ?? "";
        if (!TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            throw ApiException.BadRequest("备份时间格式应为 HH:mm");
        return time.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The application executes this path, so a file name alone is no protection: it must be mysqldump or mariadb-dump
    /// inside a system program directory, which only a server administrator can write to, or inside a directory the
    /// server configuration lists. Everything but the final existence check is decided from the text alone.
    /// </summary>
    internal static string? NormalizeToolPath(string? value, IEnumerable<string> configuredDirectories)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > 500 || !Path.IsPathFullyQualified(text) || text.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw ApiException.BadRequest("mysqldump 路径需为本机完整路径，留空则使用系统 PATH");
        var path = Path.GetFullPath(text);
        // \\server\share and \\?\ device paths: merely opening one can already talk to another machine.
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw ApiException.BadRequest("mysqldump 路径不能是网络路径或设备路径");
        var windows = OperatingSystem.IsWindows();
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var suffix = windows ? ".exe" : "";
        var name = Path.GetFileName(path);
        if (!name.Equals("mysqldump" + suffix, comparison) && !name.Equals("mariadb-dump" + suffix, comparison))
            throw ApiException.BadRequest("只能填写 mysqldump 程序的路径");
        string[] system = windows
            ? [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)]
            : ["/usr/bin", "/usr/local/bin", "/usr/local/mysql/bin"];
        if (!system.Concat(configuredDirectories).Where(root => root.Length > 0).Any(root =>
                path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, comparison)))
            throw ApiException.BadRequest("mysqldump 需位于系统程序目录（如 Program Files），或服务器配置 App:MysqldumpDirectories 列出的目录");
        if (!File.Exists(path)) throw ApiException.BadRequest("找不到该 mysqldump 文件");
        return path;
    }

    private static string? SslModeFor(MySqlConnectionStringBuilder connection) => connection.SslMode switch
    {
        MySqlSslMode.VerifyFull => "VERIFY_IDENTITY",
        MySqlSslMode.VerifyCA => "VERIFY_CA",
        MySqlSslMode.Required => "REQUIRED",
        _ => null,
    };

    /// <summary>A private CA named by the connection string; without it mysqldump cannot verify the server.</summary>
    private static string? SslCaFor(MySqlConnectionStringBuilder connection) =>
        connection.SslMode is MySqlSslMode.VerifyFull or MySqlSslMode.VerifyCA && connection.SslCa is { Length: > 0 } ca ? ca : null;

    private string Password() => new MySqlConnectionStringBuilder(options.ConnectionString).Password;

    private static string Scrub(string text, string password) =>
        password.Length == 0 ? text : text.Replace(password, "***", StringComparison.Ordinal);

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];

    private static string SafeName(string database)
    {
        var cleaned = new string(database.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-').ToArray());
        return cleaned.Length == 0 ? "db" : cleaned;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Leftover temp file; ignored. */ }
    }

    private static Task EnsureRowAsync(YfDbContext context, CancellationToken ct) =>
        context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO database_backup_settings(id,updated_at) VALUES(1,UTC_TIMESTAMP(3)) ON DUPLICATE KEY UPDATE id=1", ct);

    private static async Task<CurrentUser> LockAsync(MySqlConnection conn, MySqlTransaction tx, CurrentUser actor, string permission, CancellationToken ct)
    {
        await AccessService.LockManagementAsync(conn, tx, ct);
        var current = await AccessService.RecheckActorAsync(conn, tx, actor, ct);
        AccessService.RequireInternal(current);
        await AccessService.RequirePermissionAsync(conn, tx, current, ViewPermission, ct);
        await AccessService.RequirePermissionAsync(conn, tx, current, permission, ct);
        return current;
    }

    private static DatabaseBackupSettingsResponse ToResponse(DatabaseBackupSettings row) =>
        new(row.Enabled, row.BackupTime, row.BackupDirectory, row.RetentionCount, row.MysqldumpPath);

    private static DatabaseBackupRunResponse ToResponse(DatabaseBackupRun run) => new(
        run.Id, run.Trigger, run.Status, Utc(run.StartedAt), run.FinishedAt is { } f ? Utc(f) : null,
        run.FileName, run.SizeBytes, run.Sha256, run.Error, run.FileRemoved);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
