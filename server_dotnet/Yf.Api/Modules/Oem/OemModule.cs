using Yf.Api.Infrastructure;
using Yf.Api.Modules.Identity;
using Yf.Api.Modules.Oem.Admin;
using Yf.Api.Modules.Oem.Approval;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Delivery;
using Yf.Api.Modules.Oem.Identity;
using Yf.Api.Modules.Oem.Maintenance;
using Yf.Api.Modules.Oem.Notifications;
using Yf.Api.Modules.Oem.Policies;
using Yf.Api.Modules.Oem.Storage;
using Yf.Api.Modules.Oem.Transfers;
using Yf.Api.Modules.Oem.Uploads;
using Yf.Api.Modules.Oem.Validation;

namespace Yf.Api.Modules.Oem;

/// <summary>
/// Composition root of the OEM business line. Each feature slice (identity, directory,
/// policies, approval, transfers, uploads, validation, delivery, purge, reconcile,
/// notifications) registers its own services and maps its own endpoints here; the
/// rest of the application only calls <see cref="AddOemModule"/> and <see cref="MapOemModule"/>.
/// </summary>
public static class OemModule
{
    public static IServiceCollection AddOemModule(this IServiceCollection services)
    {
        services.AddSingleton<OemAuditWriter>();

        // Identity slice: the realm plugs into the shared authentication middleware.
        services.AddSingleton<OemIdentityExtension>();
        services.AddSingleton<IRealmIdentityExtension>(provider => provider.GetRequiredService<OemIdentityExtension>());
        services.AddSingleton<OemAuthService>();

        // Directory slice: vendors and vendor accounts.
        services.AddSingleton<OemDirectoryService>();

        // Policy slice: retention templates and the oem.* parameter pages.
        services.AddSingleton<OemRetentionTemplateService>();
        services.AddSingleton<OemSettingsService>();

        // Approval slice: template administration and planning.
        services.AddSingleton<ApprovalPlanningService>();
        services.AddSingleton<OemFlowTemplateService>();
        services.AddSingleton<OemApprovalEngine>();
        services.AddSingleton<OemApprovalService>();

        // Transfer slice: drafts, sending, progression (process manager) and read model.
        services.AddSingleton<OemEventDispatcher>();

        // Notification slice: domain events become queued mail; the shared mail worker asks
        // the OEM policy (not the collaboration switches) whether each OEM mail may still go out.
        services.AddSingleton<IOemEventHandler, OemNotificationHandler>();
        services.AddSingleton<Yf.Api.Modules.SystemManagement.IOutboxRecipientPolicy, OemOutboxPolicy>();
        services.AddSingleton<OemTransferProgression>();
        services.AddSingleton<OemTransferService>();
        services.AddSingleton<OemTransferReader>();

        // Storage, upload and file-validation slices.
        services.AddSingleton<OemStorage>();
        services.AddSingleton<OemUploadService>();
        services.AddSingleton<OemFileValidationPipeline>();
        services.AddSingleton<OemPromotionService>();
        services.AddSingleton<OemFileValidationService>();

        // Delivery, purge and reconciliation slices.
        services.AddSingleton<OemDownloadGrantService>();
        services.AddSingleton<OemDownloadRateLimiter>();
        services.AddSingleton<OemDeliveryService>();
        services.AddSingleton<OemPurgeService>();
        services.AddSingleton<OemReconcileService>();
        services.AddSingleton<IOemStartupStep>(provider => provider.GetRequiredService<OemReconcileService>());
        services.AddSingleton<OemSessionCleanupService>();
        services.AddSingleton<OemAuditQueryService>();

        // Background duties, driven by one composite hosted worker.
        services.AddSingleton<IOemBackgroundJob>(provider => new DelegateOemJob("validate", TimeSpan.FromSeconds(3),
            ct => provider.GetRequiredService<OemFileValidationService>().RunOnceAsync(ct)));
        services.AddSingleton<IOemBackgroundJob>(provider => new DelegateOemJob("promote", TimeSpan.FromSeconds(5),
            ct => provider.GetRequiredService<OemPromotionService>().RunOnceAsync(ct)));
        services.AddSingleton<IOemBackgroundJob>(provider => new DelegateOemJob("upload-expiry", TimeSpan.FromMinutes(5),
            ct => provider.GetRequiredService<OemUploadService>().ExpireStaleSessionsAsync(ct)));
        services.AddSingleton<IOemBackgroundJob>(provider => new DelegateOemJob("approval-health", TimeSpan.FromMinutes(2),
            ct => provider.GetRequiredService<OemApprovalService>().RevalidateActiveInstancesAsync(ct)));
        services.AddSingleton<IOemBackgroundJob>(provider => new DelegateOemJob("purge", TimeSpan.FromSeconds(30),
            ct => provider.GetRequiredService<OemPurgeService>().RunOnceAsync(ct)));
        services.AddSingleton<IOemBackgroundJob>(provider => new DelegateOemJob("draft-expiry", TimeSpan.FromHours(1),
            ct => provider.GetRequiredService<OemPurgeService>().ExpireDraftsAsync(provider.GetRequiredService<OemTransferService>(), ct)));
        services.AddSingleton<IOemBackgroundJob>(provider => new DelegateOemJob("reconcile", TimeSpan.FromMinutes(10),
            ct => provider.GetRequiredService<OemReconcileService>().RunOnceAsync(ct)));
        services.AddSingleton<IOemBackgroundJob>(provider => new DelegateOemJob("session-cleanup", TimeSpan.FromHours(1),
            ct => provider.GetRequiredService<OemSessionCleanupService>().RunOnceAsync(ct)));
        services.AddHostedService<OemBackgroundWorker>();
        return services;
    }

    public static IEndpointRouteBuilder MapOemModule(this IEndpointRouteBuilder endpoints)
    {
        var root = endpoints.MapGroup(OemApi.Prefix);
        OemIdentityEndpoints.Map(root);
        OemDeliveryEndpoints.MapCookieAuthenticated(root);

        // Everything except the auth group requires a resolved OEM actor (internal staff or OEM account).
        var secured = root.MapGroup(string.Empty).AddEndpointFilter<OemAccessFilter>();
        OemDirectoryEndpoints.Map(secured);
        OemPolicyEndpoints.Map(secured);
        OemTransferEndpoints.Map(secured);
        OemDeliveryEndpoints.MapSecured(secured);
        // A vendor's outsourcing list and electrical handoff action (外协清单契约 → 厂商查看).
        secured.MapGet("/outsource-items", (HttpContext c, Outsource.OutsourceVendorViewService s, CancellationToken ct) =>
            s.ListAsync(OemActorAccessor.Get(c), c.Request, ct)).Produces<Outsource.OutsourceVendorPageResponse>();
        secured.MapGet("/outsource-items/{id:long}/files",
            (ulong id, HttpContext c, Outsource.OutsourceVendorViewService s, CancellationToken ct) =>
                s.FilesAsync(OemActorAccessor.Get(c), id, ct));
        secured.MapGet("/outsource-items/{id:long}/function-spec",
            (ulong id, HttpContext c, Outsource.OutsourceVendorViewService s, Outsource.SpecAccessAudit audit, CancellationToken ct) =>
            {
                var actor = OemActorAccessor.Get(c);
                return audit.ListAsync(actor, id, () => s.FunctionSpecAsync(actor, id, ct), ct);
            });
        secured.MapGet("/outsource-items/{id:long}/function-spec/files/{fileId:long}/archive",
            (ulong id, ulong fileId, HttpContext c, Outsource.OutsourceVendorViewService s, Outsource.SpecAccessAudit audit, CancellationToken ct) =>
            {
                var actor = OemActorAccessor.Get(c);
                return audit.ArchiveAsync(c, actor, id, fileId, async () =>
                {
                    var (content, canPreview) = await s.ListFunctionSpecArchiveAsync(actor, id, fileId, ct);
                    var (_, listing) = await Outsource.SpecArchiveService.ListAsync(content, ct);
                    return (content, listing, canPreview);
                }, ct);
            });
        secured.MapGet("/outsource-items/{id:long}/function-spec/files/{fileId:long}/archive/{entryId:int}/content",
            (ulong id, ulong fileId, int entryId, string version, HttpContext c, Outsource.OutsourceVendorViewService s, Outsource.SpecAccessAudit audit, CancellationToken ct) =>
            {
                var actor = OemActorAccessor.Get(c);
                return audit.OpenAsync(c, actor, id, fileId, async () =>
                    await Outsource.SpecArchiveService.OpenAsync(await s.OpenFunctionSpecAsync(actor, id, fileId, ct), entryId, version, ct), ct);
            });
        secured.MapPost("/outsource-items/{id:long}/function-spec/batch-download",
            (ulong id, Outsource.SpecBatchDownloadRequest request, HttpContext c, Outsource.OutsourceVendorViewService s, Outsource.SpecAccessAudit audit, CancellationToken ct) =>
            {
                var actor = OemActorAccessor.Get(c);
                return audit.DownloadBatch(actor, id, request, fileId => s.DownloadFunctionSpecAsync(actor, id, fileId, ct));
            });
        secured.MapGet("/outsource-items/{id:long}/function-spec/files/{fileId:long}/download",
            (ulong id, ulong fileId, HttpContext c, Outsource.OutsourceVendorViewService s, Outsource.SpecAccessAudit audit, CancellationToken ct) =>
            {
                var actor = OemActorAccessor.Get(c);
                return audit.Download(actor, id, fileId, () => s.DownloadFunctionSpecAsync(actor, id, fileId, ct));
            });
        secured.MapGet("/outsource-items/{id:long}/function-spec/files/{fileId:long}/archive/{entryId:int}/download",
            (ulong id, ulong fileId, int entryId, string version, HttpContext c, Outsource.OutsourceVendorViewService s, Outsource.SpecAccessAudit audit, CancellationToken ct) =>
            {
                var actor = OemActorAccessor.Get(c);
                return audit.Download(actor, id, fileId, async () =>
                    await Outsource.SpecArchiveService.DownloadMemberAsync(await s.DownloadFunctionSpecAsync(actor, id, fileId, ct), entryId, version, ct), entryId, version);
            });
        secured.MapGet("/outsource-items/{id:long}/function-spec/files/{fileId:long}/content",
            (ulong id, ulong fileId, HttpContext c, Outsource.OutsourceVendorViewService s, Outsource.SpecAccessAudit audit, CancellationToken ct) =>
            {
                var actor = OemActorAccessor.Get(c);
                return audit.OpenAsync(c, actor, id, fileId, () => s.OpenFunctionSpecAsync(actor, id, fileId, ct), ct);
            });
        secured.MapPost("/outsource-items/{id:long}/function-spec/files/{fileId:long}/events",
            (ulong id, ulong fileId, Outsource.SpecEventRequest r, HttpContext c, Outsource.SpecAccessAudit audit, CancellationToken ct) =>
                audit.ReportAsync(OemActorAccessor.Get(c), id, fileId, r, ct));
        secured.MapPost("/outsource-items/{id:long}/electrical-handoff",
            (ulong id, Outsource.OutsourceElectricalHandoffRequest r, HttpContext c, Outsource.OutsourceVendorViewService s, CancellationToken ct) =>
                s.SetElectricalHandoffAsync(OemActorAccessor.Get(c), id, r, ct));
        secured.MapGet("/outsource-items/export", async (HttpContext c, Outsource.OutsourceVendorViewService s, CancellationToken ct) =>
        {
            var export = await s.ExportAsync(OemActorAccessor.Get(c), c.Request, ct);
            return Results.File(export.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", export.FileName);
        });
        secured.MapGet("/contacts", (HttpContext c, Outsource.OutsourceContactVendorService s, CancellationToken ct) =>
            s.GetAsync(OemActorAccessor.Get(c), ct)).Produces<Outsource.OemContactSheetResponse>();
        secured.MapPut("/contacts/header-note", (Outsource.OutsourceSheetHeaderNoteUpdate r, HttpContext c, Outsource.OutsourceContactVendorService s, CancellationToken ct) =>
            s.SaveHeaderNoteAsync(OemActorAccessor.Get(c), r, ct)).Produces<Outsource.OemContactSheetResponse>();
        secured.MapPut("/contacts/vendor-projects", (Outsource.OemVendorProjectUpdate r, HttpContext c, Outsource.OutsourceContactVendorService s, CancellationToken ct) =>
            s.SaveVendorProjectAsync(OemActorAccessor.Get(c), r, ct)).Produces<Outsource.OemContactSheetResponse>();
        secured.MapGet("/contacts/export", async (HttpContext c, Outsource.OutsourceContactVendorService s, CancellationToken ct) =>
        {
            var export = await s.ExportAsync(OemActorAccessor.Get(c), ct);
            return Results.File(export.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", export.FileName);
        });
        return endpoints;
    }
}
