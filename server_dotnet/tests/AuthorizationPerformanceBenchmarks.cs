using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Dapper;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Tests;

/// <summary>
/// Opt-in measurement of the authorization write path: what the version fingerprint and the draft preview add to a save.
/// Skipped unless YF_PERF_BENCHMARK=1; writes timings and the number of SQL statements per call to .artifacts/tests/perf/.
/// A database behind a tunnel inflates every millisecond figure, so compare the statement counts and the relative cost.
/// </summary>
[Collection(ConnectionLifecycleCollectionDefinition.Name)]
public sealed class AuthorizationPerformanceBenchmarks
{
    private const int Rounds = 8;
    private const int Members = 300;
    private const ulong RoleId = 9_101;
    private const ulong UserId = 9_201;

    [Fact(Timeout = 900_000)]
    public async Task AuthorizationSavesAndPreviews()
    {
        if (Environment.GetEnvironmentVariable("YF_PERF_BENCHMARK") != "1") Assert.Skip("Set YF_PERF_BENCHMARK=1 to run");
        var ct = TestContext.Current.CancellationToken;
        await using var database = await MigratedTestDatabase.CreateOrSkipAsync(ct);
        await database.ExecuteAsync("""
            UPDATE users SET must_change_password=0 WHERE id=1;
            INSERT INTO departments(id,name,parent_id,sort_no,status,kind) VALUES(9301,'bench-dept',NULL,1,'ACTIVE','DIVISION');
            INSERT INTO roles(id,name,status,is_built_in) VALUES(9101,'bench role','ACTIVE',0);
            INSERT INTO role_permissions(role_id,permission_id)
                SELECT 9101,id FROM permissions WHERE type='ACTION' AND code NOT LIKE 'oem:%' LIMIT 40;
            """, null, ct);
        var rows = new StringBuilder("INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,department_id,status,must_change_password) VALUES ");
        for (var i = 0; i < Members; i++)
            rows.Append(CultureInfo.InvariantCulture, $"{(i == 0 ? "" : ",")}({UserId + (ulong)i},'bench{i}','unused','Bench {i}','','INTERNAL',9301,'ACTIVE',0)");
        await database.ExecuteAsync(rows.ToString(), null, ct);
        await database.ExecuteAsync("INSERT INTO user_roles(user_id,role_id) SELECT id,9101 FROM users WHERE employee_no LIKE 'bench%'", null, ct);
        await database.ExecuteAsync("""
            INSERT INTO user_permission_overrides(user_id,permission_id,effect)
                SELECT 9201,id,'GRANT' FROM permissions WHERE code IN ('log:view','dict:view','dict:create') ;
            INSERT INTO user_data_scopes(user_id,domain,scope) VALUES(9201,'project','ORG');
            """, null, ct);
        ulong[] permissionIds;
        await using (var connection = await database.Database.OpenAsync(ct))
            permissionIds = (await connection.QueryAsync<ulong>("SELECT permission_id FROM role_permissions WHERE role_id=9101")).ToArray();
        var logViewId = await database.ScalarAsync<ulong>("SELECT id FROM permissions WHERE code='log:view'", ct);

        var factory = EfTestSupport.DbContextFactory(database.Options);
        var users = new UserService(factory, new PermissionService(), new AuditService([]));
        var roles = new RoleService(factory, new PermissionService(), new AuditService([]));
        var admin = new CurrentUser(1, "admin", "INTERNAL", null);

        var userVersion = (await users.UpdateAsync(admin, UserId, new(RealName: "Bench start"), ct)).AuthorizationVersion;
        var roleVersion = (await roles.SetAuthorizationAsync(admin, RoleId, new(PermissionIds: permissionIds), ct)).Role.AuthorizationVersion;
        var toggle = 0;
        var overrides = new[] { new PermissionOverride(logViewId, "GRANT") };
        var benchmarks = new (string Name, Func<Task> Run)[]
        {
            ("user save, name only, no version", async () =>
                userVersion = (await users.UpdateAsync(admin, UserId, new(RealName: "Bench a" + (toggle++ % 2)), ct)).AuthorizationVersion),
            ("user save, name only, with version", async () =>
                userVersion = (await users.UpdateAsync(admin, UserId, new(RealName: "Bench b" + (toggle++ % 2), ExpectedAuthorizationVersion: userVersion), ct)).AuthorizationVersion),
            ("user save, personal override, with version", async () =>
                userVersion = (await users.UpdateAsync(admin, UserId, new(PermissionOverrides: overrides, ExpectedAuthorizationVersion: userVersion), ct)).AuthorizationVersion),
            ("user scope preview with an override draft", async () =>
                await users.PreviewScopesAsync(admin, new(RoleId, 9301, UserId, null, overrides), ct)),
            ("user access read (permission tab)", async () => await users.GetAccessAsync(admin, UserId, ct)),
            ("role save, same permissions, no version", async () =>
                roleVersion = (await roles.SetAuthorizationAsync(admin, RoleId, new(PermissionIds: permissionIds), ct)).Role.AuthorizationVersion),
            ("role save, same permissions, with version", async () =>
                roleVersion = (await roles.SetAuthorizationAsync(admin, RoleId, new(PermissionIds: permissionIds, ExpectedAuthorizationVersion: roleVersion), ct)).Role.AuthorizationVersion),
        };

        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"Role with {permissionIds.Length} permissions bound to {Members} accounts; {Rounds} rounds, first is warm-up");
        foreach (var (name, run) in benchmarks)
        {
            var times = new List<double>();
            var statements = 0;
            for (var round = 0; round < Rounds; round++)
            {
                using var counter = new SqlCounter();
                var watch = Stopwatch.StartNew();
                await run();
                times.Add(watch.Elapsed.TotalMilliseconds);
                if (round == Rounds - 1) statements = counter.Count;
            }
            var measured = times.Skip(1).Order().ToArray();
            report.AppendLine(CultureInfo.InvariantCulture,
                $"{name,-46} median {measured[measured.Length / 2],7:F0} ms   min {measured[0],6:F0}   max {measured[^1],6:F0}   SQL statements {statements,3}");
        }

        var directory = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".artifacts", "tests", "perf");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, $"authorization-{DateTime.Now:yyyyMMdd-HHmmss}.txt"), report.ToString(), ct);
        TestContext.Current.SendDiagnosticMessage(report.ToString());
    }

    private sealed class SqlCounter : IDisposable
    {
        private readonly ActivityListener listener;
        private int count;

        public SqlCounter()
        {
            listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "MySqlConnector",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    var sql = activity.GetTagItem("db.statement") as string ?? activity.GetTagItem("db.query.text") as string;
                    if (!string.IsNullOrWhiteSpace(sql)) Interlocked.Increment(ref count);
                },
            };
            ActivitySource.AddActivityListener(listener);
        }

        public int Count => Volatile.Read(ref count);
        public void Dispose() => listener.Dispose();
    }
}
