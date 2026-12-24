using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Oem.Data;

namespace Yf.Api.Modules.Outsource;

internal static class OutsourceMailStatuses
{
    internal const string Queued = "QUEUED";
    internal const string Sending = "SENDING";
    internal const string Sent = "SENT";
    internal const string Partial = "PARTIAL";
    internal const string Failed = "FAILED";
}

/// <summary>
/// Vendor mails of the outsourcing list. Purchasing previews the mails (one per vendor, plus a withdrawal for a vendor an
/// item was taken from), then confirms with the preview's fingerprint; the server alone decides vendor recipients and
/// the default copy list. Confirmation freezes content and attachment, marks the items sent and queues the mails for
/// <see cref="OutsourceMailWorker"/>. See 外协清单契约 → 发送.
/// </summary>
public sealed class OutsourceMailService(IDbContextFactory<YfDbContext> dbFactory, AuditService audit, OutsourceMailSignal signal)
{
    internal const int MaximumItems = 500;
    internal const int MaximumExtraCcPerMail = 20;
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    private sealed record Address(string Email, string? Name, ulong? UserId);

    private sealed record Draft(
        string Key, string Kind, ulong VendorId, string VendorName, Address[] To, Address[] DefaultCc,
        OutsourceItemResponse[] Items, Dictionary<ulong, IReadOnlySet<string>> Changed);

    private sealed record Plan(Draft[] Drafts, string Fingerprint, OutsourceItemResponse[] Items, OutsourceFieldLayout Layout)
    {
        /// <summary>The fields included in the attachment and the "as last sent" snapshot.</summary>
        public OutsourceWorkbook.Field[] VendorFields { get; } = Layout.MailWorkbookFields();

        /// <summary>The body table's columns, limited to what vendors see.</summary>
        public OutsourceWorkbook.Field[] BodyFields(string kind) => Layout.MailBodyFields(OutsourceMailContent.BodyKeys(kind));
    }

    // ---- preview and send ----

    public async Task<OutsourceMailPreviewResponse> PreviewAsync(CurrentUser actor, OutsourceMailPreviewRequest request, CancellationToken ct)
    {
        var ids = ValidateItems(request.ItemIds);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.View, OutsourcePermissions.Send);
        var rows = await context.OutsourceItems.AsNoTracking().Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        var plan = await PlanAsync(context, actor, ids, rows, ct);
        var day = await BusinessDayAsync(context, ct);
        return new(plan.Fingerprint, plan.Drafts.Select(draft => new OutsourceMailDraft(
            draft.Key, draft.Kind, draft.VendorId, draft.VendorName,
            OutsourceMailContent.Subject(draft.Kind, draft.VendorName, day, draft.Items.Length),
            draft.To.Select(Json).ToArray(), draft.DefaultCc.Select(Json).ToArray(),
            draft.Items.Select(x => x.Id).ToArray(), draft.Items.Select(x => x.WorkOrderNo).ToArray(),
            draft.Items.Select(x => x.Customer ?? "").Distinct(StringComparer.Ordinal).Count(),
            OutsourceMailContent.Html(draft.Kind, draft.VendorName, draft.Items, draft.Changed, plan.BodyFields(draft.Kind)))).ToArray());
    }

    public async Task<OutsourceMailSendResponse> SendAsync(CurrentUser actor, OutsourceMailSendRequest request, CancellationToken ct)
    {
        var ids = ValidateItems(request.ItemIds);
        var requestKey = request.RequestKey?.Trim() ?? "";
        if (requestKey.Length is < 8 or > 64 || !requestKey.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw ApiException.BadRequest("requestKey 无效");
        if (string.IsNullOrWhiteSpace(request.Fingerprint)) throw ApiException.BadRequest("请先预览邮件");

        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.View, OutsourcePermissions.Send);
        // A sender may recover their own confirmation result without permission to read the mail history.
        async Task<bool> IsRepeatAsync()
        {
            var batch = await context.OutsourceMailBatches.AsNoTracking()
                .SingleOrDefaultAsync(x => x.RequestKey == requestKey, ct);
            if (batch is null) return false;
            if (batch.CreatedBy != actor.Id) throw ApiException.Conflict("该请求标识已使用，请重新预览后再发送");
            return true;
        }
        if (await IsRepeatAsync())
        {
            await transaction.RollbackAsync(ct);
            return new(await MailsAsync(context, actor.Id, VisibleMail(context, await OutsourceVendorScope.LoadAsync(context, actor.Id, ct)).Where(x => x.BatchKey == requestKey), ct));
        }
        var rows = new List<OutsourceItem>(ids.Length);
        foreach (var id in ids.Order())
        {
            rows.Add(await context.OutsourceItems.FromSqlInterpolated($"SELECT * FROM outsource_items WHERE id={id} FOR UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("外协记录不存在或已被删除"));
        }
        // The same confirmation may have committed while this one waited for the row locks.
        if (await IsRepeatAsync())
        {
            await transaction.RollbackAsync(ct);
            return new(await MailsAsync(context, actor.Id, VisibleMail(context, await OutsourceVendorScope.LoadAsync(context, actor.Id, ct)).Where(x => x.BatchKey == requestKey), ct));
        }
        var plan = await PlanAsync(context, actor, ids, rows, ct);
        if (!string.Equals(plan.Fingerprint, request.Fingerprint, StringComparison.Ordinal))
            throw ApiException.VersionConflict("资料或收件人已变动，请重新预览后再发送");
        var extra = await ResolveExtraCcAsync(context, plan, request.ExtraCc, ct);

        var day = await BusinessDayAsync(context, ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        context.OutsourceMailBatches.Add(new OutsourceMailBatch { RequestKey = requestKey, CreatedBy = actor.Id });
        await context.SaveChangesAsync(ct);
        var mails = new List<OutsourceMail>();
        foreach (var draft in plan.Drafts)
        {
            var notice = draft.Kind == OutsourceMailKinds.Notice;
            var mail = new OutsourceMail
            {
                BatchKey = requestKey, Kind = draft.Kind, VendorId = draft.VendorId, CreatedBy = actor.Id,
                Subject = OutsourceMailContent.Subject(draft.Kind, draft.VendorName, day, draft.Items.Length),
                BodyHtml = OutsourceMailContent.Html(draft.Kind, draft.VendorName, draft.Items, draft.Changed, plan.BodyFields(draft.Kind)),
                BodyText = OutsourceMailContent.Text(draft.Kind, draft.VendorName, draft.Items, plan.BodyFields(draft.Kind)),
                AttachmentName = notice ? OutsourceMailContent.AttachmentName(draft.VendorName, day) : null,
                Attachment = notice ? OutsourceWorkbook.Build(draft.Items, draft.Changed, plan.VendorFields, OutsourceWorkbook.Purpose.MailAttachment) : null,
                Status = OutsourceMailStatuses.Queued, NextAttemptAt = now,
            };
            context.OutsourceMails.Add(mail);
            await context.SaveChangesAsync(ct);
            var recipients = draft.To.Select(x => Recipient(mail.Id, "TO", x, "VENDOR"))
                .Concat(draft.DefaultCc.Select(x => Recipient(mail.Id, "CC", x, "DEFAULT_CC")))
                .Concat(extra.GetValueOrDefault(draft.Key, []).Select(x => Recipient(mail.Id, "CC", x, "EXTRA")));
            context.OutsourceMailRecipients.AddRange(recipients);
            context.OutsourceMailItems.AddRange(draft.Items.Select(x => new OutsourceMailItem { MailId = mail.Id, ItemId = x.Id, WorkOrderNo = x.WorkOrderNo }));
            mails.Add(mail);
        }
        await context.SaveChangesAsync(ct);

        // Everything mailed as a notice is now "sent" to its current vendor, with what it showed.
        var sentIds = plan.Drafts.Where(x => x.Kind == OutsourceMailKinds.Notice).SelectMany(x => x.Items).Select(x => x.Id).ToHashSet();
        var states = await OutsourceRevertState.CaptureAsync(context, [.. rows.Where(x => sentIds.Contains(x.Id))], ct);
        foreach (var item in plan.Drafts.Where(x => x.Kind == OutsourceMailKinds.Notice).SelectMany(x => x.Items))
        {
            var snapshot = JsonSerializer.Serialize(OutsourceWorkbook.Snapshot(item, plan.VendorFields), SnapshotJson);
            await context.OutsourceItems.Where(x => x.Id == item.Id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.SendStatus, OutsourceSendStatuses.Sent)
                .SetProperty(x => x.NotifiedVendorId, item.VendorId)
                .SetProperty(x => x.LastSentSnapshot, snapshot)
                .SetProperty(x => x.LastSentAt, now)
                .SetProperty(x => x.LastSentState, states.GetValueOrDefault(item.Id)), ct);
        }
        await audit.WriteAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id,
            "OUTSOURCE_MAIL_SEND", "outsource_mail", null, new
            {
                targetName = "外协邮件",
                mails = plan.Drafts.Select(x => new { x.Kind, vendor = x.VendorName, count = x.Items.Length }).ToArray(),
                extraCc = extra.Values.Sum(x => x.Length),
            }, null, ct);
        await transaction.CommitAsync(ct);
        signal.Wake();
        var mailIds = mails.Select(x => x.Id).ToArray();
        return new(await MailsAsync(context, actor.Id, context.OutsourceMails.Where(x => mailIds.Contains(x.Id)), ct));
    }

    /// <summary>Freezes one vendor-triggered mail in the caller's handoff transaction.</summary>
    internal static async Task<bool> QueueElectricalHandoffAsync(YfDbContext context, OutsourceItemResponse item,
        ulong oemAccountId, string signer, DateTime occurredAt, CancellationToken ct)
    {
        var to = await ModuleRecipientsAsync(context, OutsourceDefaultCcModules.ElectricalHandoff, ct);
        if (to.Length == 0) return false;

        var vendorEmails = await RecipientContacts(context).Where(x => x.OemCompanyId == item.VendorId)
            .OrderBy(x => x.Id).Select(x => x.Email!).ToArrayAsync(ct);
        // This prefix is outside the format accepted for a purchasing confirmation requestKey.
        var requestKey = $"electrical:{Guid.NewGuid():N}";
        var vendorVisible = (await OutsourceFieldLayout.LoadAsync(context, ct)).VendorColumns.Select(column => column.Key)
            .ToHashSet(StringComparer.Ordinal);
        var content = OutsourceMailContent.ElectricalHandoff(item, signer, occurredAt, vendorVisible);
        context.OutsourceMailBatches.Add(new OutsourceMailBatch
        {
            RequestKey = requestKey, CreatedByOemAccountId = oemAccountId, CreatedAt = occurredAt,
        });
        var mail = new OutsourceMail
        {
            BatchKey = requestKey, VendorId = item.VendorId, CreatedByOemAccountId = oemAccountId, SignerName = signer,
            Kind = item.ElectricalHandoff ? OutsourceMailKinds.ElectricalHandoff : OutsourceMailKinds.ElectricalHandoffWithdraw,
            Subject = content.Subject, BodyHtml = content.Html, BodyText = content.Text, CreatedAt = occurredAt,
            Status = OutsourceMailStatuses.Queued, NextAttemptAt = occurredAt,
        };
        context.OutsourceMails.Add(mail);
        await context.SaveChangesAsync(ct);
        context.OutsourceMailRecipients.AddRange(to.Select(x => Recipient(mail.Id, "TO", x, "MODULE"))
            .Concat(vendorEmails.Select(email => email.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(email => Recipient(mail.Id, "CC", new Address(email, null, null), "VENDOR"))));
        context.OutsourceMailItems.Add(new OutsourceMailItem { MailId = mail.Id, ItemId = item.Id, WorkOrderNo = item.WorkOrderNo });
        await context.SaveChangesAsync(ct);
        return true;
    }

    private static IQueryable<OemCompanyContact> RecipientContacts(YfDbContext context) =>
        context.OemCompanyContacts.AsNoTracking()
            .Where(contact => contact.OutsourceRecipient && contact.Email != null && contact.Email.Trim() != "");

    private static IQueryable<OutsourceMail> VisibleMail(YfDbContext context, OutsourceVendorScope scope)
    {
        var query = context.OutsourceMails.AsNoTracking();
        return scope.All ? query : query.Where(x => scope.VendorIds.Contains(x.VendorId));
    }

    private async Task<Plan> PlanAsync(YfDbContext context, CurrentUser actor, ulong[] ids, IReadOnlyCollection<OutsourceItem> rows, CancellationToken ct)
    {
        var vendorScope = await OutsourceVendorScope.LoadAsync(context, actor.Id, ct);
        foreach (var row in rows)
        {
            vendorScope.Require(row.VendorId);
            if (row.NotifiedVendorId is { } previous) vendorScope.Require(previous);
        }
        if (rows.Count != ids.Length) throw ApiException.NotFound("外协记录不存在或已被删除");
        // 外发类型分管: a sender mails only the types it is in charge of (a withdrawal counts as sending the item).
        (await OutsourceTypeAccess.LoadAsync(context, actor.Id, OutsourceTypeActions.Send, ct)).RequireSend(rows);
        var reference = await OutsourceReference.LoadAsync(context, ct);
        var items = rows.OrderBy(x => x.Id).ToArray();
        await reference.LoadValuesAsync(context, items, ct);
        var responses = items.ToDictionary(x => x.Id, reference.Json);
        var vendorFields = reference.Layout.MailWorkbookFields();
        // Only the contacts selected for outsourcing belong on this recipient list.
        var vendors = await context.OemCompanies.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var companyIds = rows.Select(row => row.VendorId).Concat(rows.Where(row => row.NotifiedVendorId != null)
            .Select(row => row.NotifiedVendorId!.Value)).Distinct().ToArray();
        var contacts = (await RecipientContacts(context).Where(contact => companyIds.Contains(contact.OemCompanyId))
            .OrderBy(x => x.Id).Select(x => new { x.OemCompanyId, x.Email }).ToArrayAsync(ct)).ToLookup(x => x.OemCompanyId);

        var problems = new List<string>();
        foreach (var item in items)
        {
            var response = responses[item.Id];
            if (item.ClosedAt is not null) problems.Add($"工令 {item.WorkOrderNo} 已完成");
            else if (response.MatchState == OutsourceMatchStates.UnknownType) problems.Add($"工令 {item.WorkOrderNo} 的外发类型不在字典中");
            else if (response.MatchState == OutsourceMatchStates.VendorMismatch) problems.Add($"工令 {item.WorkOrderNo} 的外发类型与厂商不符");
            else if (vendors[item.VendorId].Status != AccountStatuses.Active) problems.Add($"工令 {item.WorkOrderNo} 的厂商已停用");
        }
        var notices = items.GroupBy(x => x.VendorId).OrderBy(g => g.Key).ToArray();
        var withdrawals = items.Where(x => x.NotifiedVendorId is { } old && old != x.VendorId)
            .GroupBy(x => x.NotifiedVendorId!.Value).OrderBy(g => g.Key).ToArray();
        foreach (var vendorId in notices.Select(g => g.Key).Concat(withdrawals.Select(g => g.Key)).Distinct())
        {
            if (!contacts[vendorId].Any()) problems.Add($"厂商「{vendors[vendorId].Name}」未指定外协收件人，请在「外协管理设定 → 厂商与账号」中维护");
        }
        if (problems.Count > 0) throw ApiException.BadRequest(ListProblems(problems));

        var defaultCc = await ModuleRecipientsAsync(context, OutsourceDefaultCcModules.Notice, ct);
        Address[] To(ulong vendorId) => contacts[vendorId].Select(x => new Address(x.Email!.Trim(), null, null))
            .DistinctBy(x => x.Email, StringComparer.OrdinalIgnoreCase).ToArray();

        var drafts = new List<Draft>();
        foreach (var group in notices)
        {
            var groupItems = group.Select(x => responses[x.Id]).ToArray();
            var changed = group.ToDictionary(x => x.Id, x => x.NotifiedVendorId == x.VendorId && x.LastSentSnapshot is { } json
                ? OutsourceWorkbook.Changed(responses[x.Id], JsonSerializer.Deserialize<Dictionary<string, string?>>(json, SnapshotJson), vendorFields)
                : (IReadOnlySet<string>)new HashSet<string>(StringComparer.Ordinal));
            drafts.Add(new($"{OutsourceMailKinds.Notice}:{group.Key}", OutsourceMailKinds.Notice, group.Key, vendors[group.Key].Name,
                To(group.Key), defaultCc, groupItems, changed));
        }
        foreach (var group in withdrawals)
        {
            drafts.Add(new($"{OutsourceMailKinds.Withdraw}:{group.Key}", OutsourceMailKinds.Withdraw, group.Key, vendors[group.Key].Name,
                To(group.Key), defaultCc, group.Select(x => responses[x.Id]).ToArray(), []));
        }

        var fingerprint = new StringBuilder();
        foreach (var draft in drafts)
        {
            fingerprint.Append(draft.Key).Append('|').Append(draft.VendorName).Append('|')
                .AppendJoin(',', draft.To.Select(x => x.Email.ToLowerInvariant()).Order(StringComparer.Ordinal)).Append('|')
                .AppendJoin(',', draft.DefaultCc.Select(x => x.Email.ToLowerInvariant()).Order(StringComparer.Ordinal)).Append('|')
                .AppendJoin(',', draft.Items.Select(x => $"{x.Id}:{x.UpdatedAt.Ticks}")).Append('\n');
        }
        // Reference data shown in the mail (type labels) also feeds the fingerprint through the rendered values.
        foreach (var item in responses.Values) fingerprint.AppendJoin('\u001f', OutsourceWorkbook.Snapshot(item, vendorFields).Values).Append('\n');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.ToString()))).ToLowerInvariant();
        return new(drafts.ToArray(), hash, responses.Values.ToArray(), reference.Layout);
    }

    private static async Task<Dictionary<string, Address[]>> ResolveExtraCcAsync(
        YfDbContext context, Plan plan, OutsourceExtraCc[]? requested, CancellationToken ct)
    {
        var result = new Dictionary<string, Address[]>(StringComparer.Ordinal);
        foreach (var entry in requested ?? [])
        {
            if (entry is null) continue;
            var draft = plan.Drafts.SingleOrDefault(x => x.Key == entry.Key) ?? throw ApiException.BadRequest("抄送对应的邮件不存在，请重新预览");
            var userIds = (entry.UserIds ?? []).Distinct().ToArray();
            var emails = (entry.Emails ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var email in emails) AdminValidation.Email(email);
            var users = await context.Users.AsNoTracking().Where(x => userIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Email, x.RealName, x.UserType, x.Status }).ToArrayAsync(ct);
            if (users.Length != userIds.Length || users.Any(x => x.UserType != UserTypes.Internal || x.Status != AccountStatuses.Active || x.Email == ""))
                throw ApiException.BadRequest("抄送人员必须是填写了邮箱的启用内部账号");
            var existing = draft.To.Concat(draft.DefaultCc).Select(x => x.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var addresses = users.Select(x => new Address(x.Email, x.RealName, x.Id))
                .Concat(emails.Select(x => new Address(x, null, null)))
                .Where(x => existing.Add(x.Email)).ToArray();
            if (addresses.Length > MaximumExtraCcPerMail) throw ApiException.BadRequest($"每封邮件最多另加 {MaximumExtraCcPerMail} 位抄送");
            result[draft.Key] = addresses;
        }
        return result;
    }

    // ---- records ----

    public async Task<PageResponse<OutsourceMailResponse>> ListAsync(
        CurrentUser actor, ulong? vendorId, string? status, ulong page, uint size, ulong offset, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.MailView);
        var scope = await OutsourceVendorScope.LoadAsync(context, actor.Id, ct);
        var query = VisibleMail(context, scope);
        if (vendorId is { } vendor) query = query.Where(x => x.VendorId == vendor);
        if (!string.IsNullOrEmpty(status)) query = query.Where(x => x.Status == status);
        var total = (ulong)await query.LongCountAsync(ct);
        var mails = await MailsAsync(context, actor.Id, query.OrderByDescending(x => x.Id).Page(offset, size), ct);
        return new(mails, total, page, size);
    }

    /// <summary>Queues a failed mail again with exactly the content it had, as long as that content is still right.</summary>
    public async Task<OutsourceMailResponse> RetryAsync(CurrentUser actor, ulong id, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.MailView, OutsourcePermissions.MailRetry);
        var mail = await context.OutsourceMails
            .FromSqlInterpolated($"SELECT * FROM outsource_mails WHERE id={id} FOR UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound();
        var vendorScope = await OutsourceVendorScope.LoadAsync(context, actor.Id, ct);
        vendorScope.Require(mail.VendorId);
        if (mail.Status != OutsourceMailStatuses.Failed)
            throw ApiException.Conflict("只有发送失败的邮件可以重新发送");
        var links = await context.OutsourceMailItems.AsNoTracking().Where(x => x.MailId == id).OrderBy(x => x.ItemId).ToArrayAsync(ct);
        // The same row locks, in id order, as confirming a send: a reassignment, completion, deletion or newer mail has
        // either committed before the check below or waits for this retry.
        var mailItems = await OutsourceItemService.LockRowsAsync(context, links.Select(x => x.ItemId).ToArray(), ct);
        foreach (var item in mailItems) vendorScope.Require(item.VendorId);
        (await OutsourceTypeAccess.LoadAsync(context, actor.Id, OutsourceTypeActions.Send, ct)).RequireSend(mailItems);
        await RequireStillCurrentAsync(context, mail, links, mailItems, ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        await context.OutsourceMails.Where(x => x.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, OutsourceMailStatuses.Queued).SetProperty(x => x.Attempts, 0)
                .SetProperty(x => x.NextAttemptAt, now).SetProperty(x => x.LastError, (string?)null), ct);
        await context.OutsourceMailRecipients.Where(x => x.MailId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Rejected, false), ct);
        // The resend is the notice again: items that went back to "待通知" because of this failure (and were not edited since) are sent again.
        if (mail.Kind == OutsourceMailKinds.Notice)
            await context.OutsourceItems.Where(item => item.SendStatus == OutsourceSendStatuses.PendingNotice && item.NotifiedVendorId == mail.VendorId
                    && item.UpdatedAt <= mail.UpdatedAt
                    && context.OutsourceMailItems.Any(link => link.MailId == id && link.ItemId == item.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.SendStatus, OutsourceSendStatuses.Sent), ct);
        await audit.WriteAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id,
            "OUTSOURCE_MAIL_RETRY", "outsource_mail", id, new { targetName = "外协邮件" }, null, ct);
        await transaction.CommitAsync(ct);
        signal.Wake();
        return (await MailsAsync(context, actor.Id, context.OutsourceMails.Where(x => x.Id == id), ct)).Single();
    }

    /// <summary>
    /// A resend repeats frozen content, so it is refused once the work orders have moved on: the whole mail, never a part of
    /// it. Call with the mail's work-order rows locked. See 外协清单契约 → 重新发送前的核对.
    /// </summary>
    private static async Task RequireStillCurrentAsync(YfDbContext context, OutsourceMail mail, OutsourceMailItem[] links,
        OutsourceItem[] rows, CancellationToken ct)
    {
        if (mail.Kind == OutsourceMailKinds.Withdraw)
        {
            // "已取消外发给贵司" is wrong only while this vendor has the work order. Matched by number, so one that was deleted
            // and imported again counts; a completed or deleted work order stays withdrawn.
            var numbers = links.Select(x => x.WorkOrderNo).ToArray();
            var held = await context.OutsourceItems.AsNoTracking()
                .Where(x => numbers.Contains(x.WorkOrderNo) && x.VendorId == mail.VendorId)
                .OrderBy(x => x.Id).Select(x => x.WorkOrderNo).ToArrayAsync(ct);
            if (held.Length == 0) return;
            var listed = ListProblems([.. held.Select(no => $"工令 {no} 现在由该厂商承接")]);
            throw ApiException.Conflict($"不能重新发送撤回通知：{listed}。"
                + (held.Length < links.Length ? "邮件里的其他工令如仍需告知撤回，请另行联系厂商" : "这封撤回通知已过时"));
        }

        var handoff = OutsourceMailKinds.IsElectricalHandoff(mail.Kind);
        // A later mail of the same sort takes over, whatever became of it: for notices this is the same "newest notice" as
        // OutsourceMailWorker.UndeliveredItems.
        string[] sameSort = handoff
            ? [OutsourceMailKinds.ElectricalHandoff, OutsourceMailKinds.ElectricalHandoffWithdraw]
            : [OutsourceMailKinds.Notice];
        var itemIds = links.Select(x => x.ItemId).ToArray();
        var superseded = await (from link in context.OutsourceMailItems.AsNoTracking()
                                join later in context.OutsourceMails.AsNoTracking() on link.MailId equals later.Id
                                where itemIds.Contains(link.ItemId) && later.Id > mail.Id && sameSort.Contains(later.Kind)
                                select link.ItemId).ToArrayAsync(ct);
        var current = rows.ToDictionary(x => x.Id);
        var problems = new List<string>();
        foreach (var link in links)
        {
            // Another number under this id is not this work order: MySQL 5.7 can hand a deleted highest id out again.
            var reason = !current.TryGetValue(link.ItemId, out var item) || item.WorkOrderNo != link.WorkOrderNo ? "已删除"
                : item.VendorId != mail.VendorId ? "已改派给其他厂商"
                : item.ClosedAt is not null ? "已完成"
                : handoff && item.ElectricalHandoff != (mail.Kind == OutsourceMailKinds.ElectricalHandoff) ? "的转交状态已改变"
                : superseded.Contains(link.ItemId) ? handoff ? "之后已有更新的转交邮件" : "之后已有更新的通知邮件"
                : null;
            if (reason is not null) problems.Add($"工令 {link.WorkOrderNo} {reason}");
        }
        if (problems.Count > 0)
            throw ApiException.Conflict($"不能重新发送：{ListProblems(problems)}。" + (handoff ? "这封邮件已过时" : "仍需通知的工令请重新发起发送"));
    }

    private static string ListProblems(IReadOnlyList<string> problems) =>
        string.Join("；", problems.Take(10)) + (problems.Count > 10 ? $"……共 {problems.Count} 项" : "");

    public async Task<(byte[] Content, string Name)> AttachmentAsync(CurrentUser actor, ulong id, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.MailView, OutsourcePermissions.MailAttachment);
        var scope = await OutsourceVendorScope.LoadAsync(context, actor.Id, ct);
        var row = await VisibleMail(context, scope).Where(x => x.Id == id)
            .Select(x => new { x.Attachment, x.AttachmentName, x.ContentPurgedAt }).SingleOrDefaultAsync(ct);
        if (row is { ContentPurgedAt: not null, AttachmentName: not null })
            throw ApiException.NotFound("该邮件的附件已超过保留期限并已清除");
        if (row?.Attachment is null || row.AttachmentName is null) throw ApiException.NotFound("该邮件没有附件");
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await audit.WriteAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id,
            "OUTSOURCE_MAIL_ATTACHMENT_DOWNLOAD", "outsource_mail", id,
            new { targetName = "外协邮件附件", fileName = row.AttachmentName }, null, ct);
        await transaction.CommitAsync(ct);
        return (row.Attachment, row.AttachmentName);
    }

    private static async Task<OutsourceMailResponse[]> MailsAsync(YfDbContext context, ulong actorId, IQueryable<OutsourceMail> query, CancellationToken ct)
    {
        var mails = await query.AsNoTracking().Select(x => new
        {
            x.Id, x.BatchKey, x.Kind, x.VendorId, x.Subject, x.Status, x.AttachmentName, x.Attempts, x.LastError,
            x.CreatedBy, x.SignerName, x.CreatedAt, x.SentAt, x.ContentPurgedAt,
        }).ToArrayAsync(ct);
        var ids = mails.Select(x => x.Id).ToArray();
        var recipients = (await context.OutsourceMailRecipients.AsNoTracking().Where(x => ids.Contains(x.MailId))
            .OrderBy(x => x.Id).ToArrayAsync(ct)).ToLookup(x => x.MailId);
        var items = (await context.OutsourceMailItems.AsNoTracking().Where(x => ids.Contains(x.MailId))
            .OrderBy(x => x.ItemId).ToArrayAsync(ct)).ToLookup(x => x.MailId);
        // A failed mail needs both record access and retry permission, then the type-owner check.
        var canRetry = await AccessService.EffectivePermissionGrants(context)
            .Where(grant => grant.UserId == actorId &&
                (grant.Code == OutsourcePermissions.MailView || grant.Code == OutsourcePermissions.MailRetry))
            .Select(grant => grant.Code).Distinct().CountAsync(ct) == 2;
        var access = canRetry ? await OutsourceTypeAccess.LoadAsync(context, actorId, OutsourceTypeActions.Send, ct) : null;
        var itemIds = items.SelectMany(group => group).Select(x => x.ItemId).Distinct().ToArray();
        var blockedItems = access is null || access.BlockedCodes.Length == 0 ? new HashSet<ulong>()
            : (await context.OutsourceItems.AsNoTracking().Where(x => itemIds.Contains(x.Id)).Select(x => new { x.Id, x.TypeCode }).ToArrayAsync(ct))
                .Where(x => !access.Allows(x.TypeCode)).Select(x => x.Id).ToHashSet();
        var vendorIds = mails.Select(x => x.VendorId).Distinct().ToArray();
        var vendors = await context.OemCompanies.AsNoTracking().Where(x => vendorIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var userIds = mails.Where(x => x.CreatedBy.HasValue).Select(x => x.CreatedBy!.Value).Distinct().ToArray();
        var users = await context.Users.AsNoTracking().Where(x => userIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.RealName, ct);
        return mails.Select(x => new OutsourceMailResponse(
            x.Id, x.BatchKey, x.Kind, x.VendorId, vendors.GetValueOrDefault(x.VendorId) ?? "", x.Subject, x.Status,
            recipients[x.Id].Select(r => new OutsourceMailRecipientResponse(r.Kind, r.Email, r.Name, r.Source, r.Rejected)).ToArray(),
            items[x.Id].Select(i => i.WorkOrderNo).ToArray(), x.AttachmentName, x.Attempts, x.LastError,
            x.SignerName is { } signer ? $"{vendors.GetValueOrDefault(x.VendorId)}（签名：{signer}）"
                : x.CreatedBy is { } userId ? users.GetValueOrDefault(userId) : null,
            DateTime.SpecifyKind(x.CreatedAt, DateTimeKind.Utc),
            x.SentAt is { } sent ? DateTime.SpecifyKind(sent, DateTimeKind.Utc) : null,
            canRetry && !items[x.Id].Any(i => blockedItems.Contains(i.ItemId)),
            x.ContentPurgedAt is { } purged ? DateTime.SpecifyKind(purged, DateTimeKind.Utc) : null)).ToArray();
    }

    // ---- helpers ----

    private static async Task<Address[]> ModuleRecipientsAsync(YfDbContext context, string module, CancellationToken ct)
    {
        var users = await (from cc in context.OutsourceDefaultCc.AsNoTracking()
                           join membership in context.OutsourceDefaultCcModules on cc.UserId equals membership.UserId
                           join user in context.Users on cc.UserId equals user.Id
                           where membership.Module == module && user.Status == AccountStatuses.Active
                               && user.UserType == UserTypes.Internal && user.Email != ""
                           orderby cc.SortNo, user.Id
                           select new { user.Id, user.Email, user.RealName }).ToArrayAsync(ct);
        return users.Where(x => !string.IsNullOrWhiteSpace(x.Email))
            .Select(x => new Address(x.Email.Trim(), x.RealName, x.Id)).ToArray();
    }

    private static OutsourceMailRecipient Recipient(ulong mailId, string kind, Address address, string source) => new()
    {
        MailId = mailId, Kind = kind, Email = address.Email, Name = address.Name is { Length: > 64 } name ? name[..64] : address.Name, Source = source,
    };

    private static OutsourceMailAddress Json(Address address) => new(address.Email, address.Name);

    private static async Task<DateOnly> BusinessDayAsync(YfDbContext context, CancellationToken ct) =>
        DateOnly.FromDateTime((await DbClock.UtcNowAsync(context, ct, 3)).AddHours(8));

    private static ulong[] ValidateItems(ulong[]? ids)
    {
        var distinct = (ids ?? []).Distinct().ToArray();
        if (distinct.Length is < 1 or > MaximumItems) throw ApiException.BadRequest($"请选择 1–{MaximumItems} 条记录");
        return distinct;
    }
}
