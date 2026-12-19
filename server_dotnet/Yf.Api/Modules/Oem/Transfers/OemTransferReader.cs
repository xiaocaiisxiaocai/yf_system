using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Identity;
using Yf.Api.Modules.Oem.Approval;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Data;
using Yf.Api.Modules.Oem.Delivery;
using Yf.Api.Modules.Oem.Policies;
using Yf.Api.Modules.Oem.Validation;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Modules.Oem.Transfers;

/// <summary>
/// Read model for transfers (query side). List scoping mirrors <see cref="TransferAccess"/>
/// in SQL; the detail view evaluates <see cref="TransferAccess"/> exactly and hides
/// approval internals from OEM accounts.
/// </summary>
public sealed class OemTransferReader(IDbContextFactory<YfDbContext> dbFactory)
{
    public async Task<IReadOnlyList<OemSendableItemResponse>> SendableItemsAsync(OemActor actor, string? workOrderNo, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        if (current is not OemAccountActor)
            await OemAuthorizer.RequireAsync(uow, current, OemPermissions.TransferCreate, ct);
        if (string.IsNullOrWhiteSpace(workOrderNo)) return [];

        var db = uow.Db;
        var term = workOrderNo.Trim().ToLowerInvariant();
        var pattern = QueryValues.ContainsPattern(term);
        var matches =
            from item in db.OutsourceItems.AsNoTracking()
            join company in db.OemCompanies on item.VendorId equals company.Id
            let number = EF.Functions.Collate(item.WorkOrderNo.ToLower(), "utf8mb4_bin")
            where item.ClosedAt == null && EF.Functions.Like(number, pattern, QueryValues.LikeEscape)
            orderby number == term descending, item.WorkOrderNo
            select new { Item = item, Company = company };

        if (current is OemAccountActor account)
        {
            var layout = await OutsourceFieldLayout.LoadAsync(db, ct);
            var showCustomer = layout.Find("customer") is { Active: true, VendorVisible: true };
            var own = await matches.Where(match => match.Company.Id == account.CompanyId).Take(20)
                .Select(match => new { match.Item.Id, match.Item.WorkOrderNo, match.Item.Customer, VendorName = match.Company.Name })
                .ToArrayAsync(ct);
            // The same short name the work-order list shows (客户简称), never the stored full name.
            var shown = await OutsourceReference.LoadAsync(db, ct);
            return own.Select(row => new OemSendableItemResponse(row.Id, row.WorkOrderNo,
                showCustomer ? shown.CustomerShown(row.Customer) : null, row.VendorName, null)).ToArray();
        }

        var rows = await matches.Where(match => match.Company.Status == OemStatus.Active).Take(20)
            .Select(match => new
            {
                match.Item.Id, match.Item.WorkOrderNo, match.Item.Customer, VendorName = match.Company.Name,
                Reason = db.OemAccounts.Any(recipient => recipient.OemCompanyId == match.Company.Id
                    && recipient.Status == OemStatus.Active) ? null : OemRecipientPolicy.MissingAccountMessage,
            }).ToArrayAsync(ct);
        var reference = await OutsourceReference.LoadAsync(db, ct);
        return rows.Select(row => new OemSendableItemResponse(row.Id, row.WorkOrderNo,
            reference.CustomerShown(row.Customer), row.VendorName, row.Reason)).ToArray();
    }

    public async Task<OemSendOptionsResponse> SendOptionsAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var settings = await OemSettings.LoadAsync(uow.Db, ct);
        return new OemSendOptionsResponse(settings.AllowSendWithoutWorkOrder(current is OemAccountActor));
    }

    /// <summary>Above this many candidate transfers a narrow range falls back to testing the visibility predicate on every row.</summary>
    internal const int MaximumListCandidates = 5_000;

    /// <summary>
    /// One tab of the list, newest first by submit time (drafts by creation time). Both keys are stored and indexed
    /// together (idx_oem_transfers_listing), so a wide range reads a page in index order instead of testing every
    /// historical transfer's files and sorting the whole history. The flag is compared with a parameter: an equality
    /// the index can seek on, which a bare `NOT files_purged` is not guaranteed to be.
    /// </summary>
    internal static IOrderedQueryable<OemTransfer> InTab(IQueryable<OemTransfer> query, bool purgedTab) =>
        query.Where(transfer => transfer.FilesPurged == purgedTab)
            .OrderByDescending(transfer => transfer.ListedAt).ThenByDescending(transfer => transfer.Id);

    public async Task<OemPageResponse<OemTransferSummaryResponse>> ListAsync(OemActor actor, HttpRequest request, CancellationToken ct)
    {
        var (page, size, offset) = QueryValues.Page(request);
        var approvalStatusInput = request.Query["approvalStatus"].ToString();
        var approvalStatus = approvalStatusInput.Length == 0 ? null : NormalizeApprovalStatus(approvalStatusInput);
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var db = uow.Db;
        // Organisation membership is internal information, including whether a filter matches.
        if (current is OemAccountActor && request.Query.ContainsKey("departmentId")) throw ApiException.Forbidden();
        var departmentId = QueryValues.OptionalUInt64(request, "departmentId");
        if (departmentId == 0) throw ApiException.BadRequest("请求参数错误: departmentId");
        IQueryable<OemTransfer> query;
        if (current is OemAccountActor account)
        {
            query = db.OemTransfers.Where(transfer => transfer.OemCompanyId == account.CompanyId
                && ((transfer.Direction == TransferDirections.OemToInternal
                        && (transfer.LifecycleStatus != TransferLifecycle.Draft || transfer.OemSenderAccountId == account.AccountId))
                    || (transfer.Direction == TransferDirections.InternalToOem && transfer.LifecycleStatus == TransferLifecycle.Released)));
        }
        else
        {
            var userId = current.Id;
            var permissions = await OemAuthorizer.InternalPermissionsAsync(uow, userId, ct);
            var canView = permissions.Contains(OemPermissions.TransferView);
            var canApprove = permissions.Contains(OemPermissions.FlowApprove);
            var canRecover = permissions.Contains(OemPermissions.ApprovalRecover);
            // Approval queues retain their own scoped access. File and draft actions alone do not open the list.
            if (!canView && !permissions.Contains(OemPermissions.TransferCreate) && !canApprove && !canRecover)
                throw ApiException.Forbidden();
            // ALL range sees everyone's transfers; others see inbound ones the vendor chose to notify them about.
            var (seesAll, scopedUserIds) = await TransferRangeAsync(uow, (InternalOemActor)current, ct);
            var notified = db.OemTransferInternalRecipients.Where(item => item.UserId == userId).Select(item => item.TransferId);
            var taskTransfers = db.OemFlowTasks.Where(task => canApprove && task.ApproverUserId == userId
                    && (task.Status == FlowTaskStatuses.Pending || task.Status == FlowTaskStatuses.Approved || task.Status == FlowTaskStatuses.Rejected))
                .Join(db.OemFlowInstances, task => task.InstanceId, instance => instance.Id, (task, instance) => instance.TransferId);
            var blockedTransfers = db.OemFlowInstances.Where(instance => instance.Status == FlowInstanceStatuses.ApprovalBlocked)
                .Select(instance => instance.TransferId);
            query = db.OemTransfers.Where(transfer => transfer.InternalSenderUserId == userId
                || (canView && transfer.LifecycleStatus != TransferLifecycle.Draft
                    && (seesAll
                        || (transfer.Direction == TransferDirections.OemToInternal && notified.Contains(transfer.Id))
                        || (transfer.Direction == TransferDirections.InternalToOem && transfer.InternalSenderUserId != null
                            && Enumerable.Contains(scopedUserIds, transfer.InternalSenderUserId.Value))
                        || (transfer.Direction == TransferDirections.OemToInternal
                            && db.OemTransferInternalRecipients.Any(item => item.TransferId == transfer.Id
                                && Enumerable.Contains(scopedUserIds, item.UserId)))))
                || (transfer.LifecycleStatus != TransferLifecycle.Draft && taskTransfers.Contains(transfer.Id))
                || (canRecover && approvalStatus == FlowInstanceStatuses.ApprovalBlocked
                    && transfer.Direction == TransferDirections.InternalToOem
                    && transfer.LifecycleStatus == TransferLifecycle.Sealed
                    && blockedTransfers.Contains(transfer.Id)));
            if (!seesAll)
            {
                // A narrow range sees few transfers, but the predicate above (an OR over subqueries) can only be tested
                // row by row, i.e. against the whole history. Each branch is collected through its own index first and
                // only those rows are tested; the predicate still decides what is visible.
                var candidates = new HashSet<ulong>();
                // Each branch reads at most one id past the limit, and collecting stops as soon as the union passes it: a very
                // wide organisation range keeps the plain scan rather than sending a huge IN list, so reading its whole
                // history first would buy nothing. A branch that stays under its LIMIT was read completely.
                async Task<bool> CollectAsync(IQueryable<ulong> branch)
                {
                    candidates.UnionWith(await branch.Distinct().Take(MaximumListCandidates + 1).ToArrayAsync(ct));
                    return candidates.Count <= MaximumListCandidates;
                }
                var narrow = await CollectAsync(db.OemTransfers.Where(transfer => transfer.InternalSenderUserId == userId)
                    .Select(transfer => transfer.Id));
                if (narrow && canView)
                {
                    narrow = await CollectAsync(notified);
                    if (narrow && scopedUserIds.Length > 0)
                        narrow = await CollectAsync(db.OemTransfers.Where(transfer => transfer.InternalSenderUserId != null
                                    && Enumerable.Contains(scopedUserIds, transfer.InternalSenderUserId.Value))
                                .Select(transfer => transfer.Id))
                            && await CollectAsync(db.OemTransferInternalRecipients
                                .Where(item => Enumerable.Contains(scopedUserIds, item.UserId)).Select(item => item.TransferId));
                }
                if (narrow && canApprove) narrow = await CollectAsync(taskTransfers);
                if (narrow && canRecover && approvalStatus == FlowInstanceStatuses.ApprovalBlocked)
                    narrow = await CollectAsync(blockedTransfers);
                if (narrow)
                {
                    var ids = candidates.ToArray();
                    query = query.Where(transfer => Enumerable.Contains(ids, transfer.Id));
                }
            }
        }
        // An unfinished transfer (the short-lived record behind a send that has not completed or failed) is never listed.
        query = query.Where(transfer => transfer.LifecycleStatus != TransferLifecycle.Draft);
        var direction = request.Query["direction"].ToString();
        if (direction.Length > 0) query = query.Where(transfer => transfer.Direction == direction);
        // Comma-separated so the UI can filter by a group of lifecycle states (e.g. every "not sent" outcome).
        var statuses = request.Query["status"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (statuses.Length > 0) query = query.Where(transfer => statuses.Contains(transfer.LifecycleStatus));
        if (approvalStatus is not null)
            query = query.Where(transfer => db.OemFlowInstances.Any(instance => instance.TransferId == transfer.Id
                && instance.Status == approvalStatus));
        if (QueryValues.OptionalUInt64(request, "companyId") is ulong companyId) query = query.Where(transfer => transfer.OemCompanyId == companyId);
        if (request.Query["mine"] == "true")
            query = current is OemAccountActor ? query.Where(transfer => transfer.OemSenderAccountId == current.Id)
                : query.Where(transfer => transfer.InternalSenderUserId == current.Id);
        if (request.Query["toMe"] == "true")
            query = current is OemAccountActor ? query.Where(transfer => transfer.Direction == TransferDirections.InternalToOem)
                : query.Where(transfer => transfer.Direction == TransferDirections.OemToInternal
                    && db.OemTransferInternalRecipients.Any(recipient => recipient.TransferId == transfer.Id && recipient.UserId == current.Id));
        if (departmentId is ulong selectedDepartment)
        {
            var departmentIds = await DepartmentSubtreeAsync(db, selectedDepartment, ct);
            // Current sender membership, not an approval snapshot. Inbound vendor transfers have no internal sender.
            query = query.Where(transfer => transfer.InternalSenderUserId != null
                && db.Users.Any(user => user.Id == transfer.InternalSenderUserId && user.DepartmentId != null
                    && departmentIds.Contains(user.DepartmentId.Value)));
        }
        var keyword = request.Query["keyword"].ToString().Trim();
        if (keyword.Length > 0)
        {
            var pattern = QueryValues.ContainsPattern(keyword);
            // Internal staff also find transfers by vendor name; a vendor account only ever sees its own company.
            query = query.Where(transfer => EF.Functions.Like(transfer.Title, pattern, QueryValues.LikeEscape)
                || db.OemCompanies.Any(company => company.Id == transfer.OemCompanyId
                    && EF.Functions.Like(company.Name, pattern, QueryValues.LikeEscape))
                || db.OutsourceItems.Any(item => item.Id == transfer.OutsourceItemId
                    && EF.Functions.Like(item.WorkOrderNo, pattern, QueryValues.LikeEscape))
                || db.OemTransferOutsourceItems.Any(link => link.TransferId == transfer.Id
                    && db.OutsourceItems.Any(item => item.Id == link.OutsourceItemId
                        && EF.Functions.Like(item.WorkOrderNo, pattern, QueryValues.LikeEscape))));
        }
        var sender = request.Query["sender"].ToString().Trim();
        if (sender.Length > 0)
        {
            var pattern = QueryValues.ContainsPattern(sender);
            // A vendor account must not learn internal employee numbers, so it matches internal senders by name only.
            var byEmployeeNo = current is not OemAccountActor;
            query = query.Where(transfer =>
                (transfer.InternalSenderUserId != null && db.Users.Any(user => user.Id == transfer.InternalSenderUserId
                    && (EF.Functions.Like(user.RealName, pattern, QueryValues.LikeEscape)
                        || byEmployeeNo && EF.Functions.Like(user.EmployeeNo, pattern, QueryValues.LikeEscape))))
                || (transfer.OemSenderAccountId != null && db.OemAccounts.Any(account => account.Id == transfer.OemSenderAccountId
                    && EF.Functions.Like(account.EmployeeNo, pattern, QueryValues.LikeEscape)))
                || (transfer.SignerName != null && EF.Functions.Like(transfer.SignerName, pattern, QueryValues.LikeEscape)));
        }
        // Submit time range: sentFrom inclusive, sentTo exclusive (the UI sends local day boundaries as instants).
        if (QueryValues.OptionalInstant(request, "sentFrom") is DateTime sentFrom) query = query.Where(transfer => transfer.SentAt >= sentFrom);
        if (QueryValues.OptionalInstant(request, "sentTo") is DateTime sentTo) query = query.Where(transfer => transfer.SentAt < sentTo);
        // "latest" is everything that still has stored content; "purged" is history whose files were all really deleted
        // from the server. Files removed from a draft by the sender never count.
        var scope = request.Query["scope"].ToString();
        if (scope is not ("" or "latest" or "purged")) throw ApiException.BadRequest("请求参数错误: scope");
        query = InTab(query, scope == "purged");
        var total = (ulong)await query.LongCountAsync(ct);
        var rows = await query.Page(offset, size).AsNoTracking().ToArrayAsync(ct);
        var summaries = await SummariesAsync(uow, rows, current, ct);
        return new OemPageResponse<OemTransferSummaryResponse>(rows.Select(transfer => summaries[transfer.Id]).ToArray(), total, page, size);
    }

    /// <summary>
    /// The transfer data range of an internal caller: ALL sees every transfer; ORG also sees what the people in
    /// the organisations it covers sent or were notified about; SELF sees only its own and notified rows.
    /// </summary>
    internal static async Task<(bool SeesAll, ulong[] ScopedUserIds)> TransferRangeAsync(
        OemUnitOfWork uow, InternalOemActor actor, CancellationToken ct)
    {
        if (await OemAuthorizer.IsSystemAdminAsync(uow, actor, ct)) return (true, []);
        var scope = await DataScopeService.ResolveAsync(uow.Db, actor.Id, DataScopeDomains.OemTransfer, ct);
        if (scope.IsAll) return (true, []);
        return scope.IsOrg
            ? (false, await DataScopeService.OrgUserIdsAsync(uow.Db, scope.OrgIds, ct))
            : (false, []);
    }

    private static async Task<ulong[]> DepartmentSubtreeAsync(YfDbContext db, ulong id, CancellationToken ct)
    {
        // One small projection avoids a query per hierarchy level. Keep disabled organisations searchable for history.
        var departments = await db.Departments.AsNoTracking().Select(item => new { item.Id, item.ParentId }).ToArrayAsync(ct);
        if (!departments.Any(item => item.Id == id)) return [];
        var children = departments.Where(item => item.ParentId.HasValue).ToLookup(item => item.ParentId!.Value, item => item.Id);
        var visited = new HashSet<ulong>();
        var pending = new Queue<ulong>();
        pending.Enqueue(id);
        while (pending.TryDequeue(out var current))
        {
            if (!visited.Add(current)) continue;
            foreach (var child in children[current]) pending.Enqueue(child);
        }
        return visited.ToArray();
    }

    public Task<OemTransferDetailResponse> DetailAsync(OemActor actor, ulong id, CancellationToken ct) =>
        DetailAsync(actor, id, allowRecoveryResult: false, ct);

    /// <summary>
    /// Returns the just-completed recovery command result without granting the caller a
    /// durable read scope after the transfer leaves APPROVAL_BLOCKED.
    /// </summary>
    internal Task<OemTransferDetailResponse> RecoveryResultAsync(OemActor actor, ulong id, CancellationToken ct) =>
        DetailAsync(actor, id, allowRecoveryResult: true, ct);

    private async Task<OemTransferDetailResponse> DetailAsync(OemActor actor, ulong id, bool allowRecoveryResult, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var transfer = await uow.Db.OemTransfers.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct) ?? throw ApiException.NotFound();
        var capabilities = await CapabilitiesAsync(uow, current, transfer, ct);
        if (!capabilities.View && allowRecoveryResult && current is InternalOemActor
            && transfer.Direction == TransferDirections.InternalToOem
            && transfer.LifecycleStatus is not (TransferLifecycle.Draft or TransferLifecycle.Released)
            && await OemAuthorizer.HasAsync(uow, current, OemPermissions.ApprovalRecover, ct))
            capabilities = new TransferCapabilities(true, false, ContentPurpose.None, ContentPurpose.None, RecoveryOnly: true);
        if (!capabilities.View) throw ApiException.NotFound();
        var summary = (await SummariesAsync(uow, [transfer], current, ct))[transfer.Id];
        var files = capabilities.RecoveryOnly
            ? Array.Empty<OemTransferFile>()
            : await OemTransferFiles.Members(uow.Db, id).AsNoTracking().OrderBy(file => file.Id).ToArrayAsync(ct);
        var fileIds = files.Select(file => file.Id).ToArray();
        var jobs = await uow.Db.OemFileScanJobs.AsNoTracking().Where(job => Enumerable.Contains(fileIds, job.FileId))
            .Select(job => new { job.FileId, job.AttemptCount, job.LastError, job.Id }).ToArrayAsync(ct);
        var latestJobs = jobs.GroupBy(job => job.FileId).ToDictionary(group => group.Key, group => group.OrderByDescending(job => job.Id).First());
        var retentionTemplate = await uow.Db.OemRetentionTemplates.AsNoTracking().SingleOrDefaultAsync(item => item.Id == transfer.RetentionTemplateId, ct);
        OemApprovalInfoResponse? approval = null;
        if (current is not OemAccountActor && transfer.Direction == TransferDirections.InternalToOem) approval = await ApprovalAsync(uow, id, ct);
        var now = uow.Now;
        return new OemTransferDetailResponse(
            summary,
            capabilities.RecoveryOnly ? null : transfer.Description,
            new OemTransferRetentionResponse(
                transfer.RetentionTemplateId,
                retentionTemplate?.Name,
                transfer.RetentionMode ?? retentionTemplate?.Mode,
                transfer.RetentionMode is null ? retentionTemplate?.ReleaseTtlMinutes : transfer.ReleaseTtlMinutes,
                transfer.RetentionMode is null ? retentionTemplate?.ReceiptGraceMinutes : transfer.ReceiptGraceMinutes,
                transfer.RetentionMode is not null
                    ? OemRetentionTemplateService.Describe(transfer.RetentionMode, transfer.ReleaseTtlMinutes, transfer.ReceiptGraceMinutes)
                    : retentionTemplate is null ? null : OemRetentionTemplateService.Describe(retentionTemplate.Mode, retentionTemplate.ReleaseTtlMinutes, retentionTemplate.ReceiptGraceMinutes)),
            capabilities.RecoveryOnly ? null : transfer.ManifestSha256,
            transfer.ExpiresAt,
            transfer.ClosedReason,
            transfer.ClosedAt,
            new OemTransferCapabilitiesResponse(
                CanEdit: capabilities.EditDraft,
                CanSend: capabilities.SendDraft,
                CanDelete: capabilities.DeleteDraft,
                CanReadContent: capabilities.CanReadContent,
                ContentPurpose: capabilities.ContentAccess.ToString().ToUpperInvariant(),
                // Only the internal sender, and only while the flow is open and no node has been approved.
                CanWithdraw: capabilities.CanWithdraw
                    && approval is { } flow && FlowInstanceStatuses.IsOpen(flow.Status)
                    && flow.Nodes.All(node => node.Status != FlowNodeStatuses.Approved)),
            files.Select(file =>
            {
                latestJobs.TryGetValue(file.Id, out var job);
                var ready = ReadyForDownload(file.ScanStatus, file.PayloadStatus, file.PurgeDueAt, now);
                return new OemTransferFileResponse(
                    file.Id, file.OriginalName, file.Ext, file.SizeBytes, file.Sha256,
                    ValidationStatus: file.ScanStatus, file.PayloadStatus,
                    ValidationAttempts: job?.AttemptCount,
                    ValidationMessage: ValidationMessage(file.ScanStatus, job?.LastError),
                    file.CreatedAt, file.FirstRecipientDownloadAt, file.PurgeDueAt, file.PurgedAt,
                    Downloadable: capabilities.CanDownload && ready,
                    Previewable: capabilities.CanPreview && ready && OemPreviewFormats.IsPreviewable(file.Ext, file.SizeBytes));
            }).ToArray(),
            approval);
    }

    public async Task<OemFileValidationStatusResponse> FileValidationStatusAsync(OemActor actor, ulong fileId, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var file = await uow.Db.OemTransferFiles.AsNoTracking().SingleOrDefaultAsync(item => item.Id == fileId, ct) ?? throw ApiException.NotFound();
        var transfer = await uow.Db.OemTransfers.AsNoTracking().SingleAsync(item => item.Id == file.TransferId, ct);
        var capabilities = await CapabilitiesAsync(uow, current, transfer, ct);
        if (!capabilities.View || capabilities.RecoveryOnly) throw ApiException.NotFound();
        return new OemFileValidationStatusResponse(file.Id, file.ScanStatus, file.PayloadStatus);
    }

    /// <summary>Capability evaluation shared by detail, preview and download.</summary>
    internal static async Task<TransferCapabilities> CapabilitiesAsync(OemUnitOfWork uow, OemActor actor, OemTransfer transfer, CancellationToken ct)
    {
        IReadOnlySet<string> permissions = new HashSet<string>();
        var approvalBlocked = false;
        string[] tasks = [];
        var seesAll = false;
        var notified = false;
        var inScope = false;
        if (actor is InternalOemActor)
        {
            permissions = await OemAuthorizer.InternalPermissionsAsync(uow, actor.Id, ct);
            var range = await TransferRangeAsync(uow, (InternalOemActor)actor, ct);
            seesAll = range.SeesAll;
            if (range.ScopedUserIds.Length > 0)
                inScope = transfer.Direction == TransferDirections.InternalToOem
                    ? transfer.InternalSenderUserId is ulong senderId
                        && Enumerable.Contains(range.ScopedUserIds, senderId)
                    : await uow.Db.OemTransferInternalRecipients.AsNoTracking()
                        .AnyAsync(item => item.TransferId == transfer.Id
                            && Enumerable.Contains(range.ScopedUserIds, item.UserId), ct);
            notified = transfer.Direction == TransferDirections.OemToInternal && await uow.Db.OemTransferInternalRecipients.AsNoTracking()
                .AnyAsync(item => item.TransferId == transfer.Id && item.UserId == actor.Id, ct);
            if (transfer.Direction == TransferDirections.InternalToOem)
            {
                approvalBlocked = await uow.Db.OemFlowInstances.AsNoTracking()
                    .AnyAsync(instance => instance.TransferId == transfer.Id
                        && instance.Status == FlowInstanceStatuses.ApprovalBlocked, ct);
                tasks = await uow.Db.OemFlowTasks.AsNoTracking()
                    .Join(uow.Db.OemFlowInstances.Where(instance => instance.TransferId == transfer.Id), task => task.InstanceId, instance => instance.Id,
                        (task, instance) => task)
                    .Where(task => task.ApproverUserId == actor.Id).Select(task => task.Status).ToArrayAsync(ct);
            }
        }
        var references = await ReferenceIdsAsync(uow, actor, permissions, [transfer], ct);
        return Evaluate(actor, permissions, transfer, approvalBlocked, tasks, seesAll, notified, inScope, references.Contains(transfer.Id));
    }

    // Only the outsourcing reference channel uses the work-order vendor scope. Ordinary transfers
    // still use the transfer range, sender, reviewer and notification rules independently.
    private static async Task<HashSet<ulong>> ReferenceIdsAsync(OemUnitOfWork uow, OemActor actor,
        IReadOnlySet<string> permissions, IReadOnlyCollection<OemTransfer> transfers, CancellationToken ct)
    {
        if (actor is not InternalOemActor || !permissions.Contains("outsource:view") ||
            !permissions.Contains(OemPermissions.OutsourceFileView)) return [];
        var bound = transfers.Where(t => t.OutsourceItemId.HasValue && t.LifecycleStatus == TransferLifecycle.Released).ToArray();
        if (bound.Length == 0) return [];
        var scope = await OutsourceVendorScope.LoadAsync(uow.Db, actor.Id, ct);
        if (scope.All) return bound.Select(t => t.Id).ToHashSet();
        var ids = bound.Where(t => scope.VendorIds.Contains(t.OemCompanyId)).Select(t => t.Id).ToArray();
        if (ids.Length == 0) return [];
        var visibleItems = scope.Items(uow.Db.OutsourceItems.AsNoTracking());
        return (await (from link in uow.Db.OemTransferOutsourceItems.AsNoTracking()
                       join item in visibleItems on link.OutsourceItemId equals item.Id
                       where Enumerable.Contains(ids, link.TransferId)
                       select link.TransferId).Distinct().ToArrayAsync(ct)).ToHashSet();
    }

    /// <param name="approverTaskStatuses">The caller's own approval task statuses on the transfer (internal, outbound only).</param>
    private static TransferCapabilities Evaluate(OemActor actor, IReadOnlySet<string> permissions, OemTransfer transfer,
        bool approvalBlocked, IReadOnlyCollection<string> approverTaskStatuses, bool seesAll, bool notified, bool inScope, bool referenceAllowed)
    {
        // Only a task the user has to decide or did decide shows the transfer: one not reached yet, reassigned
        // away or cancelled does not, and neither does any task once the approval permission is gone.
        var canApprove = permissions.Contains(OemPermissions.FlowApprove);
        var anyTask = canApprove && approverTaskStatuses.Any(status => status is FlowTaskStatuses.Pending or FlowTaskStatuses.Approved or FlowTaskStatuses.Rejected);
        var activeTask = canApprove && approverTaskStatuses.Contains(FlowTaskStatuses.Pending);
        var facts = new TransferFacts(transfer.Direction, transfer.OemCompanyId, transfer.LifecycleStatus,
            transfer.InternalSenderUserId, transfer.OemSenderAccountId, approvalBlocked,
            BoundToOutsourceItem: referenceAllowed);
        return TransferAccess.Evaluate(facts, ActorFacts.For(actor, permissions, activeTask, anyTask, seesAll, notified, inScope));
    }

    private static string? WorkOrderText(OemTransfer transfer, Dictionary<ulong, string> workOrders,
        Dictionary<ulong, IReadOnlyList<(ulong Id, string No)>> linked)
    {
        var numbers = linked.TryGetValue(transfer.Id, out var rows)
            ? rows.OrderBy(row => row.Id == transfer.OutsourceItemId ? 0 : 1).ThenBy(row => row.No, StringComparer.Ordinal).Select(row => row.No).ToList()
            : [];
        if (transfer.OutsourceItemId is ulong itemId && numbers.Count == 0 && workOrders.TryGetValue(itemId, out var single)) numbers.Add(single);
        return numbers.Count == 0 ? null : string.Join("、", numbers);
    }

    /// <summary>A file the detail view marks downloadable: validated, available and not past its purge time.</summary>
    private static bool ReadyForDownload(string validationStatus, string payloadStatus, DateTime? purgeDueAt, DateTime now) =>
        validationStatus == ValidationStatuses.Valid && payloadStatus == PayloadStatuses.Available
        && (purgeDueAt is null || purgeDueAt > now);

    private static string NormalizeApprovalStatus(string value) => value.Trim().ToUpperInvariant() switch
    {
        "PENDING" => FlowInstanceStatuses.InProgress,
        "APPROVED" => FlowInstanceStatuses.Completed,
        FlowInstanceStatuses.WaitingFiles => FlowInstanceStatuses.WaitingFiles,
        FlowInstanceStatuses.InProgress => FlowInstanceStatuses.InProgress,
        FlowInstanceStatuses.ApprovalBlocked => FlowInstanceStatuses.ApprovalBlocked,
        FlowInstanceStatuses.Completed => FlowInstanceStatuses.Completed,
        FlowInstanceStatuses.Skipped => FlowInstanceStatuses.Skipped,
        FlowInstanceStatuses.Rejected => FlowInstanceStatuses.Rejected,
        FlowInstanceStatuses.Cancelled => FlowInstanceStatuses.Cancelled,
        _ => throw ApiException.BadRequest("审批状态筛选值无效"),
    };

    private static string? ValidationMessage(string validationStatus, string? lastError) => validationStatus switch
    {
        ValidationStatuses.Pending => "等待文件校验",
        ValidationStatuses.Validating => "正在校验文件",
        ValidationStatuses.Valid => "文件校验通过",
        ValidationStatuses.Invalid => lastError ?? "文件未通过校验",
        ValidationStatuses.Error => lastError ?? "文件校验多次失败",
        _ => null,
    };

    /// <param name="actor">
    /// The caller. An OEM account only learns that a released transfer was approved (SKIPPED reads as APPROVED, the
    /// blocked reason is dropped) and sees an internal sender's name without the employee number.
    /// </param>
    private static async Task<Dictionary<ulong, OemTransferSummaryResponse>> SummariesAsync(
        OemUnitOfWork uow, IReadOnlyCollection<OemTransfer> transfers, OemActor actor, CancellationToken ct)
    {
        var db = uow.Db;
        var forVendor = actor is OemAccountActor;
        var ids = transfers.Select(transfer => transfer.Id).ToArray();
        var companyIds = transfers.Select(transfer => transfer.OemCompanyId).Distinct().ToArray();
        var companies = await db.OemCompanies.AsNoTracking().Where(company => Enumerable.Contains(companyIds, company.Id))
            .ToDictionaryAsync(company => company.Id, company => company.Name, ct);
        var itemIds = transfers.Select(transfer => transfer.OutsourceItemId).OfType<ulong>().Distinct().ToArray();
        var workOrders = await db.OutsourceItems.AsNoTracking().Where(item => Enumerable.Contains(itemIds, item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.WorkOrderNo, ct);
        // A transfer may carry several work orders: the first one (the bound item) leads, the rest follow in number order.
        var linkedWorkOrders = (await (from link in db.OemTransferOutsourceItems.AsNoTracking()
                                       join item in db.OutsourceItems.AsNoTracking() on link.OutsourceItemId equals item.Id
                                       where Enumerable.Contains(ids, link.TransferId)
                                       select new { link.TransferId, item.Id, item.WorkOrderNo }).ToArrayAsync(ct))
            .GroupBy(row => row.TransferId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<(ulong Id, string No)>)group.Select(row => (row.Id, row.WorkOrderNo)).ToArray());
        var userIds = transfers.Where(transfer => transfer.InternalSenderUserId.HasValue).Select(transfer => transfer.InternalSenderUserId!.Value).Distinct().ToArray();
        var users = await db.Users.AsNoTracking().Where(user => Enumerable.Contains(userIds, user.Id))
            .ToDictionaryAsync(user => user.Id, user => new { user.EmployeeNo, user.RealName }, ct);
        var accountIds = transfers.Where(transfer => transfer.OemSenderAccountId.HasValue).Select(transfer => transfer.OemSenderAccountId!.Value).Distinct().ToArray();
        var accounts = await db.OemAccounts.AsNoTracking().Where(account => Enumerable.Contains(accountIds, account.Id))
            .ToDictionaryAsync(account => account.Id, account => account.EmployeeNo, ct);
        var files = await db.OemTransferFiles.AsNoTracking()
            .Where(file => Enumerable.Contains(ids, file.TransferId) && (file.PurgeReason == null || file.PurgeReason != PurgeReasons.FileRemoved))
            .Select(file => new { file.TransferId, file.SizeBytes, file.Ext, file.ScanStatus, file.PayloadStatus, file.PurgeDueAt }).ToArrayAsync(ct);
        // Who the vendor chose to notify (inbound only). Names only: a vendor account must never learn employee numbers.
        var recipientNames = (await db.OemTransferInternalRecipients.AsNoTracking()
                .Where(item => Enumerable.Contains(ids, item.TransferId))
                .Join(db.Users, item => item.UserId, user => user.Id, (item, user) => new { item.TransferId, user.RealName, user.Id })
                .ToArrayAsync(ct))
            .GroupBy(item => item.TransferId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.OrderBy(item => item.Id).Select(item => item.RealName).ToArray());
        var instances = await db.OemFlowInstances.AsNoTracking().Where(instance => Enumerable.Contains(ids, instance.TransferId))
            .ToDictionaryAsync(instance => instance.TransferId, instance => new { instance.Status, instance.BlockedReason }, ct);
        // Content access per row, evaluated in batch with the same rule as CapabilitiesAsync.
        IReadOnlySet<string> permissions = new HashSet<string>();
        var taskStatuses = new Dictionary<ulong, string[]>();
        var seesAll = false;
        IReadOnlySet<ulong> notified = new HashSet<ulong>();
        IReadOnlySet<ulong> inScope = new HashSet<ulong>();
        if (actor is InternalOemActor)
        {
            permissions = await OemAuthorizer.InternalPermissionsAsync(uow, actor.Id, ct);
            var range = await TransferRangeAsync(uow, (InternalOemActor)actor, ct);
            seesAll = range.SeesAll;
            var notifiedActorId = actor.Id;
            notified = (await db.OemTransferInternalRecipients.AsNoTracking()
                .Where(item => item.UserId == notifiedActorId && Enumerable.Contains(ids, item.TransferId))
                .Select(item => item.TransferId).ToArrayAsync(ct)).ToHashSet();
            if (range.ScopedUserIds.Length > 0)
            {
                var inboundIds = transfers.Where(transfer => transfer.Direction == TransferDirections.OemToInternal).Select(transfer => transfer.Id).ToArray();
                var scopedRecipients = inboundIds.Length == 0 ? [] : await db.OemTransferInternalRecipients.AsNoTracking()
                    .Where(item => Enumerable.Contains(inboundIds, item.TransferId)
                        && Enumerable.Contains(range.ScopedUserIds, item.UserId))
                    .Select(item => item.TransferId).ToArrayAsync(ct);
                inScope = transfers.Where(transfer => transfer.Direction == TransferDirections.InternalToOem
                        ? transfer.InternalSenderUserId is ulong senderId
                            && Enumerable.Contains(range.ScopedUserIds, senderId)
                        : scopedRecipients.Contains(transfer.Id))
                    .Select(transfer => transfer.Id).ToHashSet();
            }
            var outboundIds = transfers.Where(transfer => transfer.Direction == TransferDirections.InternalToOem).Select(transfer => transfer.Id).ToArray();
            if (outboundIds.Length > 0)
            {
                var actorId = actor.Id;
                taskStatuses = (await db.OemFlowTasks.AsNoTracking().Where(task => task.ApproverUserId == actorId)
                        .Join(db.OemFlowInstances.Where(instance => Enumerable.Contains(outboundIds, instance.TransferId)),
                            task => task.InstanceId, instance => instance.Id, (task, instance) => new { instance.TransferId, task.Status })
                        .ToArrayAsync(ct))
                    .GroupBy(item => item.TransferId).ToDictionary(group => group.Key, group => group.Select(item => item.Status).ToArray());
            }
        }
        var now = uow.Now;
        var references = await ReferenceIdsAsync(uow, actor, permissions, transfers, ct);
        var result = new Dictionary<ulong, OemTransferSummaryResponse>();
        foreach (var transfer in transfers)
        {
            var own = files.Where(file => file.TransferId == transfer.Id).ToArray();
            instances.TryGetValue(transfer.Id, out var instance);
            var outbound = transfer.Direction == TransferDirections.InternalToOem;
            var capabilities = Evaluate(actor, permissions, transfer,
                approvalBlocked: actor is InternalOemActor && outbound && instance?.Status == FlowInstanceStatuses.ApprovalBlocked,
                taskStatuses.GetValueOrDefault(transfer.Id) ?? [], seesAll, notified.Contains(transfer.Id), inScope.Contains(transfer.Id), references.Contains(transfer.Id));
            var approvalStatus = transfer.Direction == TransferDirections.OemToInternal ? "NOT_REQUIRED" : instance?.Status switch
            {
                null => null,
                FlowInstanceStatuses.InProgress => "PENDING",
                FlowInstanceStatuses.Completed => "APPROVED",
                FlowInstanceStatuses.Skipped when forVendor => "APPROVED",
                var value => value,
            };
            var sender = transfer.InternalSenderUserId is ulong userId && users.TryGetValue(userId, out var user)
                ? new OemPersonRefResponse(OemRealms.Internal, userId, forVendor ? string.Empty : user.EmployeeNo, user.RealName)
                : transfer.OemSenderAccountId is ulong accountId && accounts.TryGetValue(accountId, out var account)
                    ? new OemPersonRefResponse(OemRealms.Oem, accountId, account, account)
                    : new OemPersonRefResponse("unknown", 0UL, "", "");
            result[transfer.Id] = new OemTransferSummaryResponse(
                transfer.Id, transfer.Direction, transfer.OemCompanyId, companies.GetValueOrDefault(transfer.OemCompanyId),
                transfer.OutsourceItemId, WorkOrderText(transfer, workOrders, linkedWorkOrders),
                transfer.Title, sender, transfer.SignerName, recipientNames.GetValueOrDefault(transfer.Id) ?? [],
                transfer.LifecycleStatus, approvalStatus,
                ApprovalBlockedReason: !forVendor && instance?.Status == FlowInstanceStatuses.ApprovalBlocked ? instance.BlockedReason : null,
                ValidationSummary: ValidationSummary(own.Select(file => file.ScanStatus).ToArray()),
                FileCount: own.Length,
                TotalBytes: own.Aggregate(0UL, (sum, file) => sum + file.SizeBytes),
                AvailableCount: own.Count(file => file.PayloadStatus == PayloadStatuses.Available),
                PurgePendingCount: own.Count(file => file.PayloadStatus == PayloadStatuses.PurgePending),
                PurgedCount: own.Count(file => file.PayloadStatus == PayloadStatuses.Purged),
                MissingCount: own.Count(file => file.PayloadStatus is PayloadStatuses.StorageLost or PayloadStatuses.MissingUnverified),
                DownloadableCount: capabilities.CanDownload
                    ? own.Count(file => ReadyForDownload(file.ScanStatus, file.PayloadStatus, file.PurgeDueAt, now)) : 0,
                PreviewableCount: capabilities.CanPreview
                    ? own.Count(file => ReadyForDownload(file.ScanStatus, file.PayloadStatus, file.PurgeDueAt, now)
                        && OemPreviewFormats.IsPreviewable(file.Ext, file.SizeBytes)) : 0,
                transfer.CreatedAt, transfer.SentAt, transfer.ReleasedAt,
                // When the last file is (or was) deleted; unknown while any file has no scheduled deletion.
                own.Length > 0 && own.All(file => file.PurgeDueAt != null) ? own.Max(file => file.PurgeDueAt) : null,
                transfer.ConcurrencyVersion);
        }
        return result;
    }

    /// <summary>Read-only aggregation: failures dominate, then in-progress states; VALID only when every file is valid.</summary>
    internal static string? ValidationSummary(IReadOnlyCollection<string> statuses)
    {
        if (statuses.Count == 0) return null;
        if (statuses.Contains(ValidationStatuses.Invalid)) return ValidationStatuses.Invalid;
        if (statuses.Contains(ValidationStatuses.Error)) return ValidationStatuses.Error;
        if (statuses.Contains(ValidationStatuses.Validating)) return ValidationStatuses.Validating;
        if (statuses.Contains(ValidationStatuses.Pending)) return ValidationStatuses.Pending;
        return statuses.All(status => status == ValidationStatuses.Valid)
            ? ValidationStatuses.Valid
            : ValidationStatuses.Error;
    }

    private static async Task<OemApprovalInfoResponse?> ApprovalAsync(OemUnitOfWork uow, ulong transferId, CancellationToken ct)
    {
        var db = uow.Db;
        var instance = await db.OemFlowInstances.AsNoTracking().SingleOrDefaultAsync(item => item.TransferId == transferId, ct);
        if (instance is null) return null;
        var nodes = await db.OemFlowInstanceNodes.AsNoTracking().Where(node => node.InstanceId == instance.Id).OrderBy(node => node.SortNo).ToArrayAsync(ct);
        var tasks = await db.OemFlowTasks.AsNoTracking().Where(task => task.InstanceId == instance.Id).OrderBy(task => task.Id).ToArrayAsync(ct);
        var people = tasks.Select(task => task.ApproverUserId).Append(instance.InitiatorUserId).Distinct().ToArray();
        var names = await db.Users.AsNoTracking().Where(user => Enumerable.Contains(people, user.Id))
            .ToDictionaryAsync(user => user.Id, user => new { user.EmployeeNo, user.RealName }, ct);
        var template = await db.OemFlowTemplates.AsNoTracking().Where(item => item.Id == instance.TemplateId).Select(item => item.Name).SingleOrDefaultAsync(ct);
        return new OemApprovalInfoResponse(
            instance.Id, instance.Status, instance.BlockedReason, instance.CurrentSortNo, instance.ConcurrencyVersion,
            template,
            nodes.Select(node => new OemApprovalNodeResponse(
                node.SortNo, node.Name, node.ApproverSource, node.ApprovalMode, node.Status, node.SkipReason, node.UsedFallback, node.CompletedAt,
                tasks.Where(task => task.InstanceNodeId == node.Id).Select(task => new OemApprovalTaskResponse(
                    task.Id, task.Status, task.ApproverUserId,
                    names.GetValueOrDefault(task.ApproverUserId)?.RealName,
                    names.GetValueOrDefault(task.ApproverUserId)?.EmployeeNo,
                    task.Reason, task.DecidedAt, task.ConcurrencyVersion)).ToArray())).ToArray());
    }
}
