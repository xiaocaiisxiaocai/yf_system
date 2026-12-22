using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.SystemManagement;

namespace Yf.Api.Modules.Projects;

internal static class ProjectNotificationService
{
    internal const string StaleProjectMailReason = "收件人已无项目访问权限，通知已取消";

    /// <summary>Message e-mails for one recipient and project are merged within this window.</summary>
    internal const int MessageSummaryDelayMinutes = 2;
    private const int MessageSummaryMaximumBodyBytes = 60_000;

    /// <summary>
    /// Queues a MESSAGE_CREATED summary for every eligible recipient on the other side. Like the
    /// FILE_UPLOADED summary, one PENDING row per (project, recipient) collects the messages posted
    /// within <see cref="MessageSummaryDelayMinutes"/> minutes; every entry keeps its own precise link.
    /// </summary>
    internal static async Task EnqueueMessageAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        ProjectRow project,
        ulong messageId,
        string content,
        CurrentUser actor,
        string baseUrl,
        AuditService audit,
        CancellationToken ct,
        IReadOnlyList<UserRow>? participants = null)
    {
        var recipients = await SelectRecipientsAsync(
            conn, tx, project, "MESSAGE_CREATED", OppositeSide(actor), ["project:view"], [], false, actor.Id,
            ct, audit, participants);
        if (recipients.Count == 0) return;

        var safeProjectName = SafeMailLine(project.Name, 100);
        var preview = SafeMailLine(content, 80);
        var suffix = content.EnumerateRunes().Count() > 80 ? "…" : string.Empty;
        // A company sender's employee number is internal data, and its recipients are the supplier side.
        var sender = actor.IsInternal ? string.Empty : $"留言人：账号 {SafeMailLine(actor.EmployeeNo, 64)}\n  ";
        var entry = $"- {sender}内容：{preview}{suffix}\n  {ProjectUrl(baseUrl, project.Id, "messages", messageId)}\n";
        var subject = $"[协作平台] 项目「{safeProjectName}」有新留言";
        var body = $"项目：{safeProjectName}\n以下留言请登录平台查看（本邮件由系统自动发送）：\n\n{entry}";
        await using var db = EfDb.Use(conn, tx);
        var createdAt = await DbClock.UtcNowAsync(db, ct, 3);
        var nextAttemptAt = createdAt.AddMinutes(MessageSummaryDelayMinutes);
        foreach (var recipient in recipients)
        {
            var dedupeKey = MessageSummaryDedupeKey(project.Id, recipient.UserId, recipient.ContactId);
            // Same window protocol as the file summary: only an untouched, delayed PENDING row keeps the
            // key; claimed, retried, sent or oversized rows release it so a new window starts.
            await db.Database.ExecuteSqlInterpolatedAsync($$"""
                UPDATE email_outbox
                SET dedupe_key=NULL
                WHERE dedupe_key={{dedupeKey}}
                  AND (status<>'PENDING' OR retry_count<>0 OR sent_at IS NOT NULL OR next_attempt_at IS NULL
                       OR OCTET_LENGTH(body)+OCTET_LENGTH({{entry}})>{{MessageSummaryMaximumBodyBytes}})
                """, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($$"""
                INSERT INTO email_outbox
                    (event_type,project_id,dedupe_key,recipient_user_id,recipient_email,
                     subject,body,status,retry_count,next_attempt_at,last_error,sent_at,created_at,copy_only)
                VALUES
                    ('MESSAGE_CREATED',{{project.Id}},{{dedupeKey}},{{recipient.UserId}},{{recipient.Email}},
                     {{subject}},{{body}},'PENDING',0,{{nextAttemptAt}},NULL,NULL,{{createdAt}},{{recipient.Cc}})
                ON DUPLICATE KEY UPDATE
                    copy_only=IF(status='PENDING' AND retry_count=0 AND sent_at IS NULL AND next_attempt_at IS NOT NULL,
                                 VALUES(copy_only),copy_only),
                    recipient_email=IF(status='PENDING' AND retry_count=0 AND sent_at IS NULL AND next_attempt_at IS NOT NULL,
                                       VALUES(recipient_email),recipient_email),
                    body=IF(status='PENDING' AND retry_count=0 AND sent_at IS NULL AND next_attempt_at IS NOT NULL,
                            CONCAT(body,{{entry}}),body)
                """, ct);
        }
    }

    internal static string MessageSummaryDedupeKey(ulong projectId, ulong recipientUserId, ulong? contactId = null) =>
        $"message-summary:{projectId}:{recipientUserId}" + (contactId is null ? string.Empty : $":c{contactId}");

    private static string SafeMailLine(string value, int maximumRunes) =>
        Yf.Api.Modules.Files.UploadService.SafeMailLine(value, maximumRunes);

    /// <summary>Tells the supplier side that the responsible user approved (completing the project) or returned its material.</summary>
    internal static Task EnqueueMaterialReviewAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        ProjectRow project,
        bool approved,
        string? reason,
        CurrentUser actor,
        string baseUrl,
        AuditService audit,
        CancellationToken ct)
    {
        var verb = approved ? "回传资料已确认 OK，项目已完成" : "回传资料已被退回";
        // The name and the free-text reason are user input: one line each, so neither can add header-like lines.
        var safeProjectName = SafeMailLine(project.Name, 100);
        var reasonLine = reason is null ? string.Empty : $"\n退回原因：{SafeMailLine(reason, 500)}";
        return EnqueueAsync(
            conn,
            tx,
            project,
            approved ? "PROJECT_MATERIAL_APPROVED" : "PROJECT_MATERIAL_RETURNED",
            "SUPPLIER",
            ["project:view"],
            [],
            false,
            actor.Id,
            $"[协作平台] 项目「{safeProjectName}」{verb}",
            $"项目：{safeProjectName}\n结果：{verb}{reasonLine}\n\n请登录平台查看：{ProjectUrl(baseUrl, project.Id, "activity")}\n\n（本邮件由系统自动发送）",
            ct,
            audit);
    }

    /// <summary>Tells the supplier side that the project was started, terminated, restarted or reopened.</summary>
    internal static Task EnqueueStatusChangeAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        ProjectRow project,
        string action,
        string? reason,
        CurrentUser actor,
        string baseUrl,
        AuditService audit,
        CancellationToken ct)
    {
        var (eventType, verb, hint) = action switch
        {
            "START" => ("PROJECT_STARTED", "已开始", "请查看项目资料并按要求回传。"),
            "TERMINATE" => ("PROJECT_TERMINATED", "已终止", "项目已停止协作，无需继续回传资料。"),
            "RESTART" => ("PROJECT_RESTARTED", "已重新开始", "请查看项目资料并按要求回传。"),
            "REOPEN" => ("PROJECT_REOPENED", "已重开", "负责人要求返工，请按重开原因补充回传资料。"),
            _ => throw new InvalidOperationException($"未知项目状态通知动作: {action}"),
        };
        var safeProjectName = SafeMailLine(project.Name, 100);
        var reasonLine = reason is null ? string.Empty : $"\n重开原因：{SafeMailLine(reason, 500)}";
        return EnqueueAsync(
            conn,
            tx,
            project,
            eventType,
            "SUPPLIER",
            ["project:view"],
            [],
            false,
            actor.Id,
            $"[协作平台] 项目「{safeProjectName}」{verb}",
            $"项目：{safeProjectName}\n状态：项目{verb}{reasonLine}\n{hint}\n\n请登录平台查看：{ProjectUrl(baseUrl, project.Id, "activity")}\n\n（本邮件由系统自动发送）",
            ct,
            audit);
    }

    /// <summary>
    /// Due-soon / overdue reminder for an in-progress project: the responsible user and the supplier side, each
    /// further gated by its own due switch in <see cref="EmailNotificationPolicy"/>.
    /// </summary>
    internal static Task EnqueueDueReminderAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        ProjectRow project,
        bool overdue,
        DateOnly dueDate,
        int days,
        string baseUrl,
        AuditService audit,
        CancellationToken ct)
    {
        var safeProjectName = SafeMailLine(project.Name, 100);
        var state = overdue ? $"已逾期 {days} 天" : days == 0 ? "今天到期" : $"将在 {days} 天后到期";
        var date = dueDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return EnqueueAsync(
            conn,
            tx,
            project,
            overdue ? EmailNotificationPolicy.ProjectOverdueEvent : EmailNotificationPolicy.ProjectDueSoonEvent,
            "SUPPLIER",
            ["project:view"],
            project.ResponsibleUserId is { } responsibleUserId ? [responsibleUserId] : [],
            true,
            null,
            $"[协作平台] 项目「{safeProjectName}」{state}",
            $"项目：{safeProjectName}\n需求完成时间：{date}\n状态：{state}\n\n请登录平台查看：{ProjectUrl(baseUrl, project.Id, "activity")}\n\n（本邮件由系统自动发送）",
            ct,
            audit);
    }

    internal static async Task<IReadOnlyList<UserRow>> ParticipantsAsync(
        MySqlConnection conn,
        MySqlTransaction? tx,
        ProjectRow project,
        CancellationToken ct)
    {
        await using var db = EfDb.Use(conn, tx);
        var permittedUsers = AccessService.UsersWithPermission(db, "project:view");
        // Drive from the project's primary-key row so users are looked up by id (owner) or by the
        // supplier index, instead of evaluating a correlated project check for every active user.
        var rows = await (
                from currentProject in db.Projects
                where currentProject.Id == project.Id
                from user in db.Users
                where user.Status == AccountStatuses.Active
                    && ((user.UserType == UserTypes.Internal && user.Id == currentProject.ResponsibleUserId)
                        || (user.UserType == UserTypes.Supplier
                            && user.SupplierId == currentProject.SupplierId
                            && db.Suppliers.Any(supplier =>
                                supplier.Id == currentProject.SupplierId && supplier.Status == AccountStatuses.Active)))
                    && permittedUsers.Contains(user.Id)
                select user)
            .OrderBy(user => user.Id)
            .Select(user => new UserRow
            {
                Id = user.Id,
                EmployeeNo = user.EmployeeNo,
                RealName = user.RealName,
                Email = user.Email,
                UserType = user.UserType,
                SupplierId = user.SupplierId,
                DepartmentId = user.DepartmentId,
                Status = user.Status,
            })
            .ToArrayAsync(ct);
        return rows;
    }

    private static async Task EnqueueAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        ProjectRow project,
        string eventType,
        string? targetSide,
        IReadOnlyCollection<string> requiredSidePermissions,
        IReadOnlyCollection<ulong> targetUsers,
        bool sideOrUsers,
        ulong? excludeUser,
        string subject,
        string body,
        CancellationToken ct,
        AuditService? audit = null)
    {
        var recipients = await SelectRecipientsAsync(conn, tx, project, eventType, targetSide,
            requiredSidePermissions, targetUsers, sideOrUsers, excludeUser, ct, audit);
        if (recipients.Count == 0) return;
        await using var db = EfDb.Use(conn, tx);
        var databaseNow = await DbClock.UtcNowAsync(db, ct, 3);
        db.EmailOutbox.AddRange(recipients.Select(recipient => new EmailOutbox
        {
            EventType = eventType,
            ProjectId = project.Id,
            RecipientUserId = recipient.UserId,
            RecipientEmail = recipient.Email,
            Subject = subject,
            Body = body,
            Status = MailStatuses.Pending,
            RetryCount = 0,
            CreatedAt = databaseNow,
            CopyOnly = recipient.Cc,
        }));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The recipients an event is queued for: current participants (optionally already loaded by the
    /// caller in the same transaction) plus explicit users, filtered by policy, side, side permissions
    /// (one bulk grant query) and e-mail presence (missing addresses are audited when an audit is given).
    /// </summary>
    private static async Task<IReadOnlyList<MailTarget>> SelectRecipientsAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        ProjectRow project,
        string eventType,
        string? targetSide,
        IReadOnlyCollection<string> requiredSidePermissions,
        IReadOnlyCollection<ulong> targetUsers,
        bool sideOrUsers,
        ulong? excludeUser,
        CancellationToken ct,
        AuditService? audit = null,
        IReadOnlyList<UserRow>? participants = null)
    {
        var policy = await EmailNotificationPolicy.LoadAsync(conn, tx, ct);
        if (!policy.Allows(eventType, null))
        {
            return [];
        }

        var recipients = (participants ?? await ParticipantsAsync(conn, tx, project, ct)).ToList();
        if (targetUsers.Count > 0)
        {
            var participantIds = recipients.Select(user => user.Id).ToHashSet();
            var targetUserIds = targetUsers.ToArray();
            await using var db = EfDb.Use(conn, tx);
            var explicitUsers = await db.Users
                .Where(user => Enumerable.Contains(targetUserIds, user.Id) && user.Status == AccountStatuses.Active)
                .OrderBy(user => user.Id)
                .Select(user => new UserRow
                {
                    Id = user.Id,
                    EmployeeNo = user.EmployeeNo,
                    RealName = user.RealName,
                    Email = user.Email,
                    UserType = user.UserType,
                    SupplierId = user.SupplierId,
                    DepartmentId = user.DepartmentId,
                    Status = user.Status,
                })
                .ToArrayAsync(ct);
            foreach (var explicitUser in explicitUsers)
            {
                if (!participantIds.Add(explicitUser.Id))
                {
                    continue;
                }
                if (await IsCurrentProjectRecipientAsync(conn, tx, project.Id, explicitUser.Id, ct))
                {
                    recipients.Add(explicitUser);
                }
            }
        }
        var candidates = new List<(UserRow Recipient, bool NeedsSidePermissions)>();
        foreach (var recipient in recipients)
        {
            if (excludeUser == recipient.Id)
            {
                continue;
            }

            if (!policy.Allows(eventType, recipient.UserType))
            {
                continue;
            }

            var sideMatch = targetSide is not null && recipient.UserType == SideUserType(targetSide);
            var userMatch = targetUsers.Contains(recipient.Id);
            if (sideOrUsers ? !sideMatch && !userMatch : targetSide is not null ? !sideMatch : !userMatch)
            {
                continue;
            }
            candidates.Add((recipient, sideMatch && !userMatch && requiredSidePermissions.Count > 0));
        }
        var sidePermitted = await UsersWithAllPermissionsAsync(conn, tx,
            candidates.Where(item => item.NeedsSidePermissions).Select(item => item.Recipient.Id).ToArray(),
            requiredSidePermissions, ct);

        var seenRecipients = new HashSet<ulong>();
        var selected = new List<MailTarget>();
        await using var contactsDb = EfDb.Use(conn, tx);
        var contacts = await ActiveContactEmailsAsync(contactsDb, project.SupplierId, ct);
        var robotOwners = (await RobotOwners.LoadAsync(contactsDb, [project.Id], ct)).GetValueOrDefault(project.Id) ?? [];
        var supplierAnchors = new List<UserRow>();
        foreach (var (recipient, needsSidePermissions) in candidates)
        {
            if (needsSidePermissions && !sidePermitted.Contains(recipient.Id))
            {
                continue;
            }
            if (recipient.UserType == UserTypes.Supplier)
            {
                supplierAnchors.Add(recipient);
                continue;
            }
            if (string.IsNullOrWhiteSpace(recipient.Email))
            {
                if (audit is null)
                {
                    continue;
                }
                await WriteMissingEmailAuditAsync(conn, tx, audit, eventType, recipient, ct);
                continue;
            }
            if (!seenRecipients.Add(recipient.Id))
            {
                continue;
            }
            selected.Add(new MailTarget(recipient.Id, recipient.Email, null));
        }
        selected.AddRange(ContactTargets(supplierAnchors.Select(user => user.Id), contacts, robotOwners));
        // Internal side: the project's responsible user is addressed, any other internal recipient is copied.
        if (selected.Any(target => target.ContactId is null && target.UserId == project.ResponsibleUserId))
            selected = selected.Select(target => target.ContactId is null && target.UserId != project.ResponsibleUserId
                ? target with { Cc = true } : target).ToList();
        return selected;
    }

    /// <summary>One queued mail: the account it is checked against and the address it goes to.</summary>
    /// <param name="Cc">Sent as a copy on the message its To recipients share, not as one of them.</param>
    internal sealed record MailTarget(ulong UserId, string Email, ulong? ContactId, bool Cc = false);

    /// <summary>Active contacts of a supplier, in display order; supplier mail goes to each of them.</summary>
    internal static Task<(ulong Id, string Email)[]> ActiveContactEmailsAsync(
        YfDbContext db, ulong supplierId, CancellationToken ct) =>
        db.SupplierContacts.AsNoTracking()
            .Where(contact => contact.SupplierId == supplierId && contact.Status == AccountStatuses.Active)
            .OrderBy(contact => contact.SortNo).ThenBy(contact => contact.Id)
            .Select(contact => new ValueTuple<ulong, string>(contact.Id, contact.Email))
            .ToArrayAsync(ct);

    /// <summary>
    /// Supplier mail goes only to active contact addresses; the shared login account is the project-access anchor,
    /// never the mail recipient. Each row is anchored to the lowest eligible supplier account so the sender still
    /// re-checks that account's project access and the contact's status before sending. With no active contact or
    /// eligible account, nothing is queued.
    /// </summary>
    internal static IEnumerable<MailTarget> ContactTargets(
        IEnumerable<ulong> eligibleSupplierAccountIds, IReadOnlyList<(ulong Id, string Email)> contacts,
        IReadOnlyCollection<ulong>? robotOwnerContactIds = null)
    {
        var anchor = eligibleSupplierAccountIds.Select(id => (ulong?)id).Min();
        if (anchor is null) yield break;
        // The project's Robot owners are who the mail is addressed to; the supplier's other contacts are copied.
        // With no active Robot owner among the contacts, everyone is addressed.
        var owners = robotOwnerContactIds is { Count: > 0 }
            ? contacts.Where(contact => robotOwnerContactIds.Contains(contact.Id)).Select(contact => contact.Id).ToHashSet()
            : [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, email) in contacts)
            if (seen.Add(email.Trim())) yield return new MailTarget(anchor.Value, email.Trim(), id, owners.Count > 0 && !owners.Contains(id));
    }

    internal static async Task<bool> IsCurrentProjectRecipientAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        ulong projectId,
        ulong recipientId,
        CancellationToken ct)
    {
        await using var db = EfDb.Use(conn, tx);
        // Mirrors what the recipient could see after signing in: an enabled account that is not waiting
        // for a forced password change and, for supplier accounts, an enabled supplier company.
        var recipient = await db.Users
            .Where(user => user.Id == recipientId
                && user.Status == AccountStatuses.Active
                && !user.MustChangePassword
                && (user.UserType != UserTypes.Supplier
                    || db.Suppliers.Any(supplier => supplier.Id == user.SupplierId && supplier.Status == AccountStatuses.Active)))
            .Select(user => new UserRow
            {
                Id = user.Id,
                EmployeeNo = user.EmployeeNo,
                UserType = user.UserType,
                SupplierId = user.SupplierId,
                Status = user.Status,
            })
            .SingleOrDefaultAsync(ct);
        if (recipient is null)
        {
            return false;
        }

        try
        {
            var access = await ProjectAccessService.RequireViewForValidatedActorAsync(
                conn,
                tx,
                new CurrentUser(recipient.Id, recipient.EmployeeNo, recipient.UserType, recipient.SupplierId),
                projectId,
                false,
                ct);
            // Internal accounts can open every project but are mailed only about the ones they are responsible for.
            return recipient.UserType != UserTypes.Internal || access.ResponsibleUserId == recipient.Id;
        }
        catch (ApiException)
        {
            return false;
        }
    }

    /// <summary>The subset of <paramref name="userIds"/> holding every permission, in one grant query.</summary>
    private static async Task<IReadOnlySet<ulong>> UsersWithAllPermissionsAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        IReadOnlyCollection<ulong> userIds,
        IReadOnlyCollection<string> permissions,
        CancellationToken ct)
    {
        if (userIds.Count == 0 || permissions.Count == 0) return new HashSet<ulong>(userIds);
        var ids = userIds.Distinct().ToArray();
        var codes = permissions.Distinct(StringComparer.Ordinal).ToArray();
        await using var db = EfDb.Use(conn, tx);
        var grants = await AccessService.EffectivePermissionGrants(db)
            .Where(grant => Enumerable.Contains(ids, grant.UserId) && Enumerable.Contains(codes, grant.Code))
            .Select(grant => new { grant.UserId, grant.Code })
            .Distinct()
            .ToArrayAsync(ct);
        return grants.GroupBy(grant => grant.UserId)
            .Where(group => codes.All(code => group.Any(grant => string.Equals(grant.Code, code, StringComparison.Ordinal))))
            .Select(group => group.Key)
            .ToHashSet();
    }

    private static string OppositeSide(CurrentUser actor) => actor.IsInternal ? "SUPPLIER" : "COMPANY";

    private static Task WriteMissingEmailAuditAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        AuditService audit,
        string eventType,
        UserRow recipient,
        CancellationToken ct) =>
        audit.WriteAsync(
            conn,
            tx,
            null,
            "EMAIL_SKIPPED_MISSING_EMAIL",
            "user",
            recipient.Id,
            new
            {
                eventType,
                reason = "RECIPIENT_EMAIL_MISSING",
                employeeNo = recipient.EmployeeNo,
                realName = recipient.RealName,
            },
            null,
            ct);

    private static string SideUserType(string side) => side == "SUPPLIER" ? UserTypes.Supplier : UserTypes.Internal;

    internal const string WithdrawnMailReason = "通知内容已被撤回或删除";

    /// <summary>
    /// Removes a withdrawn or deleted file or message from summary mail that is still waiting in its coalescing window
    /// (the same untouched-PENDING condition under which entries are appended), and cancels a summary left
    /// with no entry. Each entry carries the item's unique link on its own line; mail that was already
    /// claimed, retried or sent is left alone.
    /// </summary>
    internal static async Task RemovePendingSummaryEntryAsync(
        MySqlConnection conn, MySqlTransaction tx, string eventType, ulong projectId, string tab, ulong targetId,
        CancellationToken ct)
    {
        var marker = $"/projects/{projectId}?tab={tab}&target={targetId}\n";
        await using var db = EfDb.Use(conn, tx);
        var rows = await db.EmailOutbox.FromSqlInterpolated($"""
            SELECT * FROM email_outbox
            WHERE event_type={eventType} AND project_id={projectId}
              AND status='PENDING' AND retry_count=0 AND sent_at IS NULL AND next_attempt_at IS NOT NULL
              AND LOCATE({marker}, body) > 0
            FOR UPDATE
            """).ToListAsync(ct);
        foreach (var row in rows)
        {
            if (RemoveSummaryEntry(row.Body, marker) is not { } body) continue;
            row.Body = body;
            if (body.Contains("\n- ", StringComparison.Ordinal)) continue;
            row.Status = MailStatuses.Cancelled;
            row.DedupeKey = null;
            row.NextAttemptAt = null;
            row.LastError = WithdrawnMailReason;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The body without the entry whose link line ends with <paramref name="marker"/>, or null when it is absent.
    /// Entries start with "- " on a new line (mail lines never contain line breaks), so an entry runs from its
    /// line start to the next entry or the end of the body.
    /// </summary>
    internal static string? RemoveSummaryEntry(string body, string marker)
    {
        var at = body.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var start = body.LastIndexOf("\n- ", at, StringComparison.Ordinal);
        if (start < 0) return null;
        var next = body.IndexOf("\n- ", at, StringComparison.Ordinal);
        var end = next < 0 ? body.Length : next + 1;
        return body.Remove(start + 1, end - start - 1);
    }

    private static string ProjectUrl(string baseUrl, ulong projectId, string tab, ulong? targetId = null) =>
        $"{baseUrl.TrimEnd('/')}/projects/{projectId}?tab={tab}" + (targetId is null ? string.Empty : $"&target={targetId.Value}");

}
