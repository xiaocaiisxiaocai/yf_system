using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Approval;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Data;
using Yf.Api.Modules.Oem.Notifications;
using Yf.Api.Modules.Oem.Policies;
using Yf.Api.Modules.Oem.Storage;
using Yf.Api.Modules.Oem.Validation;

namespace Yf.Api.Modules.Oem.Transfers;

/// <remarks>
/// Retention is always the unified active policy; senders cannot choose it. A legacy
/// <c>retentionTemplateId</c> member in the body is ignored by System.Text.Json.
/// </remarks>
public sealed record TransferCreate(
    string? Title = null,
    string? Description = null,
    ulong? OemCompanyId = null,
    ulong? OutsourceItemId = null,
    /// <summary>Several work orders of one vendor for one transfer; the first becomes <c>OutsourceItemId</c>.</summary>
    ulong[]? OutsourceItemIds = null);
public sealed record TransferUpdate(
    string? Title = null,
    string? Description = null,
    ulong? Version = null);
public sealed record TransferVersionRequest(ulong? Version);
/// <summary>
/// Send a draft. A vendor sending files also names the company staff to notify (from its notification list) and signs with
/// the name of one of its registered contacts.
/// </summary>
public sealed record TransferSendRequest(ulong? Version, ulong[]? RecipientUserIds, string? SignerName = null);

/// <summary>
/// Transfer drafts, sending, listing and detail. The direction is always derived from
/// the caller's realm. Visibility and content rights come from <see cref="TransferAccess"/>;
/// what happens after sending is decided by <see cref="OemTransferProgression"/>.
/// </summary>
public sealed class OemTransferService(
    IDbContextFactory<YfDbContext> dbFactory,
    ApprovalPlanningService planning,
    OemApprovalEngine engine,
    OemTransferProgression progression,
    OemEventDispatcher dispatcher,
    OemAuditWriter audit,
    OemTransferReader reader,
    OemStorage storage,
    ILogger<OemTransferService> logger)
{
    internal const string DraftTitlePlaceholder = "待上传文件";
    internal const int MaxWorkOrdersPerTransfer = 50;

    public async Task<OemTransferDetailResponse> CreateAsync(OemActor actor, TransferCreate request, CancellationToken ct)
    {
        var title = DraftTitle(request.Title);
        var description = OemValidation.OptionalText(request.Description, "说明", 1024);
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        if (current is InternalOemActor) await OemAuthorizer.RequireAsync(uow, current, OemPermissions.TransferCreate, ct);
        var itemIds = (request.OutsourceItemId is ulong single ? [single] : Array.Empty<ulong>())
            .Concat(request.OutsourceItemIds ?? []).Distinct().ToArray();
        if (itemIds.Length > MaxWorkOrdersPerTransfer) throw ApiException.BadRequest($"一张传递单最多关联 {MaxWorkOrdersPerTransfer} 个工令");
        ulong? outsourceItemId = itemIds.Length > 0 ? itemIds[0] : null;
        var vendorCompanyId = (current as OemAccountActor)?.CompanyId;
        ulong companyId;
        string? workOrderNo = null;
        if (itemIds.Length > 0)
        {
            // Keep the work orders open and assigned to the same vendor through draft creation.
            var found = new List<(ulong Id, ulong VendorId, string WorkOrderNo, DateTime? ClosedAt)>();
            foreach (var itemId in itemIds)
            {
                var items = uow.Db.OutsourceItems
                    .FromSqlInterpolated($"SELECT * FROM outsource_items WHERE id={itemId} LOCK IN SHARE MODE")
                    .AsNoTracking();
                if (vendorCompanyId is ulong vendorId) items = items.Where(item => item.VendorId == vendorId);
                var item = await items.Select(item => new { item.Id, item.VendorId, item.WorkOrderNo, item.ClosedAt }).SingleOrDefaultAsync(ct)
                    ?? throw ApiException.BadRequest("所选工令不存在或不可选");
                if (item.ClosedAt is not null) throw ApiException.BadRequest($"{(itemIds.Length > 1 ? $"工令 {item.WorkOrderNo}" : "所选工令")}已完成，不能创建传递单");
                found.Add((item.Id, item.VendorId, item.WorkOrderNo, item.ClosedAt));
            }
            if (found.Select(item => item.VendorId).Distinct().Count() > 1)
                throw ApiException.BadRequest("所选工令属于不同厂商，请按厂商分别发送");
            companyId = found[0].VendorId;
            workOrderNo = string.Join("、", found.Select(item => item.WorkOrderNo));
            if (request.OemCompanyId is ulong requested && requested != companyId)
                throw ApiException.BadRequest(vendorCompanyId.HasValue ? "只能向本厂商创建传递单" : "目标厂商与所选工令的厂商不一致");
        }
        else
        {
            // No work order found for this send: fall back to naming the vendor directly (a vendor always sends to its own company).
            // A transition-period switch per side (file policy settings) decides whether this is still allowed.
            var settings = await OemSettings.LoadAsync(uow.Db, ct);
            if (!settings.AllowSendWithoutWorkOrder(vendorCompanyId.HasValue))
                throw ApiException.BadRequest(vendorCompanyId.HasValue ? "已不支持不选工令发送，请选择外发工令" : "已不支持不选工令发送，请选择外协清单中的工令");
            if (vendorCompanyId is ulong ownCompany)
            {
                if (request.OemCompanyId is ulong requested && requested != ownCompany) throw ApiException.BadRequest("只能向本厂商创建传递单");
                companyId = ownCompany;
            }
            else
            {
                companyId = request.OemCompanyId ?? throw ApiException.BadRequest("请选择目标 ODM/OEMA 厂商");
            }
        }

        string direction;
        if (current is OemAccountActor)
        {
            direction = TransferDirections.OemToInternal;
            // The draft references its vendor sender (see OemAccountLock).
            await OemAccountLock.ShareAsync(uow, current, ct);
        }
        else
        {
            try { await planning.LoadOrgPathAsync(uow, current.Id, ct); }
            catch (ApprovalPlanningException error) { throw ApiException.BadRequest(error.Message); }
            if (!await uow.Db.OemCompanies.AnyAsync(company => company.Id == companyId && company.Status == OemStatus.Active, ct))
                throw ApiException.BadRequest("目标厂商不存在或已停用");
            await OemRecipientPolicy.RequireEnabledAccountAsync(uow.Db, companyId, ct);
            direction = TransferDirections.InternalToOem;
        }
        var retention = await OemRetentionTemplateService.EffectiveActiveAsync(uow.Db, ct);
        var transfer = new OemTransfer
        {
            Direction = direction, OemCompanyId = companyId, OutsourceItemId = outsourceItemId, Title = title, Description = description,
            InternalSenderUserId = current is InternalOemActor ? current.Id : null,
            OemSenderAccountId = current is OemAccountActor ? current.Id : null,
            LifecycleStatus = TransferLifecycle.Draft, RetentionTemplateId = retention.Id,
            CreatedAt = uow.Now, UpdatedAt = uow.Now, ConcurrencyVersion = 0,
        };
        uow.Db.OemTransfers.Add(transfer);
        await uow.Db.SaveChangesAsync(ct);
        uow.Db.OemTransferOutsourceItems.AddRange(itemIds.Select(itemId => new OemTransferOutsourceItem { TransferId = transfer.Id, OutsourceItemId = itemId }));
        await uow.Db.SaveChangesAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_TRANSFER_CREATE", "oem_transfer", transfer.Id,
            new { targetName = title, direction, companyId, outsourceItemId, outsourceItemIds = itemIds, workOrderNo }, ct);
        await dispatcher.CommitAsync(uow, ct);
        return await reader.DetailAsync(current, transfer.Id, ct);
    }

    public async Task<OemTransferDetailResponse> UpdateAsync(OemActor actor, ulong id, TransferUpdate request, CancellationToken ct)
    {
        var description = OemValidation.OptionalText(request.Description, "说明", 1024);
        var version = OemValidation.ExpectedVersion(request.Version);
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        if (current is InternalOemActor) await OemAuthorizer.RequireAsync(uow, current, OemPermissions.TransferUpdate, ct);
        var transfer = await LockOwnDraftAsync(uow, current, id, version, ct);
        var title = string.IsNullOrWhiteSpace(request.Title)
            ? transfer.Title
            : OemValidation.RequiredText(request.Title, "标题", 128);
        var retention = await OemRetentionTemplateService.EffectiveActiveAsync(uow.Db, ct);
        var changes = AuditChange.OnlyChanged(
            new AuditChange("title", "标题", transfer.Title, title),
            new AuditChange("description", "说明", transfer.Description, description),
            new AuditChange("retentionTemplateId", "删除策略", transfer.RetentionTemplateId, retention.Id));
        transfer.Title = title;
        transfer.Description = description;
        transfer.RetentionTemplateId = retention.Id;
        OemTransferProgression.Touch(uow, transfer);
        await uow.Db.SaveChangesAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_TRANSFER_UPDATE", "oem_transfer", id, new { targetName = title, changes }, ct);
        await dispatcher.CommitAsync(uow, ct);
        return await reader.DetailAsync(current, id, ct);
    }

    /// <summary>Deletes an unsent draft: the record is kept as ABANDONED for audit, its files are purged.</summary>
    public async Task DeleteAsync(OemActor actor, ulong id, ulong? expectedVersion, CancellationToken ct)
    {
        var version = OemValidation.ExpectedVersion(expectedVersion);
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        if (current is InternalOemActor)
            await OemAuthorizer.RequireAsync(uow, current, OemPermissions.TransferDelete, ct);
        var transfer = await LockOwnDraftAsync(uow, current, id, version, ct);
        var sessionIds = await AbandonAsync(uow, transfer, current, "发送人删除草稿", PurgeReasons.DraftDeleted, ct);
        await dispatcher.CommitAsync(uow, ct);
        await DiscardChunksAsync(sessionIds);
    }

    /// <returns>The upload sessions it aborted; pass them to <see cref="DiscardChunksAsync"/> once committed.</returns>
    internal async Task<string[]> AbandonAsync(OemUnitOfWork uow, OemTransfer transfer, OemActor? actor, string reason, string purgeReason, CancellationToken ct)
    {
        TransferStateMachine.Ensure(transfer.LifecycleStatus, TransferLifecycle.Abandoned);
        transfer.LifecycleStatus = TransferLifecycle.Abandoned;
        transfer.ClosedReason = reason;
        transfer.ClosedByRealm = actor?.Realm ?? OemRealms.System;
        transfer.ClosedById = actor?.Id;
        transfer.ClosedAt = uow.Now;
        OemTransferProgression.Touch(uow, transfer);
        await uow.Db.SaveChangesAsync(ct);
        var open = uow.Db.OemUploadSessions
            .Where(session => session.TransferId == transfer.Id && (session.Status == UploadStatuses.Uploading || session.Status == UploadStatuses.Merging));
        var sessionIds = await open.Select(session => session.Id).ToArrayAsync(ct);
        await open.ExecuteUpdateAsync(setters => setters.SetProperty(session => session.Status, UploadStatuses.Aborted)
            .SetProperty(session => session.ReservedBytes, 0UL).SetProperty(session => session.UpdatedAt, uow.Now), ct);
        await OemTransferProgression.SchedulePurgeAsync(uow, transfer.Id, uow.Now, purgeReason, ct);
        await audit.WriteAsync(uow, actor, "OEM_TRANSFER_ABANDON", "oem_transfer", transfer.Id, new { targetName = transfer.Title, reason }, ct);
        return sessionIds;
    }

    /// <summary>Removes the chunks of aborted sessions right away: their quota reservation is already released,
    /// so leaving them for the 48 hour orphan sweep would let an account fill the disk past its quota.</summary>
    internal async Task DiscardChunksAsync(IReadOnlyCollection<string> sessionIds)
    {
        foreach (var sessionId in sessionIds)
        {
            try { await storage.DeleteDirectoryAsync(storage.SessionDirectory(sessionId, create: false, CancellationToken.None), CancellationToken.None); }
            catch (Exception error) { logger.LogWarning("OEM upload directory cleanup failed ({ErrorType}).", error.GetType().Name); }
        }
    }

    /// <summary>
    /// Freezes the manifest and starts validation/approval/release. Outbound transfers are
    /// routed now: any routing problem fails the send and the transfer stays a draft.
    /// </summary>
    public async Task<OemTransferDetailResponse> SendAsync(OemActor actor, ulong id, ulong? expectedVersion, CancellationToken ct,
        IReadOnlyCollection<ulong>? recipientUserIds = null, string? signerName = null)
    {
        var version = OemValidation.ExpectedVersion(expectedVersion);
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var transfer = await LockOwnDraftAsync(uow, current, id, version, ct);
        if (current is InternalOemActor) await OemAuthorizer.RequireAsync(uow, current, OemPermissions.TransferCreate, ct);
        await OemSettings.EnsureStorageSettledAsync(uow.Db, "发送", ct);
        if (!await uow.Db.OemCompanies.AnyAsync(company => company.Id == transfer.OemCompanyId && company.Status == OemStatus.Active, ct))
            throw current is OemAccountActor ? ApiException.Forbidden() : ApiException.BadRequest("目标厂商已停用");
        if (current is InternalOemActor)
            await OemRecipientPolicy.RequireEnabledAccountAsync(uow.Db, transfer.OemCompanyId, ct);
        var linkedItemIds = await uow.Db.OemTransferOutsourceItems.Where(link => link.TransferId == id)
            .Select(link => link.OutsourceItemId).ToArrayAsync(ct);
        if (transfer.OutsourceItemId is ulong primaryItemId && !linkedItemIds.Contains(primaryItemId)) linkedItemIds = [.. linkedItemIds, primaryItemId];
        linkedItemIds = linkedItemIds.Order().ToArray();
        foreach (var linkedItemId in linkedItemIds)
        {
            var item = await uow.Db.OutsourceItems
                .FromSqlInterpolated($"SELECT * FROM outsource_items WHERE id={linkedItemId} LOCK IN SHARE MODE")
                .AsNoTracking()
                .SingleOrDefaultAsync(ct)
                ?? throw ApiException.BadRequest("所选工令不存在或不可选");
            if (item.ClosedAt is not null) throw ApiException.BadRequest($"{(linkedItemIds.Length > 1 ? $"工令 {item.WorkOrderNo}" : "所选工令")}已完成，不能发送传递单");
            if (item.VendorId != transfer.OemCompanyId) throw ApiException.BadRequest($"{(linkedItemIds.Length > 1 ? $"工令 {item.WorkOrderNo}" : "所选工令")}的外发厂商已变更，不能发送传递单");
        }
        var activeUploads = await uow.Db.OemUploadSessions.AnyAsync(session => session.TransferId == id
            && ((session.Status == UploadStatuses.Uploading && session.ExpiresAt > uow.Now) || session.Status == UploadStatuses.Merging), ct);
        if (activeUploads) throw ApiException.Conflict("仍有附件正在上传，请等待上传完成或取消后再发送");
        var files = await OemTransferFiles.Members(uow.Db, id).OrderBy(file => file.Id).ToArrayAsync(ct);
        if (files.Length == 0) throw ApiException.BadRequest("请至少上传一个附件");
        if (files.Any(file => !ValidationStatuses.IsKnown(file.ScanStatus)
                || file.ScanStatus is ValidationStatuses.Invalid or ValidationStatuses.Error
                || file.PayloadStatus is not (PayloadStatuses.Quarantined or PayloadStatuses.Promoting or PayloadStatuses.Available)))
            throw ApiException.BadRequest("存在未通过文件校验或不可用的附件，请移除后再发送");
        var retention = await OemRetentionTemplateService.EffectiveActiveAsync(uow.Db, ct);

        PlanningResult? plan = null;
        if (transfer.Direction == TransferDirections.InternalToOem)
        {
            try { plan = await planning.PlanAsync(uow, current.Id, ct); }
            catch (ApprovalPlanningException error) { throw error.ToApi(); }
        }
        TransferStateMachine.Ensure(transfer.LifecycleStatus, TransferLifecycle.Sealed);
        transfer.LifecycleStatus = TransferLifecycle.Sealed;
        transfer.SentAt = uow.Now;
        transfer.RetentionTemplateId = retention.Id;
        transfer.RetentionMode = retention.Mode;
        transfer.ReleaseTtlMinutes = retention.ReleaseTtlMinutes;
        transfer.ReceiptGraceMinutes = retention.ReceiptGraceMinutes;
        transfer.ManifestSha256 = Manifest(files);
        if (transfer.Title == DraftTitlePlaceholder) transfer.Title = GeneratedTitle(files);
        var notifiedNames = await ChooseInboundRecipientsAsync(uow, current, transfer, recipientUserIds, ct);
        // Outbound: the vendor contacts that will be mailed on release (same list the release mail uses).
        var recipientNames = transfer.Direction == TransferDirections.OemToInternal
            ? notifiedNames
            : (await OemRecipients.VendorContactsAsync(uow.Db, transfer.OemCompanyId, ct)).Select(contact => contact.Name).ToArray();
        var companyName = await uow.Db.OemCompanies.AsNoTracking().Where(company => company.Id == transfer.OemCompanyId)
            .Select(company => company.Name).SingleOrDefaultAsync(ct);
        await SignAsync(current, transfer, signerName);
        OemTransferProgression.Touch(uow, transfer);
        await uow.Db.SaveChangesAsync(ct);
        if (plan is not null) await engine.CreateAsync(uow, transfer, current.Id, plan, ct);
        await audit.WriteAsync(uow, current, "OEM_TRANSFER_SEND", "oem_transfer", id, new
        {
            targetName = transfer.Title, files = files.Length, manifest = transfer.ManifestSha256, retentionMode = retention.Mode,
            approval = plan is null ? "NOT_REQUIRED" : plan.Plan.RequiresNoApproval ? "SKIPPED" : "REQUIRED",
            direction = transfer.Direction,
            companyName,
            notifyRecipients = notifiedNames.Length,
            recipientNames,
            signerName = transfer.SignerName,
            skippedNodes = plan?.Plan.Nodes.Where(node => node.Skipped).Select(node => new { node.Name, node.SkipReason }),
        }, ct);
        await progression.AdvanceAsync(uow, id, current, ct);
        await dispatcher.CommitAsync(uow, ct);
        return await reader.DetailAsync(current, id, ct);
    }

    internal const string WithdrawReason = "发送人撤回";

    /// <summary>
    /// The internal sender takes back a transfer that is still waiting for its first approval: the flow is closed and the files
    /// are scheduled for cleanup like any cancelled transfer. Once any approval node has been approved, or the transfer is no
    /// longer in approval (released, rejected, blocked), it can no longer be withdrawn.
    /// </summary>
    public async Task<OemTransferDetailResponse> WithdrawAsync(OemActor actor, ulong id, ulong? expectedVersion, CancellationToken ct)
    {
        var version = OemValidation.ExpectedVersion(expectedVersion);
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        if (current is not InternalOemActor) throw ApiException.Forbidden();
        await OemAuthorizer.RequireAsync(uow, current, OemPermissions.TransferCreate, ct);
        await OemAuthorizer.RequireAsync(uow, current, OemPermissions.TransferWithdraw, ct);
        var transfer = await OemTransferProgression.LockTransferAsync(uow, id, ct);
        if (transfer.Direction != TransferDirections.InternalToOem || transfer.InternalSenderUserId != current.Id)
            throw ApiException.NotFound();
        OemValidation.MatchVersion(transfer.ConcurrencyVersion, version);
        if (transfer.LifecycleStatus != TransferLifecycle.Sealed)
            throw ApiException.Conflict("只有审批中的传递单可以撤回");
        var instance = await OemApprovalEngine.LockInstanceByTransferAsync(uow, id, ct);
        if (instance is null || !FlowInstanceStatuses.IsOpen(instance.Status))
            throw ApiException.Conflict("传递单已不在审批中，不能撤回");
        if (await uow.Db.OemFlowInstanceNodes.AnyAsync(node => node.InstanceId == instance.Id && node.Status == FlowNodeStatuses.Approved, ct))
            throw ApiException.Conflict("已有审批人通过，不能撤回");
        await progression.CloseAsync(uow, transfer, TransferLifecycle.Cancelled, WithdrawReason, current, PurgeReasons.Cancelled, ct,
            auditAction: "OEM_TRANSFER_WITHDRAW", notifySender: false);
        await dispatcher.CommitAsync(uow, ct);
        return await reader.DetailAsync(current, id, ct);
    }

    /// <summary>
    /// A vendor sending files chooses whom to notify from its notification list: at least one when anyone on the list can receive,
    /// and only people on that list. Stored before release so the release mail goes to exactly these people.
    /// </summary>
    private static async Task<string[]> ChooseInboundRecipientsAsync(
        OemUnitOfWork uow, OemActor current, OemTransfer transfer, IReadOnlyCollection<ulong>? recipientUserIds, CancellationToken ct)
    {
        var chosen = (recipientUserIds ?? []).Distinct().ToArray();
        if (current is not OemAccountActor || transfer.Direction != TransferDirections.OemToInternal)
        {
            if (chosen.Length > 0) throw ApiException.BadRequest("公司发出的传递单不需要选择通知人员");
            return [];
        }
        var candidateList = await OemRecipients.InboundRecipientsAsync(uow.Db, ct);
        var candidates = candidateList.Select(candidate => candidate.Id).ToHashSet();
        // Always required: a vendor transfer must name who it is addressed to, so with nobody on the list it cannot be sent.
        if (chosen.Length == 0)
            throw ApiException.BadRequest(candidates.Count > 0 ? "请选择要通知的公司人员" : "没有可通知的公司人员，请联系公司管理员");
        if (chosen.Any(userId => !candidates.Contains(userId))) throw ApiException.BadRequest("所选通知人员已不可选，请刷新后重新选择");
        await uow.Db.OemTransferInternalRecipients.Where(item => item.TransferId == transfer.Id).ExecuteDeleteAsync(ct);
        uow.Db.OemTransferInternalRecipients.AddRange(chosen.Select(userId => new OemTransferInternalRecipient
        {
            TransferId = transfer.Id, UserId = userId,
        }));
        return candidateList.Where(candidate => chosen.Contains(candidate.Id)).Select(candidate => candidate.Name).ToArray();
    }

    /// <summary>
    /// A vendor sending files must sign with the name of the person who provides them (the shared login is not a person):
    /// the signature is always required and is free text, not matched against registered contacts (no contact id is recorded).
    /// </summary>
    private static Task SignAsync(OemActor current, OemTransfer transfer, string? signerName)
    {
        var name = string.IsNullOrWhiteSpace(signerName) ? null : signerName.Trim();
        if (current is not OemAccountActor || transfer.Direction != TransferDirections.OemToInternal)
        {
            if (name is not null) throw ApiException.BadRequest("公司发出的传递单不需要签名");
            return Task.CompletedTask;
        }
        if (name is null) throw ApiException.BadRequest("请填写签名（提供人姓名）");
        if (name.EnumerateRunes().Count() > 32) throw ApiException.BadRequest("签名不能超过 32 个字符");
        transfer.SignerContactId = null;
        transfer.SignerName = name;
        return Task.CompletedTask;
    }

    /// <summary>Removes an attachment from an unsent draft (content is purged; metadata kept for audit).</summary>
    public async Task RemoveFileAsync(OemActor actor, ulong fileId, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var transferId = await uow.Db.OemTransferFiles.Where(file => file.Id == fileId).Select(file => (ulong?)file.TransferId).SingleOrDefaultAsync(ct)
            ?? throw ApiException.NotFound();
        var transfer = await OemTransferProgression.LockTransferAsync(uow, transferId, ct);
        await EnsureOwnDraftAsync(uow, current, transfer, ct);
        await EnsureDraftWriteAsync(uow, current, ct);
        var file = await OemLocks.ForUpdate<OemTransferFile>(uow.Db, fileId).SingleAsync(ct);
        if (file.PurgeReason == PurgeReasons.FileRemoved) throw ApiException.NotFound();
        file.PurgeReason = PurgeReasons.FileRemoved;
        if (PayloadStatuses.OnDisk.Contains(file.PayloadStatus)) file.PurgeDueAt = uow.Now;
        file.ConcurrencyVersion++;
        file.UpdatedAt = uow.Now;
        OemTransferProgression.Touch(uow, transfer);
        await uow.Db.SaveChangesAsync(ct);
        await OemTransferListing.RefreshFilesPurgedAsync(uow.Db, transferId, ct);
        await audit.WriteAsync(uow, current, "OEM_FILE_REMOVE", "oem_file", fileId,
            new { targetName = file.OriginalName, transferId, file.Sha256, file.SizeBytes }, ct);
        await dispatcher.CommitAsync(uow, ct);
    }

    /// <summary>
    /// Draft attachments may be written by the creator or by an update holder; the detail view offers the same set.
    /// </summary>
    private static async Task EnsureDraftWriteAsync(OemUnitOfWork uow, OemActor actor, CancellationToken ct)
    {
        if (actor is not InternalOemActor) return;
        if (await OemAuthorizer.HasAsync(uow, actor, OemPermissions.TransferCreate, ct)) return;
        await OemAuthorizer.RequireAsync(uow, actor, OemPermissions.TransferUpdate, ct);
    }

    /// <summary>
    /// Only the actual sender may change a draft. A caller who cannot see the transfer at all
    /// gets 404 (never 403), so draft state and existence do not leak across senders or vendors.
    /// </summary>
    internal static async Task EnsureOwnDraftAsync(OemUnitOfWork uow, OemActor actor, OemTransfer transfer, CancellationToken ct)
    {
        var isSender = actor is OemAccountActor ? transfer.OemSenderAccountId == actor.Id : transfer.InternalSenderUserId == actor.Id;
        if (!isSender)
        {
            if (transfer.LifecycleStatus == TransferLifecycle.Draft
                || !(await OemTransferReader.CapabilitiesAsync(uow, actor, transfer, ct)).View)
                throw ApiException.NotFound();
            throw ApiException.Forbidden();
        }
        if (transfer.LifecycleStatus != TransferLifecycle.Draft) throw ApiException.Conflict("传递单已发送，附件和内容不能再修改");
    }

    private static async Task<OemTransfer> LockOwnDraftAsync(OemUnitOfWork uow, OemActor actor, ulong id, ulong expectedVersion, CancellationToken ct)
    {
        var transfer = await OemTransferProgression.LockTransferAsync(uow, id, ct);
        await EnsureOwnDraftAsync(uow, actor, transfer, ct);
        OemValidation.MatchVersion(transfer.ConcurrencyVersion, expectedVersion);
        return transfer;
    }

    private static string DraftTitle(string? value) => string.IsNullOrWhiteSpace(value)
        ? DraftTitlePlaceholder
        : OemValidation.RequiredText(value, "标题", 128);

    internal static string GeneratedTitle(IReadOnlyCollection<OemTransferFile> files)
    {
        if (files.Count == 0) throw new ArgumentException("At least one file is required.", nameof(files));
        var first = files.OrderBy(file => file.Id).First().OriginalName;
        var suffix = files.Count == 1 ? string.Empty : $" 等{files.Count}个文件";
        var available = 128 - suffix.EnumerateRunes().Count();
        return TruncateRunes(first, available) + suffix;
    }

    private static string TruncateRunes(string value, int maxRunes)
    {
        var builder = new StringBuilder();
        foreach (var rune in value.EnumerateRunes().Take(maxRunes)) builder.Append(rune);
        return builder.ToString();
    }

    /// <summary>Digest over the ordered attachment list; any change to the frozen files changes it.</summary>
    internal static string Manifest(IEnumerable<OemTransferFile> files)
    {
        var text = string.Join('\n', files.OrderBy(file => file.Id).Select(file => $"{file.Id}:{file.Sha256}:{file.SizeBytes}:{file.OriginalName}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}

public static class UploadStatuses
{
    public const string Uploading = "UPLOADING";
    public const string Merging = "MERGING";
    public const string Completed = "COMPLETED";
    public const string Expired = "EXPIRED";
    public const string Aborted = "ABORTED";
}
