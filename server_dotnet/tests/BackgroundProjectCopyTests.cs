using System.Security.Cryptography;
using System.Globalization;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Files;
using Yf.Api.Modules.Projects;

namespace Yf.Api.Tests;

[Collection(ConnectionLifecycleCollectionDefinition.Name)]
public sealed class BackgroundProjectCopyTests
{
    [Fact(Timeout = 120_000)]
    public async Task DurableJobIsIdempotentAndProducesIndependentVerifiedCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await MigratedTestDatabase.CreateOrSkipAsync(ct);
        var storage = NewStorage(database.Options);
        try
        {
            var source = await SeedAsync(database, storage, includeFile: true, ct);
            await using var provider = Services(database).BuildServiceProvider();
            var service = provider.GetRequiredService<ProjectCopyService>();
            var actor = new CurrentUser(source.ActorId, "admin", "INTERNAL", null);
            await using var conn = await database.Database.OpenAsync(ct);
            var request = new ProjectCopyRequest { Name = "后台复制件", IdempotencyKey = "copy-test-001" };
            var accepted = await service.EnqueueAsync(conn, actor, source.ProjectId, request, "127.0.0.1", ct);
            var repeated = await service.EnqueueAsync(conn, actor, source.ProjectId, request, "127.0.0.1", ct);
            Assert.Equal(accepted.JobId, repeated.JobId);
            Assert.Equal("pending", accepted.Status);
            var mismatch = await Assert.ThrowsAsync<ApiException>(() => service.EnqueueAsync(conn, actor,
                source.ProjectId, new ProjectCopyRequest { Name = "不同请求", IdempotencyKey = "copy-test-001" }, null, ct));
            Assert.Equal(409, mismatch.Status);

            var worker = Worker(database, provider);
            Assert.True(await worker.RunNextAsync(ct));
            Assert.False(await worker.RunNextAsync(ct));
            var finished = await service.GetJobAsync(conn, actor, accepted.JobId, ct);
            Assert.True(finished.Status == "succeeded",
                $"复制任务终态为 {finished.Status}: {finished.Error ?? "未记录错误"}");
            Assert.Equal(finished.FilesTotal, finished.FilesCopied);
            Assert.Equal(finished.BytesTotal, finished.BytesCopied);
            Assert.NotNull(finished.Result);
            Assert.Null(finished.Error);
            var listed = await service.ListJobsAsync(conn, actor, ct);
            Assert.Contains(listed.Jobs, item => item.JobId == accepted.JobId && item.Status == "succeeded");
            const ulong otherAdminId = 99201;
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,status,must_change_password,failed_login_attempts,created_at,updated_at)
                VALUES(@Id,'other-copy-admin','unused','其他管理员','','INTERNAL','ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
                INSERT INTO user_roles(user_id,role_id)
                SELECT @Id,id FROM roles WHERE name='系统管理员' AND is_built_in=1;
                """, new { Id = otherAdminId }, cancellationToken: ct));
            var otherAdmin = new CurrentUser(otherAdminId, "other-copy-admin", "INTERNAL", null);
            Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() =>
                service.GetJobAsync(conn, otherAdmin, accepted.JobId, ct))).Status);
            Assert.Empty((await service.ListJobsAsync(conn, otherAdmin, ct)).Jobs);

            var copied = await conn.QuerySingleAsync<CopiedFile>(new CommandDefinition(
                "SELECT id AS Id,blob_id AS BlobId,storage_path AS StoragePath,sha256 AS Sha256 FROM files WHERE project_id=@ProjectId",
                new { ProjectId = finished.Result!.ProjectId }, cancellationToken: ct));
            Assert.NotEqual(source.StoragePath, copied.StoragePath);
            Assert.Equal(source.Sha256, copied.Sha256);
            var sourceFile = await conn.QuerySingleAsync<CopiedFile>(new CommandDefinition(
                "SELECT id AS Id,blob_id AS BlobId,storage_path AS StoragePath,sha256 AS Sha256 FROM files WHERE id=99121",
                cancellationToken: ct));
            Assert.NotEqual(sourceFile.Id, copied.Id);
            Assert.NotNull(sourceFile.BlobId);
            Assert.Equal(sourceFile.BlobId, copied.BlobId);
            Assert.Equal(sourceFile.StoragePath, copied.StoragePath);
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM file_blobs WHERE id=@Id", new { Id = copied.BlobId }, cancellationToken: ct)));
            Assert.Equal(source.Bytes, await File.ReadAllBytesAsync(Path.Combine(storage,
                copied.StoragePath.Replace('/', Path.DirectorySeparatorChar)), ct));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM project_copies WHERE source_project_id=@ProjectId",
                new { ProjectId = source.ProjectId }, cancellationToken: ct)));

            var canonicalPath = Path.Combine(storage,
                copied.StoragePath.Replace('/', Path.DirectorySeparatorChar));
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE files SET status='DELETED',deleted_at=UTC_TIMESTAMP(3)-INTERVAL 31 DAY WHERE id=99121;
                """, cancellationToken: ct));
            var maintenance = new FilesMaintenanceService(
                database.Database, database.Options, NullLogger<FilesMaintenanceService>.Instance);
            await maintenance.RunGarbageCollectionAsync(ct);
            Assert.Equal("PURGED", await conn.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT status FROM files WHERE id=99121", cancellationToken: ct)));
            Assert.Null(await conn.ExecuteScalarAsync<ulong?>(new CommandDefinition(
                "SELECT blob_id FROM files WHERE id=99121", cancellationToken: ct)));
            Assert.True(File.Exists(canonicalPath));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM file_blobs WHERE id=@Id", new { Id = copied.BlobId }, cancellationToken: ct)));

            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE files SET status='DELETED',deleted_at=UTC_TIMESTAMP(3)-INTERVAL 31 DAY WHERE id=@Id",
                new { copied.Id }, cancellationToken: ct));
            await maintenance.RunGarbageCollectionAsync(ct);
            Assert.Equal("PURGED", await conn.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT status FROM files WHERE id=@Id", new { copied.Id }, cancellationToken: ct)));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM file_blobs WHERE id=@Id", new { Id = copied.BlobId }, cancellationToken: ct)));
            Assert.False(File.Exists(canonicalPath));

            // The job's result points at the copy; deleting the (terminated) copy drops the job with its history.
            var projects = new ProjectService(new AuditService([]), database.Options);
            Assert.Equal("IN_PROGRESS", await conn.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT status FROM projects WHERE id=@Id", new { Id = finished.Result!.ProjectId }, cancellationToken: ct)));
            await projects.SetStatusAsync(conn, actor, finished.Result!.ProjectId,
                new ProjectStatusRequest { Status = "TERMINATED" }, null, ct);
            await projects.DeleteAsync(conn, actor, finished.Result!.ProjectId, null, ct);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM project_copy_jobs WHERE id=@Id", new { Id = accepted.JobId }, cancellationToken: ct)));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM project_copies WHERE source_project_id=@ProjectId",
                new { ProjectId = source.ProjectId }, cancellationToken: ct)));
            Assert.Empty((await service.ListJobsAsync(conn, actor, ct)).Jobs);

            // Simulate a process stop after the durable GC_PENDING claim but before disk deletion.
            var pendingBytes = "pending-blob-restart"u8.ToArray();
            var pendingSha = Convert.ToHexString(SHA256.HashData(pendingBytes)).ToLowerInvariant();
            var pendingRelative = FileBlobStore.RelativePath(pendingSha);
            var pendingPath = Path.Combine(storage, pendingRelative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(pendingPath)!);
            await File.WriteAllBytesAsync(pendingPath, pendingBytes, ct);
            var pendingId = await conn.ExecuteScalarAsync<ulong>(new CommandDefinition("""
                INSERT INTO file_blobs(sha256,size_bytes,storage_path,state,gc_started_at,created_at)
                VALUES(@Sha,@Size,@Path,'GC_PENDING',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """, new { Sha = pendingSha, Size = pendingBytes.Length, Path = pendingRelative }, cancellationToken: ct));
            var restartedMaintenance = new FilesMaintenanceService(
                database.Database, database.Options, NullLogger<FilesMaintenanceService>.Instance);
            await restartedMaintenance.RunGarbageCollectionAsync(ct);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM file_blobs WHERE id=@Id", new { Id = pendingId }, cancellationToken: ct)));
            Assert.False(File.Exists(pendingPath));
        }
        finally { TryDeleteStorage(storage); }
    }

    [Fact(Timeout = 120_000)]
    public async Task InterruptedJobReturnsToPendingAndOwnedStagingIsCleanedBeforeRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await MigratedTestDatabase.CreateOrSkipAsync(ct);
        var storage = NewStorage(database.Options);
        try
        {
            var source = await SeedAsync(database, storage, includeFile: true, ct);
            await using var provider = Services(database).BuildServiceProvider();
            var service = provider.GetRequiredService<ProjectCopyService>();
            var actor = new CurrentUser(source.ActorId, "admin", "INTERNAL", null);
            await using var conn = await database.Database.OpenAsync(ct);
            var accepted = await service.EnqueueAsync(conn, actor, source.ProjectId,
                new ProjectCopyRequest { Name = "恢复复制件", IdempotencyKey = "copy-recover-001" }, null, ct);
            var interruptedToken = Guid.NewGuid().ToString("N");
            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE project_copy_jobs SET status='running',execution_token=@Token,started_at=UTC_TIMESTAMP(6) WHERE id=@Id",
                new { Id = accepted.JobId, Token = interruptedToken }, cancellationToken: ct));
            var owned = Path.Combine(storage, "copy-jobs",
                accepted.JobId.ToString(CultureInfo.InvariantCulture), interruptedToken);
            Directory.CreateDirectory(owned);
            await File.WriteAllTextAsync(Path.Combine(owned, "partial.tmp"), "partial", ct);

            var worker = Worker(database, provider);
            Assert.Null(await service.CheckJobCommitOutcomeAsync(accepted.JobId, ulong.MaxValue, ulong.MaxValue));
            Assert.Equal(1, await worker.RecoverInterruptedJobsAsync(ct));
            Assert.False(Directory.Exists(owned));
            Assert.Equal("pending", (await service.GetJobAsync(conn, actor, accepted.JobId, ct)).Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ExecuteJobAsync(accepted.JobId, interruptedToken, 0, ct));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM projects WHERE name='恢复复制件'", cancellationToken: ct)));
            Assert.True(await worker.RunNextAsync(ct));
            var succeeded = await service.GetJobAsync(conn, actor, accepted.JobId, ct);
            Assert.True(succeeded.Status == "succeeded",
                $"恢复任务终态为 {succeeded.Status}: {succeeded.Error ?? "未记录错误"}");
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM projects WHERE name='恢复复制件'", cancellationToken: ct)));
            var storedPath = Assert.IsType<string>(await conn.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT storage_path FROM files WHERE project_id=@ProjectId",
                new { ProjectId = succeeded.Result!.ProjectId }, cancellationToken: ct)));
            var resultDirectory = Path.GetDirectoryName(Path.Combine(storage,
                storedPath.Replace('/', Path.DirectorySeparatorChar)))!;
            Assert.Equal(0, await worker.ScavengeOwnedDirectoriesAsync(ct));
            Assert.True(Directory.Exists(resultDirectory));

            // A canonical blob left by an unknown COMMIT is outside copy-job staging and must
            // never be scavenged solely because its database outcome cannot yet be proven.
            var unknownBytes = "unknown-commit-canonical"u8.ToArray();
            var unknownSha = Convert.ToHexString(SHA256.HashData(unknownBytes)).ToLowerInvariant();
            var unknownPath = Path.Combine(storage,
                FileBlobStore.RelativePath(unknownSha).Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(unknownPath)!);
            await File.WriteAllBytesAsync(unknownPath, unknownBytes, ct);
            Assert.Equal(0, await worker.ScavengeOwnedDirectoriesAsync(ct));
            Assert.True(File.Exists(unknownPath));

            // A stale execution of the same finished job is removed; the canonical result stays.
            var stale = Path.Combine(storage, "copy-jobs",
                accepted.JobId.ToString(CultureInfo.InvariantCulture), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stale);
            await File.WriteAllTextAsync(Path.Combine(stale, "partial.tmp"), "partial", ct);
            Assert.Equal(1, await worker.ScavengeOwnedDirectoriesAsync(ct));
            Assert.False(Directory.Exists(stale));
            Assert.Equal(0, await worker.ScavengeOwnedDirectoriesAsync(ct));
            Assert.True(Directory.Exists(resultDirectory));
        }
        finally { TryDeleteStorage(storage); }
    }

    [Fact(Timeout = 120_000)]
    public async Task ExecutionFailureIsSafeAndFailedJobDoesNotPreventDeletingSource()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await MigratedTestDatabase.CreateOrSkipAsync(ct);
        var storage = NewStorage(database.Options);
        try
        {
            var source = await SeedAsync(database, storage, includeFile: false, ct);
            await using var provider = Services(database).BuildServiceProvider();
            var service = provider.GetRequiredService<ProjectCopyService>();
            var actor = new CurrentUser(source.ActorId, "admin", "INTERNAL", null);
            await using var conn = await database.Database.OpenAsync(ct);
            var accepted = await service.EnqueueAsync(conn, actor, source.ProjectId,
                new ProjectCopyRequest { Name = "会失败的复制件", IdempotencyKey = "copy-fail-001" }, null, ct);
            var projects = new ProjectService(new AuditService([]), database.Options);
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() =>
                projects.DeleteAsync(conn, actor, source.ProjectId, null, ct))).Status);

            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE project_dictionaries SET status='DISABLED' WHERE id=@PriorityId",
                new { source.PriorityId }, cancellationToken: ct));
            Assert.True(await Worker(database, provider).RunNextAsync(ct));
            var failed = await service.GetJobAsync(conn, actor, accepted.JobId, ct);
            Assert.Equal("failed", failed.Status);
            Assert.NotNull(failed.Error);
            Assert.DoesNotContain(storage, failed.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.Null(failed.Result);
            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE project_dictionaries SET status='ACTIVE' WHERE id=@PriorityId",
                new { source.PriorityId }, cancellationToken: ct));
            await projects.DeleteAsync(conn, actor, source.ProjectId, null, ct);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM project_copy_jobs WHERE id=@Id", new { Id = accepted.JobId }, cancellationToken: ct)));
        }
        finally { TryDeleteStorage(storage); }
    }

    [Fact(Timeout = 120_000)]
    public async Task DisabledCopyWorkerRejectsDurableSubmission()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await MigratedTestDatabase.CreateOrSkipAsync(ct);
        var storage = NewStorage(database.Options);
        try
        {
            var source = await SeedAsync(database, storage, includeFile: false, ct);
            database.Options.CopyWorkerEnabled = false;
            await using var provider = Services(database).BuildServiceProvider();
            var service = provider.GetRequiredService<ProjectCopyService>();
            await using var conn = await database.Database.OpenAsync(ct);
            var error = await Assert.ThrowsAsync<ApiException>(() => service.EnqueueAsync(conn,
                new CurrentUser(source.ActorId, "admin", "INTERNAL", null), source.ProjectId,
                new ProjectCopyRequest { Name = "不可入队", IdempotencyKey = "worker-disabled-001" }, null, ct));
            Assert.Equal(503, error.Status);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM project_copy_jobs", cancellationToken: ct)));
        }
        finally { TryDeleteStorage(storage); }
    }

    [Fact(Timeout = 120_000)]
    public async Task WorkerRechecksDisabledRequesterBeforeCopying()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await MigratedTestDatabase.CreateOrSkipAsync(ct);
        var storage = NewStorage(database.Options);
        try
        {
            var source = await SeedAsync(database, storage, includeFile: false, ct);
            await using var provider = Services(database).BuildServiceProvider();
            var service = provider.GetRequiredService<ProjectCopyService>();
            var actor = new CurrentUser(source.ActorId, "admin", "INTERNAL", null);
            await using var conn = await database.Database.OpenAsync(ct);
            var accepted = await service.EnqueueAsync(conn, actor, source.ProjectId,
                new ProjectCopyRequest { Name = "禁用账号不得复制", IdempotencyKey = "disabled-requester-001" }, null, ct);
            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE users SET status='DISABLED' WHERE id=@Id", new { Id = source.ActorId }, cancellationToken: ct));
            Assert.True(await Worker(database, provider).RunNextAsync(ct));
            var state = await conn.QuerySingleAsync<JobState>(new CommandDefinition(
                "SELECT status AS Status,error AS Error FROM project_copy_jobs WHERE id=@Id",
                new { Id = accepted.JobId }, cancellationToken: ct));
            Assert.Equal("failed", state.Status);
            Assert.NotNull(state.Error);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM projects WHERE name='禁用账号不得复制'", cancellationToken: ct)));
        }
        finally { TryDeleteStorage(storage); }
    }

    [Fact(Timeout = 120_000)]
    public async Task JobReadIsDeniedAfterRequesterLosesProjectListPermission()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await MigratedTestDatabase.CreateOrSkipAsync(ct);
        var storage = NewStorage(database.Options);
        try
        {
            var source = await SeedAsync(database, storage, includeFile: false, ct);
            await using var provider = Services(database).BuildServiceProvider();
            var service = provider.GetRequiredService<ProjectCopyService>();
            await using var conn = await database.Database.OpenAsync(ct);
            const ulong limitedId = 99211;
            const ulong limitedRoleId = 99212;
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,status,must_change_password,failed_login_attempts,created_at,updated_at)
                VALUES(@UserId,'limited-copy-owner','unused','受限复制人','','INTERNAL','ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
                INSERT INTO roles(id,name,is_built_in,status) VALUES(@RoleId,'受限复制角色',0,'ACTIVE');
                INSERT INTO role_permissions(role_id,permission_id)
                SELECT @RoleId,id FROM permissions WHERE code IN ('project:view','project:create');
                -- The copy source belongs to someone else; ALL keeps the original "internal accounts see every project" premise.
                INSERT INTO role_data_scopes(role_id,domain,scope) VALUES(@RoleId,'project','ALL');
                INSERT INTO user_roles(user_id,role_id) VALUES(@UserId,@RoleId);
                """, new { UserId = limitedId, RoleId = limitedRoleId }, cancellationToken: ct));
            var limited = new CurrentUser(limitedId, "limited-copy-owner", "INTERNAL", null);
            Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => service.EnqueueAsync(conn, limited,
                source.ProjectId, new ProjectCopyRequest { Name = "缺少复制权限", IdempotencyKey = "copy-denied-001" }, null, ct))).Status);
            Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => service.ListJobsAsync(conn, limited, ct))).Status);
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO role_permissions(role_id,permission_id)
                SELECT @RoleId,id FROM permissions WHERE code='project:copy';
                """, new { RoleId = limitedRoleId }, cancellationToken: ct));
            var accepted = await service.EnqueueAsync(conn, limited, source.ProjectId,
                new ProjectCopyRequest { Name = "失去可见性任务", IdempotencyKey = "visibility-loss-001" }, null, ct);
            Assert.Equal(accepted.JobId, Assert.Single((await service.ListJobsAsync(conn, limited, ct)).Jobs).JobId);
            // Every internal account sees every project; without project:view it sees none.
            await conn.ExecuteAsync(new CommandDefinition("""
                DELETE rp FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id
                WHERE rp.role_id=@RoleId AND p.code='project:view';
                """, new { RoleId = limitedRoleId }, cancellationToken: ct));
            Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() =>
                service.GetJobAsync(conn, limited, accepted.JobId, ct))).Status);
            Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() =>
                service.ListJobsAsync(conn, limited, ct))).Status);
        }
        finally { TryDeleteStorage(storage); }
    }

    [Fact(Timeout = 120_000)]
    public async Task SupersededWorkerCannotTurnRecoverableJobIntoFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await MigratedTestDatabase.CreateOrSkipAsync(ct);
        var storage = NewStorage(database.Options);
        try
        {
            var source = await SeedAsync(database, storage, includeFile: false, ct);
            await using var provider = Services(database).BuildServiceProvider();
            var service = provider.GetRequiredService<ProjectCopyService>();
            await using var conn = await database.Database.OpenAsync(ct);
            var accepted = await service.EnqueueAsync(conn,
                new CurrentUser(source.ActorId, "admin", "INTERNAL", null), source.ProjectId,
                new ProjectCopyRequest { Name = "租约切换可恢复", IdempotencyKey = "lease-handoff-001" }, null, ct);
            var staleToken = Guid.NewGuid().ToString("N");
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE project_copy_jobs
                SET status='running',execution_token=@Token,worker_epoch=1,started_at=UTC_TIMESTAMP(6)
                WHERE id=@JobId;
                UPDATE project_copy_worker_state SET epoch=2 WHERE id=1;
                """, new { Token = staleToken, JobId = accepted.JobId }, cancellationToken: ct));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ExecuteJobAsync(accepted.JobId, staleToken, 1, ct));
            var afterStaleExecution = await conn.QuerySingleAsync<JobState>(new CommandDefinition(
                "SELECT status AS Status,error AS Error FROM project_copy_jobs WHERE id=@Id",
                new { Id = accepted.JobId }, cancellationToken: ct));
            Assert.Equal("running", afterStaleExecution.Status);
            Assert.Null(afterStaleExecution.Error);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM projects WHERE name='租约切换可恢复'", cancellationToken: ct)));

            var worker = Worker(database, provider);
            Assert.Equal(1, await worker.RecoverInterruptedJobsAsync(ct));
            Assert.Equal("pending", (await service.GetJobAsync(conn,
                new CurrentUser(source.ActorId, "admin", "INTERNAL", null), accepted.JobId, ct)).Status);
        }
        finally { TryDeleteStorage(storage); }
    }

    private static IServiceCollection Services(MigratedTestDatabase database)
    {
        var audit = new AuditService([]);
        return new ServiceCollection()
            .AddSingleton(database.Database)
            .AddSingleton(database.Options)
            .AddSingleton(audit)
            .AddSingleton<IProjectRealtimePublisher, NoOpPublisher>()
            .AddScoped<ProjectCopyService>();
    }

    [Fact]
    public async Task WakeSignalReleasesAnIdleWaitAndCoalescesRepeatedRings()
    {
        var ct = TestContext.Current.CancellationToken;
        var signal = new ProjectCopyWakeSignal();
        signal.Ring();
        signal.Ring();
        var started = System.Diagnostics.Stopwatch.StartNew();
        await signal.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5));

        started.Restart();
        await signal.WaitAsync(TimeSpan.FromMilliseconds(200), ct);
        Assert.True(started.Elapsed >= TimeSpan.FromMilliseconds(150));
    }

    private static ProjectCopyWorker Worker(MigratedTestDatabase database, IServiceProvider provider) => new(
        database.Database, database.Options, provider.GetRequiredService<IServiceScopeFactory>(),
        NullLogger<ProjectCopyWorker>.Instance);

    private static string NewStorage(AppOptions options)
    {
        var storage = Path.Combine(Path.GetTempPath(), "yf-background-copy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storage);
        options.StorageRoot = storage;
        return storage;
    }

    private static async Task<Seed> SeedAsync(
        MigratedTestDatabase database, string storage, bool includeFile, CancellationToken ct)
    {
        await using var conn = await database.Database.OpenAsync(ct);
        var actorId = await conn.ExecuteScalarAsync<ulong>(new CommandDefinition(
            "SELECT id FROM users WHERE employee_no='admin'", cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE users SET must_change_password=0,status='ACTIVE' WHERE id=@ActorId",
            new { ActorId = actorId }, cancellationToken: ct));
        const ulong supplierId = 99101;
        const ulong partId = 99102;
        const ulong priorityId = 99103;
        const ulong robotTypeId = 99104;
        const ulong projectId = 99112;
        await conn.ExecuteAsync(new CommandDefinition($"""
            INSERT INTO suppliers(id,name,status,created_at,updated_at)
            VALUES({supplierId},'后台复制供应商','ACTIVE',UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO robot_parts(id,supplier_id,part_number,model,sort_no,status)
            VALUES({partId},{supplierId},'ASYNC-PART','异步复制型号',1,'ACTIVE');
            INSERT INTO project_dictionaries(id,type,name,parent_id,sort_no,status)
            VALUES({priorityId},'PRIORITY','后台复制优先级',NULL,1,'ACTIVE'),
                  ({robotTypeId},'ROBOT_TYPE','后台复制 Robot 类型',NULL,1,'ACTIVE');
            INSERT INTO projects(id,name,description,supplier_id,status,created_by,machine_model,robot_part_id,responsible_user_id,section_id,priority_id,robot_type_id,robot_owner_name,expected_completion_date,created_at,updated_at)
            VALUES({projectId},'后台复制源项目','测试',{supplierId},'TERMINATED',@ActorId,'M1',{partId},@ActorId,NULL,{priorityId},{robotTypeId},'Robot 负责人','2026-12-31',UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO roles(id,name,is_built_in,status) VALUES(99105,'后台复制厂商角色',0,'ACTIVE');
            INSERT INTO role_permissions(role_id,permission_id) SELECT 99105,id FROM permissions WHERE code IN ('project:view','file:upload');
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at)
            VALUES(99106,'async-supplier','unused','后台复制厂商','','SUPPLIER',{supplierId},'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(99106,99105);
            INSERT INTO project_work_orders(project_id,work_order_no,sort_no) VALUES({projectId},'WO-ASYNC',0);
            """, new { ActorId = actorId }, cancellationToken: ct));

        var bytes = "durable-independent-copy"u8.ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        const string relative = "files/2026/09/background-source.txt";
        if (includeFile)
        {
            var path = Path.Combine(storage, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes, ct);
            await conn.ExecuteAsync(new CommandDefinition($"""
                INSERT INTO files(id,project_id,uploader_id,direction,original_name,stored_name,ext,size_bytes,mime_type,sha256,storage_path,status,created_at)
                VALUES(99121,{projectId},@ActorId,'C2S','后台源文件.txt','background-source.txt','txt',@Size,'text/plain',@Sha,@Path,'AVAILABLE',UTC_TIMESTAMP(3))
                """, new { ActorId = actorId, Size = bytes.Length, Sha = sha, Path = relative }, cancellationToken: ct));
            await FileBlobBackfill.RunAsync(database.Database, storage, ct);
        }
        return new(actorId, projectId, priorityId, bytes, sha, relative);
    }

    private static void TryDeleteStorage(string path) { try { Directory.Delete(path, recursive: true); } catch { } }

    private sealed record Seed(ulong ActorId, ulong ProjectId, ulong PriorityId,
        byte[] Bytes, string Sha256, string StoragePath);
    private sealed class CopiedFile
    {
        public ulong Id { get; init; }
        public ulong? BlobId { get; init; }
        public string StoragePath { get; init; } = "";
        public string Sha256 { get; init; } = "";
    }
    private sealed class JobState { public string Status { get; init; } = ""; public string? Error { get; init; } }
    private sealed class NoOpPublisher : IProjectRealtimePublisher
    {
        public Task PublishAsync(ulong projectId, string kind, CancellationToken ct = default) => Task.CompletedTask;
    }
}
