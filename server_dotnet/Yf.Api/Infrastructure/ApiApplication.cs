using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Announcements;
using Yf.Api.Modules.Files;
using Yf.Api.Modules.Identity;
using Yf.Api.Modules.Oem;
using Yf.Api.Modules.Oem.Storage;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.Projects;
using Yf.Api.Modules.SystemManagement;

namespace Yf.Api.Infrastructure;

public static class ApiApplication
{
    public static async Task<WebApplication?> BuildAsync(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var initializeDatabase = args.Contains("--initialize-database", StringComparer.Ordinal);
        var migrateDatabase = args.Contains("--migrate-database", StringComparer.Ordinal);
        var oemMarkRestored = args.Contains("--oem-mark-restored", StringComparer.Ordinal);
        var inspectDevelopment = args.Contains("--inspect-development-data", StringComparer.Ordinal);
        var resetDevelopment = args.Contains("--reset-development-data", StringComparer.Ordinal);
        var checkDevelopmentReadiness = args.Contains("--check-development-readiness", StringComparer.Ordinal);
        var convertFileBlobs = args.Contains("--convert-file-blobs", StringComparer.Ordinal);
        var removeLegacyContent = args.Contains("--remove-legacy-content", StringComparer.Ordinal);
        // --set-storage-path <COLLAB|OEM|LOG> <absolute path>: offline repoint after a restore onto another server.
        var setStoragePathIndex = Array.IndexOf(args, "--set-storage-path");
        var setStoragePath = setStoragePathIndex >= 0;
        string[]? storagePathArguments = null;
        if (setStoragePath)
        {
            if (setStoragePathIndex + 2 >= args.Length)
                throw new ArgumentException("--set-storage-path requires a kind (COLLAB, OEM or LOG) and an absolute path.");
            storagePathArguments = [args[setStoragePathIndex + 1], args[setStoragePathIndex + 2]];
            args = args.Where((_, index) => index < setStoragePathIndex || index > setStoragePathIndex + 2).ToArray();
        }
        if (removeLegacyContent && !convertFileBlobs)
            throw new ArgumentException("--remove-legacy-content is only valid together with --convert-file-blobs.");
        if (new[] { initializeDatabase, migrateDatabase, inspectDevelopment, resetDevelopment, checkDevelopmentReadiness, convertFileBlobs, oemMarkRestored, setStoragePath }.Count(value => value) > 1)
        {
            if (checkDevelopmentReadiness)
            {
                WriteDevelopmentReadiness(DevelopmentReadiness.ConfigurationFailure("operation-conflict"));
                return null;
            }
            throw new ArgumentException("Choose one database operation.");
        }
        args = args.Where(x => x is not ("--initialize-database" or "--migrate-database" or "--inspect-development-data" or "--reset-development-data" or "--check-development-readiness" or "--convert-file-blobs" or "--remove-legacy-content" or "--oem-mark-restored")).ToArray();
        if (checkDevelopmentReadiness)
        {
            DevelopmentReadinessReport result;
            try
            {
                var readinessBuilder = CreateConfiguredBuilder(args);
                configure?.Invoke(readinessBuilder);
                var readinessOptions = readinessBuilder.Configuration.GetSection("App").Get<AppOptions>() ?? new();
                using var readinessTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                result = await DevelopmentReadiness.CheckAsync(
                    readinessOptions, readinessBuilder.Environment.ContentRootPath, readinessTimeout.Token);
            }
            catch (OperationCanceledException)
            {
                result = DevelopmentReadiness.TimeoutFailure();
            }
            catch
            {
                // This diagnostic is intentionally safe to paste into tickets: never emit
                // configuration values, paths, connection strings, or exception messages.
                result = DevelopmentReadiness.ConfigurationFailure("configuration-invalid");
            }
            WriteDevelopmentReadiness(result);
            return null;
        }
        var builder = CreateConfiguredBuilder(args);
        var options = builder.Configuration.GetSection("App").Get<AppOptions>() ?? new();
        options.Validate();
        options.ValidateCookieSecurity(builder.Environment.IsDevelopment());
        options.ValidateStorageLocation(builder.Environment.ContentRootPath);
        if (inspectDevelopment || resetDevelopment)
        {
            // Reset/inspect act on the effective storage paths when the database already manages them.
            await StorageLocationBootstrap.ApplyAsync(options, builder.Environment.ContentRootPath, seed: false);
            if (options.StorageFallbackRoot is not null || options.OemStorageFallbackRoot is not null)
                throw new InvalidOperationException("A storage migration is unfinished; complete or cancel it first.");
            var result = resetDevelopment
                ? await DevelopmentDataReset.ResetAsync(options, builder.Configuration["confirm-database"], builder.Configuration["confirm-storage-root"])
                : await DevelopmentDataReset.InspectAsync(options);
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
            {
                WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            }));
            return null;
        }
        if (initializeDatabase)
        {
            await EfDatabaseLifecycle.InitializeEmptyAsync(new AppDb(options));
            return null;
        }
        if (migrateDatabase)
        {
            await EfDatabaseLifecycle.MigrateAsync(new AppDb(options));
            return null;
        }
        if (setStoragePath)
        {
            await EfDatabaseLifecycle.ValidateReadyAsync(new AppDb(options));
            await StorageLocationBootstrap.SetPathOfflineAsync(options, storagePathArguments![0], storagePathArguments[1]);
            Console.WriteLine("Storage path updated; files were not moved.");
            return null;
        }
        if (oemMarkRestored)
        {
            await EfDatabaseLifecycle.ValidateReadyAsync(new AppDb(options));
            await Yf.Api.Modules.Oem.Maintenance.OemReconcileService.MarkRestoredAsync(new AppDb(options));
            Console.WriteLine("OEM storage reconciliation required; OEM file access stays closed until reconciliation completes.");
            return null;
        }
        await EfDatabaseLifecycle.PrepareStartupAsync(options);
        // The effective storage paths live in storage_locations (system settings); the configured ones only seed it.
        await StorageLocationBootstrap.ApplyAsync(options, builder.Environment.ContentRootPath, seed: true);
        // Retention and upload quotas are maintained on the system settings page; the configured values only seed them.
        await RuntimeSettings.ApplyAsync(options, seed: true);
        if (convertFileBlobs)
        {
            if (options.StorageFallbackRoot is not null)
                throw new InvalidOperationException("A storage migration is unfinished; complete or cancel it first.");
            // One-shot maintenance step, run while the site is stopped: copying and hashing every legacy
            // file can take far longer than the IIS startup limit, so normal startup only validates.
            var converted = await FileBlobBackfill.RunAsync(new AppDb(options), options.StorageRoot);
            var removed = removeLegacyContent
                ? await FileBlobBackfill.RemoveLegacyContentAsync(new AppDb(options), options.StorageRoot)
                : ((int Files, ulong Bytes)?)null;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                convertedFiles = converted,
                removedLegacyFiles = removed?.Files,
                removedLegacyBytes = removed?.Bytes,
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return null;
        }
        await FileBlobBackfill.EnsureConvertedAsync(new AppDb(options), options.StorageRoot);
        var fileLogger = FileLogging.Configure(builder, options);
        builder.WebHost.ConfigureKestrel(k => { k.AddServerHeader = false; k.Limits.MaxRequestBodySize = 64L * 1024 * 1024; });
        builder.Services.Configure<IISServerOptions>(o => o.MaxRequestBodySize = 64L * 1024 * 1024);
        builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(options).AddSingleton<AppDb>().AddSingleton<AccessService>().AddSingleton<AuditService>();
        builder.Services.AddHostedService<AppRunningLease>();
        builder.Services.AddHostedService<LogRetentionWorker>();
        var efConnectionString = AppDb.BuildConnectionString(options);
        builder.Services.AddPooledDbContextFactory<YfDbContext>(db => db.UseMySql(
            efConnectionString, EfDb.ServerVersion)
            .ReplaceService<IMigrator, PreflightMySqlMigrator>()
            .AddInterceptors(UtcDatabaseSession.Instance));
        builder.Services.AddIdentityModule().AddAdminModule().AddProjectsModule().AddFilesModule().AddSystemModule().AddOemModule().AddOutsourceModule().AddAnnouncementModule();
        builder.Services.AddCors(cors => cors.AddDefaultPolicy(policy => policy
            .WithOrigins([.. options.AllowedWebOrigins])
            .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
        configure?.Invoke(builder);
        var app = builder.Build();
        var webSocketOptions = new WebSocketOptions();
        foreach (var origin in options.AllowedWebOrigins) webSocketOptions.AllowedOrigins.Add(origin);
        var webRoot = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
        var appBuild = AppBuildStamp.Read(webRoot);
        FileLogging.UseRequestLogging(app, fileLogger);
        app.UseWebSockets(webSocketOptions);
        app.UseMiddleware<ApiErrorMiddleware>();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            // Native downloads are navigated in a hidden same-origin frame so the SPA can read a JSON
            // error page and show its reason; every other response stays unframeable.
            var sameOriginFrame = IdentityMiddleware.IsNativeDownloadRequest(context.Request);
            context.Response.Headers.XFrameOptions = sameOriginFrame ? "SAMEORIGIN" : "DENY";
            // frame-ancestors is ignored in a meta CSP. Keep the SPA's generated script hashes
            // and preview policy intact, and add the framing rule at the HTTP boundary.
            context.Response.Headers.ContentSecurityPolicy = sameOriginFrame
                ? "frame-ancestors 'self'" : "frame-ancestors 'none'";
            if (sameOriginFrame || ApiRequestPolicy.IsFileContent(context.Request))
            {
                context.Response.Headers.ContentSecurityPolicy += "; default-src 'none'; img-src 'self' data:; media-src 'self'; sandbox allow-same-origin";
                context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            }
            // HTTPS-only deployments: keep browsers from ever downgrading to HTTP. Subdomains are
            // left out because other intranet services may still share the parent domain over HTTP.
            if (context.Request.IsHttps) context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.Headers.CacheControl = "private, no-store";
                // Lets a tab still running an older release notice the new one (web/src/api/appBuild.ts).
                if (appBuild is not null) context.Response.Headers[AppBuildStamp.HeaderName] = appBuild;
                var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }
                    && !ApiRequestPolicy.IsChunkUpload(context.Request))
                    limit.MaxRequestBodySize = ProjectsModule.IsMessageImageUpload(context.Request)
                        ? MessageService.MultipartRequestLimitBytes
                        : AnnouncementAssetEndpoints.IsUpload(context.Request)
                            ? AnnouncementAssetEndpoints.RequestLimit
                        : OutsourceModule.IsMesImport(context.Request)
                            ? OutsourceModule.MesImportRequestLimitBytes
                            : 2L * 1024 * 1024;
            }
            await next(context);
        });
        // Resolve default documents and immutable public files before routing. If routing runs first,
        // the SPA fallback captures "/" before DefaultFiles can rewrite it to "/index.html".
        UsePublicStaticFilesBeforeRouting(app);
        app.UseCors();
        app.UseMiddleware<IdentityMiddleware>();
        app.MapIdentityModule().MapAdminModule().MapProjectsModule().MapFilesModule().MapSystemModule().MapProjectRealtime().MapOemModule().MapOutsourceModule().MapAnnouncementModule();
        var healthProbe = new DatabaseHealthProbe();
        // Storage writes cost more than a ping and the disk changes state rarely: reuse a healthy result longer.
        var storageProbe = new DatabaseHealthProbe(healthyCacheDuration: DatabaseHealthProbe.StorageHealthyCacheDuration);
        var oemStorageProbe = new DatabaseHealthProbe(healthyCacheDuration: DatabaseHealthProbe.StorageHealthyCacheDuration);
        app.MapGet("/health", async (IDbContextFactory<YfDbContext> factory, OemStorage oemStorage, ILogger<DatabaseHealthProbe> logger, CancellationToken ct) =>
        {
            // Anonymous: report only up/down per dependency, never paths or error text.
            var db = await healthProbe.IsUpAsync(factory, ct);
            var collaborationUp = await storageProbe.IsUpAsync(token => DevelopmentReadiness.ProbeRootAsync(options.StorageRoot, token), ct);
            // Root() creates a missing directory the way the first upload would, so a new site is not reported down.
            var oemUp = !oemStorage.IsConfigured
                || await oemStorageProbe.IsUpAsync(token => DevelopmentReadiness.ProbeRootAsync(oemStorage.Root(), token), ct);
            var storage = collaborationUp && oemUp;
            if (!storage && !ct.IsCancellationRequested)
                logger.LogWarning("Health check: storage is not writable (collaboration {Collaboration}, ODM/OEMA {Oem}).",
                    collaborationUp ? "up" : "down", oemUp ? "up" : "down");
            var body = new { status = db && storage ? "ok" : "degraded", db = db ? "up" : "down", storage = storage ? "up" : "down" };
            return db && storage ? Results.Json(body) : Results.Json(body, statusCode: 503);
        });
        app.Map("/api/{**path}", () => Results.Json(new ApiErrorResponse(40401, "接口不存在"), statusCode: 404));
        if (File.Exists(Path.Combine(webRoot, "index.html")))
            // Deep links get the same revalidation as index.html itself, or a stale shell outlives a release.
            app.MapFallbackToFile("index.html", new StaticFileOptions
            {
                OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
            });
        return app;
    }

    internal static void UsePublicStaticFilesBeforeRouting(IApplicationBuilder app)
    {
        var environment = app.ApplicationServices.GetRequiredService<IWebHostEnvironment>();
        environment.WebRootFileProvider = PublicStaticFileProvider.Create(environment);
        app.UseDefaultFiles();
        app.UsePrecompressedStaticFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            // Vite emits content-hashed file names under /assets, so those never change in place.
            OnPrepareResponse = context => context.Context.Response.Headers.CacheControl =
                context.File.Name == "index.html" ? "no-cache"
                : context.Context.Request.Path.StartsWithSegments("/assets") ? "public,max-age=31536000,immutable"
                : "public,max-age=3600"
        });
        app.UseRouting();
    }

    private static WebApplicationBuilder CreateConfiguredBuilder(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
        var externalConfig = Environment.GetEnvironmentVariable("YF_CONFIG_PATH");
        if (!string.IsNullOrWhiteSpace(externalConfig))
        {
            if (!Path.IsPathFullyQualified(externalConfig)) throw new InvalidOperationException("YF_CONFIG_PATH must be an absolute file path.");
            builder.Configuration.AddJsonFile(externalConfig, optional: false, reloadOnChange: false);
        }
        builder.Configuration.AddEnvironmentVariables().AddCommandLine(args);
        return builder;
    }

    private static void WriteDevelopmentReadiness(DevelopmentReadinessReport result)
    {
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        }));
        Environment.ExitCode = result.ReadyForStartup ? 0 : 1;
    }
}

/// <summary>
/// The anonymous health endpoint must not let callers drive one database connection per request.
/// Concurrent probes share one in-flight check, and a healthy result is reused briefly. A failed
/// check is not cached, so startup polling sees the database as soon as it becomes reachable.
/// </summary>
internal sealed class DatabaseHealthProbe(Func<DateTime>? clock = null, TimeSpan? healthyCacheDuration = null)
{
    internal static readonly TimeSpan HealthyCacheDuration = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan StorageHealthyCacheDuration = TimeSpan.FromSeconds(30);
    private readonly TimeSpan cacheDuration = healthyCacheDuration ?? HealthyCacheDuration;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Func<DateTime> clock = clock ?? (() => DateTime.UtcNow);
    private long healthyUntilTicks;

    internal async Task<bool> IsUpAsync(IDbContextFactory<YfDbContext> factory, CancellationToken ct) =>
        await IsUpAsync(async token =>
        {
            await using var context = await factory.CreateDbContextAsync(token);
            return await context.Database.CanConnectAsync(token);
        }, ct);

    internal async Task<bool> IsUpAsync(Func<CancellationToken, Task<bool>> probe, CancellationToken ct)
    {
        if (clock().Ticks < Interlocked.Read(ref healthyUntilTicks)) return true;
        try { await gate.WaitAsync(ct); }
        catch (OperationCanceledException) { return false; }
        try
        {
            if (clock().Ticks < Interlocked.Read(ref healthyUntilTicks)) return true;
            bool up;
            try { up = await probe(ct); }
            catch { up = false; }
            Interlocked.Exchange(ref healthyUntilTicks, up ? (clock() + cacheDuration).Ticks : 0);
            return up;
        }
        finally { gate.Release(); }
    }
}
