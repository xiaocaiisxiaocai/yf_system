using Microsoft.EntityFrameworkCore;
using System.Text.Json.Serialization;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Data;
using Yf.Api.Modules.Oem.Identity;
using Yf.Api.Modules.Oem.Notifications;
using Yf.Api.Modules.Oem.Transfers;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Modules.Oem.Admin;

public sealed record OemCompanyUpsert(string Name, string? Remark, string? ExpectedVersion = null);
public sealed record OemElectricalHandoffSwitchRequest(bool Allow);
public sealed record OemStatusRequest(string Status);
/// <summary>Every vendor id, in the new order; the list must match the current vendors exactly.</summary>
public sealed record OemCompanyOrderRequest(ulong[]? Ids);
public sealed record OemCompanyOrderItemResponse(ulong Id, string Name, string Status);
public sealed record OemAccountCreate(
    [property: JsonRequired] string EmployeeNo,
    [property: JsonRequired] string Password);
public sealed record OemCompanyContactUpsert(
    [property: JsonRequired] string Name,
    string? Email,
    int? SortNo = null,
    bool? OutsourceRecipient = null,
    string? ExpectedEmail = null,
    bool? TransferRecipient = null,
    string? ExpectedVersion = null);
public sealed record OemCompanyContactDelete([property: JsonRequired] string ExpectedEmail);
public sealed record OemAccountImportRow(
    int RowNumber,
    [property: JsonRequired] string CompanyName,
    [property: JsonRequired] string EmployeeNo,
    [property: JsonRequired] string InitialPassword);
public sealed record OemAccountImportRequest([property: JsonRequired] OemAccountImportRow[] Rows);
public sealed record OemCompanyContactImportRow(
    int RowNumber,
    [property: JsonRequired] string CompanyName,
    [property: JsonRequired] string Name,
    string? Email,
    int? SortNo = null);
public sealed record OemCompanyContactImportRequest([property: JsonRequired] OemCompanyContactImportRow[] Rows);
public sealed record OemPasswordReset(string NewPassword);
public sealed record OemCompanyImportRow(
    int RowNumber,
    [property: JsonRequired] string Name,
    string? Remark);
public sealed record OemCompanyImportRequest([property: JsonRequired] OemCompanyImportRow[] Rows);
public sealed record OemImportRowResult(int RowNumber, string Key, string Status, string? Message);
public sealed record OemImportResponse(int Created, int Skipped, int Failed, IReadOnlyList<OemImportRowResult> Rows);

/// <summary>
/// Management of OEM vendors and their login accounts. Only internal staff with the
/// matching `oem:*` permission reach this service; disabling a vendor or an account,
/// or resetting a password, revokes the affected OEM sessions in the same transaction.
/// Empty vendors and accounts may be physically deleted; records with business or
/// historical references must be disabled so their identity remains explainable.
/// An active vendor with transfer history keeps at least one active account, and a vendor cannot be
/// disabled while transfers in either direction are still in flight.
/// </summary>
/// <summary>Removes a person from (or restores them to) a notification list.</summary>
public sealed record OemRecipientRemovalRequest(bool Removed);

/// <summary>People to put back on the notification list (re-import).</summary>
public sealed record OemRecipientRestoreRequest(ulong[]? UserIds);

public sealed partial class OemDirectoryService(IDbContextFactory<YfDbContext> dbFactory, OemAuditWriter audit)
{
    internal const int MaximumCompanyImportRows = 500;
    internal const int MaximumAccountImportRows = 100;
    internal const int MaximumContactsPerCompany = 100;

    /// <summary>Recheck the actor and accept any one of the given permissions (read-only code or the managing code).</summary>
    private static async Task RequireAnyAsync(
        OemUnitOfWork uow, OemActor actor, CancellationToken ct, params string[] permissions)
    {
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        if (current is not InternalOemActor) throw ApiException.Forbidden("仅公司内部账号可以执行该操作");
        foreach (var permission in permissions)
            if (await OemAuthorizer.HasAsync(uow, current, permission, ct)) return;
        throw ApiException.Forbidden();
    }

    // Resolve management and action permissions together, including personal overrides.
    private static async Task<InternalOemActor> RequireDirectoryActionAsync(
        OemUnitOfWork uow, OemActor actor, string manage, string? action, CancellationToken ct)
    {
        if (await OemAuthorizer.RecheckAsync(uow, actor, ct) is not InternalOemActor current)
            throw ApiException.Forbidden("仅公司内部账号可以执行该操作");
        var codes = await OemAuthorizer.InternalPermissionsAsync(uow, current.Id, ct);
        if (!codes.Contains(manage) || (action is not null && !codes.Contains(action))) throw ApiException.Forbidden();
        return current;
    }

    public async Task<OemPageResponse<OemCompanyListItemResponse>> ListCompaniesAsync(OemActor actor, ulong page, uint size, ulong offset, string? keyword, string? status, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        // Account managers need the vendor list to reach the accounts they manage.
        if (actor is not InternalOemActor) throw ApiException.Forbidden("仅公司内部账号可以执行该操作");
        var current = (InternalOemActor)await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var codes = await OemAuthorizer.InternalPermissionsAsync(uow, current.User.Id, ct);
        if (!codes.Contains(OemPermissions.CompanyManage) && !codes.Contains(OemPermissions.AccountManage)
            && !codes.Contains(OemPermissions.ContactManage) && !codes.Contains(OemPermissions.DirectoryView))
            throw ApiException.Forbidden();
        var query = FilterCompanies(uow, keyword, status);
        var total = (ulong)await query.LongCountAsync(ct);
        var rows = await query.OrderBy(company => company.SortNo).ThenBy(company => company.Id).Page(offset, size)
            .Select(company => new OemCompanyListItemResponse(
                company.Id, company.Name, company.Remark,
                company.Status, company.CreatedAt, company.UpdatedAt,
                uow.Db.OemAccounts.LongCount(account => account.OemCompanyId == company.Id),
                uow.Db.OemAccounts.LongCount(account => account.OemCompanyId == company.Id && account.Status == OemStatus.Active),
                uow.Db.OemCompanyContacts.LongCount(contact => contact.OemCompanyId == company.Id),
                company.AllowElectricalHandoff,
                EditVersion.Of(company.Name, company.Remark),
                null,
                null))
            .ToArrayAsync(ct);
        // Account names follow the account-list rule; contact-only managers keep seeing counts only.
        if (rows.Length > 0 && (codes.Contains(OemPermissions.DirectoryView) || codes.Contains(OemPermissions.AccountManage)))
        {
            var ids = rows.Select(row => row.Id).ToArray();
            var accounts = await uow.Db.OemAccounts.AsNoTracking().Where(account => ids.Contains(account.OemCompanyId))
                .OrderBy(account => account.Id).Select(account => new { account.OemCompanyId, account.EmployeeNo })
                .ToArrayAsync(ct);
            var names = accounts.GroupBy(account => account.OemCompanyId)
                .ToDictionary(group => group.Key, group => group.Select(account => account.EmployeeNo).ToArray());
            rows = rows.Select(row => row with { AccountNames = names.GetValueOrDefault(row.Id, []) }).ToArray();
        }
        if (rows.Length > 0 && codes.Contains(OutsourcePermissions.Settings) && codes.Contains(OutsourcePermissions.RecipientSettings))
        {
            var scope = await OutsourceVendorScope.LoadAsync(uow.Db, current.Id, ct);
            var ids = rows.Where(row => scope.All || scope.VendorIds.Contains(row.Id)).Select(row => row.Id).ToArray();
            if (ids.Length > 0)
            {
                var recipients = (await uow.Db.OemCompanyContacts.AsNoTracking()
                    .Where(contact => ids.Contains(contact.OemCompanyId) && contact.OutsourceRecipient
                        && contact.Email != null && contact.Email.Trim() != "")
                    .Select(contact => contact.OemCompanyId).Distinct().ToArrayAsync(ct)).ToHashSet();
                rows = rows.Select(row => ids.Contains(row.Id) ? row with { HasOutsourceRecipients = recipients.Contains(row.Id) } : row).ToArray();
            }
        }
        return new OemPageResponse<OemCompanyListItemResponse>(rows, total, page, size);
    }

    /// <summary>Active vendors for choosing a transfer target; available to anyone who may create or view internal transfers.</summary>
    public async Task<IReadOnlyList<OemCompanyOptionResponse>> CompanyOptionsAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        if (!await OemAuthorizer.HasAsync(uow, current, OemPermissions.TransferCreate, ct)
            && !await OemAuthorizer.HasAsync(uow, current, OemPermissions.TransferView, ct)
            && !await OemAuthorizer.HasAsync(uow, current, OemPermissions.DirectoryView, ct))
            throw ApiException.Forbidden();
        var companies = await uow.Db.OemCompanies.AsNoTracking().Where(company => company.Status == OemStatus.Active)
            .OrderBy(company => company.SortNo).ThenBy(company => company.Id).Select(company => new
            {
                company.Id, company.Name,
                CanReceive = uow.Db.OemAccounts.Any(account => account.OemCompanyId == company.Id && account.Status == OemStatus.Active),
            }).ToArrayAsync(ct);
        return companies.Select(company => new OemCompanyOptionResponse(company.Id, company.Name, company.CanReceive,
            company.CanReceive ? null : OemRecipientPolicy.MissingAccountMessage)).ToArray();
    }

    public async Task<OemCompanyResponse> CompanyDetailAsync(OemActor actor, ulong id, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        await RequireAnyAsync(uow, actor, ct, OemPermissions.DirectoryView, OemPermissions.CompanyManage);
        var company = await uow.Db.OemCompanies.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct) ?? throw ApiException.NotFound();
        return CompanyJson(company);
    }

    public async Task<OemCompanyResponse> CreateCompanyAsync(OemActor actor, OemCompanyUpsert request, CancellationToken ct, bool importing = false)
    {
        var input = ValidateCompany(request);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.CompanyManage, importing ? OemPermissions.CompanyImport : null, ct);
        if (await uow.Db.OemCompanies.AnyAsync(company => company.Name == input.Name, ct)) throw ApiException.Conflict("厂商名称已存在");
        var company = new OemCompany
        {
            Name = input.Name,
            // The management lock serialises creates, so max + 1 cannot collide.
            SortNo = (await uow.Db.OemCompanies.MaxAsync(item => (int?)item.SortNo, ct) ?? 0) + 1,
            Remark = input.Remark, Status = OemStatus.Active, CreatedBy = current.User.Id, CreatedAt = uow.Now, UpdatedAt = uow.Now,
        };
        uow.Db.OemCompanies.Add(company);
        await uow.Db.SaveChangesAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_COMPANY_CREATE", "oem_company", company.Id, new { targetName = company.Name }, ct);
        var codes = await OemAuthorizer.InternalPermissionsAsync(uow, current.Id, ct);
        bool? hasRecipients = null;
        if (codes.Contains(OutsourcePermissions.Settings) && codes.Contains(OutsourcePermissions.RecipientSettings))
        {
            var scope = await OutsourceVendorScope.LoadAsync(uow.Db, current.Id, ct);
            if (scope.All || scope.VendorIds.Contains(company.Id)) hasRecipients = false;
        }
        await uow.CommitAsync(ct);
        return CompanyJson(company) with { HasOutsourceRecipients = hasRecipients };
    }

    public async Task<OemImportResponse> ImportCompaniesAsync(OemActor actor, OemCompanyImportRequest request, CancellationToken ct)
    {
        if (request.Rows is null || request.Rows.Length is < 1 or > MaximumCompanyImportRows
            || request.Rows.Any(row => row is null))
            throw ApiException.BadRequest($"导入行数需为 1–{MaximumCompanyImportRows} 行");

        // Verify authority before exposing duplicate names in the preview/commit response.
        await using (var read = await OemUnitOfWork.ReadAsync(dbFactory, ct))
            await RequireDirectoryActionAsync(read, actor, OemPermissions.CompanyManage, OemPermissions.CompanyImport, ct);

        var normalized = new OemCompanyUpsert[request.Rows.Length];
        var validationErrors = new string?[request.Rows.Length];
        for (var index = 0; index < request.Rows.Length; index++)
        {
            try
            {
                var row = request.Rows[index] ?? throw ApiException.BadRequest("厂商名称不能为空");
                normalized[index] = ValidateCompany(new OemCompanyUpsert(
                    row.Name, row.Remark));
            }
            catch (ApiException error) when (error.Status == 400)
            {
                validationErrors[index] = error.Message;
                normalized[index] = new OemCompanyUpsert("", null);
            }
        }

        var duplicatesInFile = normalized.Select(item => item.Name.Trim().ToUpperInvariant()).ToArray()
            .Select((key, index) => (key, index)).Where(item => item.key.Length > 0)
            .GroupBy(item => item.key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).SelectMany(group => group.Select(item => item.index)).ToHashSet();

        string[] existingNames;
        await using (var read = await OemUnitOfWork.ReadAsync(dbFactory, ct))
        {
            await RequireDirectoryActionAsync(read, actor, OemPermissions.CompanyManage, OemPermissions.CompanyImport, ct);
            var names = normalized.Select(item => item.Name).Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            existingNames = names.Length == 0 ? []
                : await read.Db.OemCompanies.AsNoTracking().Where(company => Enumerable.Contains(names, company.Name))
                    .Select(company => company.Name).ToArrayAsync(ct);
        }
        var existing = existingNames.Select(name => name.Trim().ToUpperInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = new List<OemImportRowResult>(request.Rows.Length);
        for (var index = 0; index < request.Rows.Length; index++)
        {
            var row = request.Rows[index];
            var rowNumber = row.RowNumber is >= 2 and <= 500_001 ? row.RowNumber : index + 2;
            var name = normalized[index].Name;
            if (validationErrors[index] is { } validationError)
            {
                results.Add(new(rowNumber, row.Name ?? "", "FAILED", validationError));
                continue;
            }
            if (duplicatesInFile.Contains(index))
            {
                results.Add(new(rowNumber, name, "SKIPPED", "文件内厂商名称重复，本重复组未导入"));
                continue;
            }
            if (existing.Contains(name.Trim().ToUpperInvariant()))
            {
                results.Add(new(rowNumber, name, "SKIPPED", "厂商名称已存在，未覆盖现有资料"));
                continue;
            }
            try
            {
                await CreateCompanyAsync(actor, normalized[index], ct, importing: true);
                results.Add(new(rowNumber, name, "CREATED", null));
            }
            catch (ApiException error) when (error.Status is 400 or 409)
            {
                var status = error.Status == 409 && error.Message == "厂商名称已存在" ? "SKIPPED" : "FAILED";
                results.Add(new(rowNumber, name, status, error.Message));
            }
            catch (ApiException error) when (error.Status == 403)
            {
                results.Add(new(rowNumber, name, "FAILED", "权限已变化，批次已停止"));
                for (var remaining = index + 1; remaining < request.Rows.Length; remaining++)
                {
                    var pending = request.Rows[remaining];
                    results.Add(new(pending.RowNumber is >= 2 and <= 500_001 ? pending.RowNumber : remaining + 2,
                        pending.Name ?? "", "FAILED", "未执行"));
                }
                break;
            }
        }

        return new(
            results.Count(row => row.Status == "CREATED"),
            results.Count(row => row.Status == "SKIPPED"),
            results.Count(row => row.Status == "FAILED"),
            results);
    }

    public async Task<OemCompanyResponse> UpdateCompanyAsync(OemActor actor, ulong id, OemCompanyUpsert request, CancellationToken ct)
    {
        var input = ValidateCompany(request);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.CompanyManage, ct);
        var company = await LockCompanyAsync(uow, id, ct);
        EditVersion.Check(request.ExpectedVersion, EditVersion.Of(company.Name, company.Remark));
        if (await uow.Db.OemCompanies.AnyAsync(item => item.Name == input.Name && item.Id != id, ct)) throw ApiException.Conflict("厂商名称已存在");
        var changes = AuditChange.OnlyChanged(
            new AuditChange("name", "厂商名称", company.Name, input.Name),
            new AuditChange("remark", "备注", company.Remark, input.Remark));
        company.Name = input.Name;
        company.Remark = input.Remark;
        company.UpdatedAt = uow.Now;
        await uow.Db.SaveChangesAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_COMPANY_UPDATE", "oem_company", id, new { targetName = company.Name, changes }, ct);
        await uow.CommitAsync(ct);
        return CompanyJson(company);
    }

    /// <summary>Turns 转迅得电控 on or off for one outsourcing vendor; only an active vendor can be switched on (switching off is always allowed).</summary>
    /// <summary>All vendors (any status) in list order, for the reorder dialog.</summary>
    public async Task<IReadOnlyList<OemCompanyOrderItemResponse>> CompanyOrderAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.CompanyManage, ct);
        return await OrderedCompaniesAsync(uow, ct);
    }

    public async Task<IReadOnlyList<OemCompanyOrderItemResponse>> ReorderCompaniesAsync(OemActor actor, OemCompanyOrderRequest request, CancellationToken ct)
    {
        var ids = request.Ids ?? throw ApiException.BadRequest("缺少厂商顺序");
        if (ids.Distinct().Count() != ids.Length) throw ApiException.BadRequest("厂商顺序中有重复的厂商");
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.CompanyManage, ct);
        var companies = await uow.Db.OemCompanies.ToDictionaryAsync(company => company.Id, ct);
        if (companies.Count != ids.Length || ids.Any(id => !companies.ContainsKey(id)))
            throw ApiException.VersionConflict("厂商列表已变化，请刷新后重新排序");
        var before = companies.Values.OrderBy(company => company.SortNo).ThenBy(company => company.Id).Select(company => company.Name).ToArray();
        var changed = false;
        for (var index = 0; index < ids.Length; index++)
        {
            var company = companies[ids[index]];
            if (company.SortNo == index + 1) continue;
            company.SortNo = index + 1;
            changed = true;
        }
        if (changed)
        {
            await uow.Db.SaveChangesAsync(ct);
            await audit.WriteAsync(uow, current, "OEM_COMPANY_REORDER", "oem_company", null,
                new
                {
                    changes = new[] { new AuditChange("order", "厂商顺序", string.Join("、", before),
                        string.Join("、", ids.Select(id => companies[id].Name))) },
                }, ct);
        }
        var result = await OrderedCompaniesAsync(uow, ct);
        await uow.CommitAsync(ct);
        return result;
    }

    private static async Task<IReadOnlyList<OemCompanyOrderItemResponse>> OrderedCompaniesAsync(OemUnitOfWork uow, CancellationToken ct) =>
        await uow.Db.OemCompanies.AsNoTracking().OrderBy(company => company.SortNo).ThenBy(company => company.Id)
            .Select(company => new OemCompanyOrderItemResponse(company.Id, company.Name, company.Status)).ToArrayAsync(ct);

    public async Task<OemCompanyResponse> SetCompanyElectricalHandoffAsync(OemActor actor, ulong id, bool allow, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.CompanyManage, ct);
        var company = await LockCompanyAsync(uow, id, ct);
        if (allow && company.Status != OemStatus.Active) throw ApiException.BadRequest("只有启用的厂商才能开启转迅得电控");
        if (company.AllowElectricalHandoff != allow)
        {
            var previous = company.AllowElectricalHandoff;
            company.AllowElectricalHandoff = allow;
            company.UpdatedAt = uow.Now;
            await uow.Db.SaveChangesAsync(ct);
            await audit.WriteAsync(uow, current, "OEM_COMPANY_UPDATE", "oem_company", id, new
            {
                targetName = company.Name,
                changes = AuditChange.OnlyChanged(new AuditChange("allowElectricalHandoff", "转迅得电控",
                    previous ? "开启" : "关闭", allow ? "开启" : "关闭")),
            }, ct);
        }
        await uow.CommitAsync(ct);
        return CompanyJson(company);
    }

    public async Task<OemCompanyResponse> SetCompanyStatusAsync(OemActor actor, ulong id, string status, CancellationToken ct)
    {
        var target = OemStatus.Normalize(status);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.CompanyManage, ct);
        var company = await LockCompanyAsync(uow, id, ct);
        if (company.Status != target && target == OemStatus.Disabled)
        {
            // Senders create and seal transfers under the business gate, which this management
            // transaction holds exclusively, so the count cannot change before commit.
            var inFlight = await uow.Db.OemTransfers.LongCountAsync(transfer => transfer.OemCompanyId == id
                && transfer.LifecycleStatus == TransferLifecycle.Sealed, ct);
            if (inFlight > 0)
                throw ApiException.Conflict($"该厂商仍有 {inFlight} 个进行中的传递单（已发送、尚未发布或关闭），请先终止或等待其完成后再停用厂商");
        }
        if (company.Status != target)
        {
            var previous = company.Status;
            company.Status = target;
            // A disabled vendor cannot keep the switch on; it has to be turned on again after re-enabling.
            if (target == OemStatus.Disabled) company.AllowElectricalHandoff = false;
            company.UpdatedAt = uow.Now;
            await uow.Db.SaveChangesAsync(ct);
            var revoked = 0;
            if (target == OemStatus.Disabled)
                revoked = await OemAuthService.RevokeCompanyAsync(uow.Db, id, RefreshRevokeReasons.Admin, ct);
            await audit.WriteAsync(uow, current, "OEM_COMPANY_STATUS", "oem_company", id, new
            {
                targetName = company.Name, revokedSessions = revoked,
                changes = AuditChange.OnlyChanged(new AuditChange("status", "状态", previous, target)),
            }, ct);
        }
        await uow.CommitAsync(ct);
        return CompanyJson(company);
    }

    public async Task DeleteCompanyAsync(OemActor actor, ulong id, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.CompanyManage, ct);
        await OemAuthorizer.RequireAsync(uow, current, OemPermissions.CompanyDelete, ct);
        var company = await LockCompanyAsync(uow, id, ct);
        var accountCount = await uow.Db.OemAccounts.LongCountAsync(account => account.OemCompanyId == id, ct);
        if (accountCount > 0)
            throw ApiException.BadRequest($"该厂商仍有 {accountCount} 个关联账号，请先逐个删除账号；如需保留账号请停用厂商");
        if (await RetainedTransferReasonAsync(uow.Db, id, ct) is { } reason)
            throw ApiException.BadRequest($"{reason}请停用厂商以保留记录。");
        if (await uow.Db.AnnouncementCompanies.AnyAsync(c => c.CompanyId == id, ct))
            throw ApiException.BadRequest("该厂商已被公告接收范围引用，请停用厂商以保留历史。");
        // The outsourcing list uses these companies as its vendors.
        if (await uow.Db.OutsourceItems.AnyAsync(item => item.VendorId == id || item.NotifiedVendorId == id, ct)
            || await uow.Db.OutsourceTypeVendors.AnyAsync(mapping => mapping.VendorId == id, ct)
            || await uow.Db.OutsourceMails.AnyAsync(mail => mail.VendorId == id, ct))
            throw ApiException.BadRequest("该厂商已用于外协清单（外协记录、外发类型或发送记录），请停用厂商以保留记录。");
        if (await uow.Db.OutsourceVendorContactRows.AnyAsync(row => row.VendorId == id, ct)
            || await uow.Db.OutsourceVendorContactSheets.AnyAsync(sheet => sheet.VendorId == id, ct))
            throw ApiException.BadRequest("该厂商已用于对接联络表，请停用厂商以保留记录。");
        var removedEmptyDrafts = await DirectoryTransfers(uow.Db, id, emptyDrafts: true).ExecuteDeleteAsync(ct);
        var removedContacts = await uow.Db.OemCompanyContacts.Where(contact => contact.OemCompanyId == id).ExecuteDeleteAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_COMPANY_DELETE", "oem_company", id,
            new { targetName = company.Name, removedContacts, removedEmptyDrafts, changes = Array.Empty<AuditChange>() }, ct);
        await uow.Db.OemCompanies.Where(item => item.Id == id).ExecuteDeleteAsync(ct);
        await uow.CommitAsync(ct);
    }

    public async Task<OemCompanyContactResponse[]> ListCompanyContactsAsync(OemActor actor, ulong companyId, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        // Contact e-mail addresses stay an administration read: `oem:directory_view` covers the company and its
        // accounts only, so a read-only role can never harvest vendor notification addresses.
        await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.ContactManage, ct);
        if (!await uow.Db.OemCompanies.AnyAsync(company => company.Id == companyId, ct)) throw ApiException.NotFound();
        return await uow.Db.OemCompanyContacts.AsNoTracking()
            .Where(contact => contact.OemCompanyId == companyId)
            .OrderBy(contact => contact.SortNo).ThenBy(contact => contact.Id)
            .Select(contact => ContactJson(contact)).ToArrayAsync(ct);
    }

    public async Task<OemCompanyContactResponse> CreateCompanyContactAsync(
        OemActor actor, ulong companyId, OemCompanyContactUpsert request, CancellationToken ct, bool importing = false)
    {
        var input = ValidateCompanyContact(request);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.ContactManage, importing ? OemPermissions.ContactImport : null, ct);
        var company = await LockCompanyAsync(uow, companyId, ct);
        if (company.Status != OemStatus.Active) throw ApiException.BadRequest("厂商已被停用，不能新增联络人");
        var outsourceRecipient = request.OutsourceRecipient == true;
        if (outsourceRecipient) await RequireOutsourceRecipientAsync(uow, current, companyId, ct);
        if (await uow.Db.OemCompanyContacts.LongCountAsync(contact => contact.OemCompanyId == companyId, ct) >= MaximumContactsPerCompany)
            throw ApiException.BadRequest($"每个厂商最多维护 {MaximumContactsPerCompany} 位联络人");
        if (await uow.Db.OemCompanyContacts.AnyAsync(contact => contact.OemCompanyId == companyId && contact.Name == input.Name, ct))
            throw ApiException.Conflict("该厂商下已有同名联络人");
        var contact = new OemCompanyContact
        {
            OemCompanyId = companyId, Name = input.Name, Email = input.Email,
            SortNo = input.SortNo, Status = OemStatus.Active, CreatedBy = current.User.Id,
            CreatedAt = uow.Now, UpdatedAt = uow.Now, OutsourceRecipient = outsourceRecipient,
            TransferRecipient = request.TransferRecipient ?? true,
        };
        uow.Db.OemCompanyContacts.Add(contact);
        await uow.Db.SaveChangesAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_COMPANY_CONTACT_CREATE", "oem_company_contact", contact.Id,
            new { companyId, companyName = company.Name, contact.Name, contact.Email, contact.OutsourceRecipient, contact.TransferRecipient }, ct);
        await uow.CommitAsync(ct);
        return ContactJson(contact);
    }

    public async Task<OemCompanyContactResponse> UpdateCompanyContactAsync(
        OemActor actor, ulong id, OemCompanyContactUpsert request, CancellationToken ct)
    {
        var input = ValidateCompanyContact(request);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.ContactManage, ct);
        var contact = await OemLocks.ForUpdate<OemCompanyContact>(uow.Db, id).SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound();
        EditVersion.Check(request.ExpectedVersion, VersionOf(contact));
        var previousOutsourceRecipient = contact.OutsourceRecipient;
        var previousTransferRecipient = contact.TransferRecipient;
        var outsourceRecipient = request.OutsourceRecipient ?? previousOutsourceRecipient;
        if (outsourceRecipient != previousOutsourceRecipient ||
            (previousOutsourceRecipient && !string.Equals(contact.Email, input.Email, StringComparison.OrdinalIgnoreCase)))
            await RequireOutsourceRecipientAsync(uow, current, contact.OemCompanyId, ct);
        if (request.ExpectedEmail is not null)
            RequireExpectedEmail(contact, request.ExpectedEmail);
        if (await uow.Db.OemCompanyContacts.AnyAsync(item => item.OemCompanyId == contact.OemCompanyId && item.Id != id && item.Name == input.Name, ct))
            throw ApiException.Conflict("该厂商下已有同名联络人");
        contact.Name = input.Name;
        contact.Email = input.Email;
        contact.OutsourceRecipient = outsourceRecipient;
        contact.TransferRecipient = request.TransferRecipient ?? previousTransferRecipient;
        contact.SortNo = input.SortNo;
        contact.UpdatedAt = uow.Now;
        await uow.Db.SaveChangesAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_COMPANY_CONTACT_UPDATE", "oem_company_contact", id,
            new { contact.Name, contact.Email, previousOutsourceRecipient, contact.OutsourceRecipient, previousTransferRecipient, contact.TransferRecipient }, ct);
        await uow.CommitAsync(ct);
        return ContactJson(contact);
    }

    private static void RequireExpectedEmail(OemCompanyContact contact, string? expectedEmail)
    {
        if (expectedEmail is null) throw ApiException.BadRequest("请提供联络人原邮箱");
        if (!string.Equals(contact.Email?.Trim() ?? "", expectedEmail.Trim(), StringComparison.OrdinalIgnoreCase))
            throw ApiException.Conflict("联络人邮箱已变更，请刷新后重试");
    }

    private static async Task RequireOutsourceRecipientAsync(OemUnitOfWork uow, InternalOemActor actor, ulong companyId, CancellationToken ct)
    {
        var codes = await OemAuthorizer.InternalPermissionsAsync(uow, actor.Id, ct);
        if (!codes.Contains(OutsourcePermissions.Settings) || !codes.Contains(OutsourcePermissions.RecipientSettings))
            throw ApiException.Forbidden();
        (await OutsourceVendorScope.LoadAsync(uow.Db, actor.Id, ct)).Require(companyId);
    }

    public async Task DeleteCompanyContactAsync(OemActor actor, ulong id, OemCompanyContactDelete request, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.ContactManage, ct);
        var contact = await OemLocks.ForUpdate<OemCompanyContact>(uow.Db, id).SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound();
        RequireExpectedEmail(contact, request.ExpectedEmail);
        if (contact.OutsourceRecipient)
            await RequireOutsourceRecipientAsync(uow, current, contact.OemCompanyId, ct);
        uow.Db.OemCompanyContacts.Remove(contact);
        await uow.Db.SaveChangesAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_COMPANY_CONTACT_DELETE", "oem_company_contact", id,
            new { companyId = contact.OemCompanyId, contact.Name, contact.Email, contact.OutsourceRecipient }, ct);
        await uow.CommitAsync(ct);
    }

    public async Task<OemCompanyContactResponse> SetCompanyContactStatusAsync(OemActor actor, ulong id, string status, CancellationToken ct)
    {
        var target = OemStatus.Normalize(status);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.ContactManage, ct);
        var contact = await OemLocks.ForUpdate<OemCompanyContact>(uow.Db, id).SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound();
        contact.Status = target;
        contact.UpdatedAt = uow.Now;
        await uow.Db.SaveChangesAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_COMPANY_CONTACT_STATUS", "oem_company_contact", id, new { contact.Name, status = target }, ct);
        await uow.CommitAsync(ct);
        return ContactJson(contact);
    }

    public async Task<OemImportResponse> ImportCompanyContactsAsync(
        OemActor actor, ulong companyId, OemCompanyContactImportRequest request, CancellationToken ct)
    {
        if (request.Rows is null || request.Rows.Length is < 1 or > MaximumContactsPerCompany || request.Rows.Any(row => row is null))
            throw ApiException.BadRequest($"导入行数需为 1–{MaximumContactsPerCompany} 行");

        string companyName;
        HashSet<string> existing;
        await using (var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct))
        {
            await RequireDirectoryActionAsync(uow, actor, OemPermissions.ContactManage, OemPermissions.ContactImport, ct);
            companyName = await uow.Db.OemCompanies.AsNoTracking().Where(company => company.Id == companyId)
                .Select(company => company.Name).SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound();
            existing = (await uow.Db.OemCompanyContacts.AsNoTracking().Where(contact => contact.OemCompanyId == companyId)
                .Select(contact => contact.Name).ToArrayAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var repeated = request.Rows.Select(row => row.Name?.Trim() ?? "").Select((name, index) => (name, index))
            .Where(item => item.name.Length > 0).GroupBy(item => item.name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).SelectMany(group => group.Select(item => item.index)).ToHashSet();
        var results = new List<OemImportRowResult>(request.Rows.Length);
        for (var index = 0; index < request.Rows.Length; index++)
        {
            var row = request.Rows[index];
            var rowNumber = row.RowNumber is >= 2 and <= 101 ? row.RowNumber : index + 2;
            var name = row.Name?.Trim() ?? "";
            if (!string.Equals(row.CompanyName?.Trim(), companyName, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new(rowNumber, name, "FAILED", "厂商名称与当前联络人抽屉不匹配"));
                continue;
            }
            if (repeated.Contains(index))
            {
                results.Add(new(rowNumber, name, "SKIPPED", "文件内联络人姓名重复，本重复组未导入"));
                continue;
            }
            if (existing.Contains(name))
            {
                results.Add(new(rowNumber, name, "SKIPPED", "该厂商已有同名联络人，未覆盖现有资料"));
                continue;
            }
            try
            {
                await CreateCompanyContactAsync(actor, companyId,
                    new OemCompanyContactUpsert(name, row.Email, row.SortNo), ct, importing: true);
                existing.Add(name);
                results.Add(new(rowNumber, name, "CREATED", null));
            }
            catch (ApiException error) when (error.Status is 400 or 409)
            {
                results.Add(new(rowNumber, name, error.Status == 409 ? "SKIPPED" : "FAILED", error.Message));
            }
            catch (ApiException error) when (error.Status == 403)
            {
                results.Add(new(rowNumber, name, "FAILED", "权限已变化，批次已停止"));
                AddNotRun(results, request.Rows, index + 1);
                break;
            }
        }
        return Summarize(results);
    }

    private static void AddNotRun(List<OemImportRowResult> results, IReadOnlyList<OemCompanyContactImportRow> rows, int start)
    {
        for (var index = start; index < rows.Count; index++)
        {
            var row = rows[index];
            results.Add(new(row.RowNumber is >= 2 and <= 101 ? row.RowNumber : index + 2, row.Name ?? "", "FAILED", "未执行"));
        }
    }

    private static OemImportResponse Summarize(IReadOnlyList<OemImportRowResult> results) => new(
        results.Count(row => row.Status == "CREATED"), results.Count(row => row.Status == "SKIPPED"),
        results.Count(row => row.Status == "FAILED"), results);

    private static (string Name, string Email, int SortNo) ValidateCompanyContact(OemCompanyContactUpsert request)
    {
        var name = OemValidation.RequiredText(request.Name, "联络人姓名", 64);
        var email = OemValidation.ContactEmail(request.Email);
        var sortNo = request.SortNo ?? 0;
        if (sortNo is < 0 or > 9999) throw ApiException.BadRequest("排序需为 0–9999");
        return (name, email, sortNo);
    }

    private static OemCompanyContactResponse ContactJson(OemCompanyContact contact) => new(
        contact.Id, contact.OemCompanyId, contact.Name, contact.Email, contact.SortNo,
        contact.Status, contact.CreatedAt, contact.UpdatedAt, contact.OutsourceRecipient, contact.TransferRecipient,
        VersionOf(contact));

    private static string VersionOf(OemCompanyContact contact) =>
        EditVersion.Of(contact.Name, contact.Email, contact.SortNo, contact.OutsourceRecipient, contact.TransferRecipient);

    public async Task<IReadOnlyList<OemAccountResponse>> ListAccountsAsync(OemActor actor, ulong companyId, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        await RequireAnyAsync(uow, actor, ct, OemPermissions.DirectoryView, OemPermissions.AccountManage);
        if (!await uow.Db.OemCompanies.AnyAsync(company => company.Id == companyId, ct)) throw ApiException.NotFound();
        var accounts = await uow.Db.OemAccounts.AsNoTracking().Where(account => account.OemCompanyId == companyId)
            .OrderBy(account => account.Id).ToArrayAsync(ct);
        return accounts.Select(account => AccountJson(account, uow.Now)).ToArray();
    }

    public async Task<OemImportResponse> ImportAccountsAsync(
        OemActor actor, ulong companyId, OemAccountImportRequest request, CancellationToken ct)
    {
        if (request.Rows is null || request.Rows.Length is < 1 or > MaximumAccountImportRows || request.Rows.Any(row => row is null))
            throw ApiException.BadRequest($"导入行数需为 1–{MaximumAccountImportRows} 行");

        string companyName;
        HashSet<string> existing;
        await using (var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct))
        {
            await RequireDirectoryActionAsync(uow, actor, OemPermissions.AccountManage, OemPermissions.AccountImport, ct);
            companyName = await uow.Db.OemCompanies.AsNoTracking().Where(company => company.Id == companyId)
                .Select(company => company.Name).SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound();
            existing = (await uow.Db.OemAccounts.AsNoTracking().Select(account => account.EmployeeNo).ToArrayAsync(ct))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var repeated = request.Rows.Select(row => row.EmployeeNo?.Trim() ?? "").Select((key, index) => (key, index))
            .Where(item => item.key.Length > 0).GroupBy(item => item.key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).SelectMany(group => group.Select(item => item.index)).ToHashSet();
        var results = new List<OemImportRowResult>(request.Rows.Length);
        for (var index = 0; index < request.Rows.Length; index++)
        {
            var row = request.Rows[index];
            var rowNumber = row.RowNumber is >= 2 and <= 101 ? row.RowNumber : index + 2;
            var employeeNo = row.EmployeeNo?.Trim() ?? "";
            if (!string.Equals(row.CompanyName?.Trim(), companyName, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new(rowNumber, employeeNo, "FAILED", "厂商名称与当前账号抽屉不匹配"));
                continue;
            }
            if (repeated.Contains(index))
            {
                results.Add(new(rowNumber, employeeNo, "SKIPPED", "文件内账号重复，本重复组未导入"));
                continue;
            }
            if (existing.Contains(employeeNo))
            {
                results.Add(new(rowNumber, employeeNo, "SKIPPED", "登录账号已存在，未覆盖现有资料"));
                continue;
            }
            try
            {
                await CreateAccountAsync(actor, companyId,
                    new OemAccountCreate(employeeNo, row.InitialPassword ?? ""), ct, importedInitialPassword: true);
                existing.Add(employeeNo);
                results.Add(new(rowNumber, employeeNo, "CREATED", null));
            }
            catch (ApiException error) when (error.Status is 400 or 409)
            {
                results.Add(new(rowNumber, employeeNo, error.Status == 409 ? "SKIPPED" : "FAILED", error.Message));
            }
            catch (ApiException error) when (error.Status == 403)
            {
                results.Add(new(rowNumber, employeeNo, "FAILED", "权限已变化，批次已停止"));
                for (var remaining = index + 1; remaining < request.Rows.Length; remaining++)
                {
                    var pending = request.Rows[remaining];
                    results.Add(new(pending.RowNumber is >= 2 and <= 101 ? pending.RowNumber : remaining + 2,
                        pending.EmployeeNo ?? "", "FAILED", "未执行"));
                }
                break;
            }
        }
        return Summarize(results);
    }

    public async Task<OemAccountResponse> AccountDetailAsync(OemActor actor, ulong id, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        await RequireAnyAsync(uow, actor, ct, OemPermissions.DirectoryView, OemPermissions.AccountManage);
        var account = await uow.Db.OemAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct) ?? throw ApiException.NotFound();
        return AccountJson(account, uow.Now);
    }

    /// <param name="importedInitialPassword">Batch import: the initial password is only length-checked (see PasswordService.ValidateInitial).</param>
    public async Task<OemAccountResponse> CreateAccountAsync(OemActor actor, ulong companyId, OemAccountCreate request, CancellationToken ct, bool importedInitialPassword = false)
    {
        var employeeNo = OemValidation.EmployeeNo(request.EmployeeNo);
        if (importedInitialPassword) PasswordService.ValidateInitial(request.Password); else PasswordService.Validate(request.Password);
        await PrecheckAccountManageAsync(actor, importedInitialPassword ? OemPermissions.AccountImport : null, ct);
        var hash = importedInitialPassword
            ? await PasswordService.HashInitialAsync(request.Password, ct)
            : await PasswordService.HashAsync(request.Password, ct);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.AccountManage, importedInitialPassword ? OemPermissions.AccountImport : null, ct);
        var company = await LockCompanyAsync(uow, companyId, ct);
        if (company.Status != OemStatus.Active) throw ApiException.BadRequest("厂商已被停用");
        if (await uow.Db.OemAccounts.AnyAsync(account => account.EmployeeNo == employeeNo, ct)) throw ApiException.Conflict("登录账号已存在");
        var created = new OemAccount
        {
            EmployeeNo = employeeNo, PasswordHash = hash, RealName = employeeNo, Email = string.Empty, OemCompanyId = companyId,
            Status = OemStatus.Active, MustChangePassword = true, FailedLoginAttempts = 0, CreatedBy = current.User.Id,
            CreatedAt = uow.Now, UpdatedAt = uow.Now,
        };
        uow.Db.OemAccounts.Add(created);
        await uow.Db.SaveChangesAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_ACCOUNT_CREATE", "oem_account", created.Id, new
        {
            targetName = created.EmployeeNo, companyId, companyName = company.Name,
        }, ct);
        await uow.CommitAsync(ct);
        return AccountJson(created, uow.Now);
    }

    public async Task<OemAccountResponse> SetAccountStatusAsync(OemActor actor, ulong id, string status, CancellationToken ct)
    {
        var target = OemStatus.Normalize(status);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.AccountManage, OemPermissions.AccountStatus, ct);
        var account = await LockAccountForCompanyChangeAsync(uow, id, ct);
        if (target == OemStatus.Disabled && account.Status == OemStatus.Active) await EnsureNotLastActiveAccountAsync(uow, account, ct);
        if (target == OemStatus.Active
            && !await uow.Db.OemCompanies.AnyAsync(company => company.Id == account.OemCompanyId && company.Status == OemStatus.Active, ct))
            throw ApiException.BadRequest("所属厂商已被停用，不能启用账号");
        if (account.Status != target)
        {
            var previous = account.Status;
            account.Status = target;
            account.UpdatedAt = uow.Now;
            await uow.Db.SaveChangesAsync(ct);
            var revoked = target == OemStatus.Disabled ? await OemAuthService.RevokeAllAsync(uow.Db, id, RefreshRevokeReasons.Admin, ct) : 0;
            await audit.WriteAsync(uow, current, "OEM_ACCOUNT_STATUS", "oem_account", id, new
            {
                targetName = account.EmployeeNo, revokedSessions = revoked,
                changes = AuditChange.OnlyChanged(new AuditChange("status", "状态", previous, target)),
            }, ct);
        }
        await uow.CommitAsync(ct);
        return AccountJson(account, uow.Now);
    }

    public async Task ResetAccountPasswordAsync(OemActor actor, ulong id, OemPasswordReset request, CancellationToken ct)
    {
        PasswordService.Validate(request.NewPassword);
        await PrecheckAccountManageAsync(actor, OemPermissions.AccountReset, ct);
        var hash = await PasswordService.HashAsync(request.NewPassword, ct);
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.AccountManage, OemPermissions.AccountReset, ct);
        var account = await LockAccountAsync(uow, id, ct);
        account.PasswordHash = hash;
        account.MustChangePassword = true;
        account.FailedLoginAttempts = 0;
        account.LockedUntil = null;
        account.UpdatedAt = uow.Now;
        await uow.Db.SaveChangesAsync(ct);
        var revoked = await OemAuthService.RevokeAllAsync(uow.Db, id, RefreshRevokeReasons.Admin, ct);
        await audit.WriteAsync(uow, current, "OEM_ACCOUNT_RESET_PASSWORD", "oem_account", id,
            new { targetName = account.EmployeeNo, revokedSessions = revoked }, ct);
        await uow.CommitAsync(ct);
    }

    public async Task DeleteAccountAsync(OemActor actor, ulong id, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await OemAuthorizer.RequireInternalAsync(uow, actor, OemPermissions.AccountManage, ct);
        await OemAuthorizer.RequireAsync(uow, current, OemPermissions.AccountDelete, ct);
        // Account row lock first (FOR UPDATE), then the history checks: OEM writers that add
        // references to an account hold a shared lock on that row (OemAccountLock).
        var account = await LockAccountForCompanyChangeAsync(uow, id, ct);
        if (account.Status == OemStatus.Active) await EnsureNotLastActiveAccountAsync(uow, account, ct);
        var ownEmptyDrafts = DirectoryTransfers(uow.Db, account.OemCompanyId, emptyDrafts: true)
            .Where(t => t.OemSenderAccountId == id || (t.ClosedByRealm == OemRealms.Oem && t.ClosedById == id));
        await EnsureNoAccountHistoryAsync(uow, id, ownEmptyDrafts, ct);
        var removedEmptyDrafts = await ownEmptyDrafts.ExecuteDeleteAsync(ct);
        var revokedSessions = await uow.Db.OemRefreshTokens.Where(token => token.AccountId == id).ExecuteDeleteAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_ACCOUNT_DELETE", "oem_account", id, new
        {
            account.EmployeeNo,
            targetName = account.EmployeeNo,
            revokedSessions,
            removedEmptyDrafts,
            changes = Array.Empty<AuditChange>(),
        }, ct);
        await uow.Db.OemAccounts.Where(item => item.Id == id).ExecuteDeleteAsync(ct);
        await uow.CommitAsync(ct);
    }

    /// <summary>
    /// Rejects unauthorised callers before the Argon2 hash is computed, so they cannot
    /// occupy the hash slots shared with login. The write transaction re-checks.
    /// </summary>
    private async Task PrecheckAccountManageAsync(OemActor actor, string? action, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        await RequireDirectoryActionAsync(uow, actor, OemPermissions.AccountManage, action, ct);
    }

    // The same rule applies to already stored drafts and to new drafts. A removed/purged
    // file or an unfinished upload is evidence even if the transfer list shows zero files.
    private static IQueryable<OemTransfer> DirectoryTransfers(YfDbContext db, ulong companyId, bool emptyDrafts) =>
        db.OemTransfers.Where(t => t.OemCompanyId == companyId)
            .Where(t => ((t.LifecycleStatus == TransferLifecycle.Draft || t.LifecycleStatus == TransferLifecycle.Abandoned)
                && t.SentAt == null && t.ReleasedAt == null && t.ManifestSha256 == null
                && !db.OemTransferFiles.Any(f => f.TransferId == t.Id)
                && !db.OemUploadSessions.Any(s => s.TransferId == t.Id)
                && !db.OemFlowInstances.Any(i => i.TransferId == t.Id)
                && !db.EmailOutbox.Any(m => m.OemTransferId == t.Id)) == emptyDrafts);

    private static async Task<string?> RetainedTransferReasonAsync(YfDbContext db, ulong companyId, CancellationToken ct)
    {
        var status = await DirectoryTransfers(db, companyId, emptyDrafts: false)
            .OrderBy(t => t.Id).Select(t => t.LifecycleStatus).FirstOrDefaultAsync(ct);
        return status switch
        {
            null => null,
            TransferLifecycle.Draft => "该厂商有含业务记录的草稿，草稿仅创建人可见。",
            TransferLifecycle.Abandoned => "该厂商有已废弃的传递单，仍关联业务记录。",
            _ => "该厂商仍有传递单业务历史。",
        };
    }

    private static async Task EnsureNoAccountHistoryAsync(OemUnitOfWork uow, ulong id,
        IQueryable<OemTransfer> ownEmptyDrafts, CancellationToken ct)
    {
        if (await uow.Db.AnnouncementReads.AnyAsync(r => r.Realm == OemRealms.Oem && r.AccountId == id, ct))
            throw ApiException.BadRequest("该账号已有公告阅读记录，请停用账号以保留历史。");
        var hasHistory = await uow.Db.OemTransfers.AnyAsync(transfer => (transfer.OemSenderAccountId == id
                || transfer.ClosedByRealm == OemRealms.Oem && transfer.ClosedById == id)
                && !ownEmptyDrafts.Any(draft => draft.Id == transfer.Id), ct)
            || await uow.Db.OemTransferFiles.AnyAsync(file => file.UploadedByOemAccountId == id
                || file.FirstRecipientRealm == OemRealms.Oem && file.FirstRecipientId == id, ct)
            || await uow.Db.OemUploadSessions.AnyAsync(session => session.UploaderRealm == OemRealms.Oem && session.UploaderId == id, ct)
            || await uow.Db.OemDownloadSessions.AnyAsync(session => session.ActorRealm == OemRealms.Oem && session.ActorId == id, ct)
            // Authentication logs retain the account-name snapshot and have no account FK.
            // A login/password test is not business usage; keep these logs after deletion.
            || await uow.Db.AuditLogs.AnyAsync(log => log.ActorRealm == OemRealms.Oem && log.ActorAccountId == id
                && log.Action != "OEM_LOGIN" && log.Action != "OEM_LOGIN_FAILED"
                && log.Action != "OEM_LOGOUT" && log.Action != "OEM_PASSWORD_CHANGE"
                && !(log.TargetType == "oem_transfer"
                    && (log.Action == "OEM_TRANSFER_CREATE" || log.Action == "OEM_TRANSFER_UPDATE" || log.Action == "OEM_TRANSFER_ABANDON")
                    // MySQL 5.7 casts the numeric id using the connection collation.
                    && ownEmptyDrafts.Any(draft => EF.Functions.Collate(draft.Id.ToString(), "utf8mb4_unicode_ci") == log.TargetId)), ct)
            || await uow.Db.EmailOutbox.AnyAsync(mail => mail.RecipientRealm == OemRealms.Oem && mail.RecipientAccountId == id, ct);
        if (hasHistory) throw ApiException.BadRequest("该账号仍有传递、文件、通知或业务操作历史，请停用账号，不要删除");
    }

    /// <summary>
    /// Locks the account's company and then the account, the company → account order of
    /// <see cref="OemLocks"/> also used by <see cref="CreateAccountAsync"/>, so the active-account count read afterwards
    /// cannot be changed by a concurrent create/disable/delete for the same company.
    /// </summary>
    private static async Task<OemAccount> LockAccountForCompanyChangeAsync(OemUnitOfWork uow, ulong id, CancellationToken ct)
    {
        var companyId = await uow.Db.OemAccounts.AsNoTracking().Where(item => item.Id == id)
            .Select(item => (ulong?)item.OemCompanyId).SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound();
        await LockCompanyAsync(uow, companyId, ct);
        var account = await LockAccountAsync(uow, id, ct);
        // An account never moves between companies; guard anyway so the lock is always the right one.
        if (account.OemCompanyId != companyId) throw ApiException.Conflict("账号所属厂商已变化，请刷新后重试");
        return account;
    }

    /// <summary>
    /// An active vendor with retained transfer history must keep at least one active account.
    /// Empty or disabled vendors are exempt. Callers hold the management gate and company row lock.
    /// </summary>
    private static async Task EnsureNotLastActiveAccountAsync(OemUnitOfWork uow, OemAccount account, CancellationToken ct)
    {
        var companyActive = await uow.Db.OemCompanies.AnyAsync(company => company.Id == account.OemCompanyId && company.Status == OemStatus.Active, ct);
        if (!companyActive) return;
        // Provisioning permits an active company without accounts. Permit returning to that
        // state while it has no business, including deletion of its last unused account.
        // The exclusive management gate also prevents a concurrent first transfer from racing this check.
        var othersActive = await uow.Db.OemAccounts.AnyAsync(item => item.OemCompanyId == account.OemCompanyId
            && item.Id != account.Id && item.Status == OemStatus.Active, ct);
        if (!othersActive && await RetainedTransferReasonAsync(uow.Db, account.OemCompanyId, ct) is { } reason)
            throw ApiException.Conflict($"{reason}须保留一个启用账号，请先启用其他账号或停用厂商。");
    }

    /// <summary>
    /// Everyone who is by default on the notification list (the same for every vendor) (internal staff with ODM/OEMA view + download + receive),
    /// with <c>Removed</c> set for those an administrator removed.
    /// </summary>
    public async Task<OemInternalRecipientResponse[]> ListAllInternalRecipientsAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        // Stays an administration action: the list enumerates internal staff and their addresses, which the
        // read-only directory permission must not expose.
        await RequireDirectoryActionAsync(uow, actor, OemPermissions.CompanyManage, OemPermissions.RecipientManage, ct);
        var candidates = (await OemRecipients.InboundCandidatesAsync(uow.Db, ct)).Select(item => item.Id).ToArray();
        var removed = (await uow.Db.OemInternalRecipientExclusions.AsNoTracking().Select(item => item.UserId).ToArrayAsync(ct)).ToHashSet();
        return await InternalRecipientRowsAsync(uow.Db, candidates, removed, ct);
    }

    /// <summary>Removes a person from the notification list (for every vendor), or restores them.</summary>
    public async Task<OemInternalRecipientResponse[]> SetRemovedFromAllAsync(OemActor actor, ulong userId, OemRecipientRemovalRequest request, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.CompanyManage, OemPermissions.RecipientManage, ct);
        var name = await RecipientNameAsync(uow.Db, userId, ct);
        var existing = await uow.Db.OemInternalRecipientExclusions.SingleOrDefaultAsync(item => item.UserId == userId, ct);
        if (request.Removed && existing is null)
            uow.Db.OemInternalRecipientExclusions.Add(new OemInternalRecipientExclusion { UserId = userId, CreatedBy = current.User.Id, CreatedAt = uow.Now });
        else if (!request.Removed && existing is not null)
            uow.Db.OemInternalRecipientExclusions.Remove(existing);
        if (request.Removed == (existing is null))
        {
            await uow.Db.SaveChangesAsync(ct);
            await audit.WriteAsync(uow, current, request.Removed ? "OEM_INTERNAL_RECIPIENT_REMOVE_ALL" : "OEM_INTERNAL_RECIPIENT_RESTORE_ALL",
                "user", userId, new { targetName = name }, ct);
        }
        var candidates = (await OemRecipients.InboundCandidatesAsync(uow.Db, ct)).Select(item => item.Id).ToArray();
        var removed = (await uow.Db.OemInternalRecipientExclusions.AsNoTracking().Select(item => item.UserId).ToArrayAsync(ct)).ToHashSet();
        var rows = await InternalRecipientRowsAsync(uow.Db, candidates, removed, ct);
        await uow.CommitAsync(ct);
        return rows;
    }

    /// <summary>Puts the chosen people back on the notification list in one step (re-import after removals).</summary>
    public async Task<OemInternalRecipientResponse[]> RestoreAsync(OemActor actor, OemRecipientRestoreRequest request, CancellationToken ct)
    {
        var ids = (request.UserIds ?? []).Distinct().ToArray();
        if (ids.Length == 0) throw ApiException.BadRequest("请选择要重新导入的人员");
        if (ids.Length > 500) throw ApiException.BadRequest("一次最多重新导入 500 人");
        await using var uow = await OemUnitOfWork.BeginManagementAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.CompanyManage, OemPermissions.RecipientManage, ct);
        var removed = await uow.Db.OemInternalRecipientExclusions.Where(item => Enumerable.Contains(ids, item.UserId)).ToArrayAsync(ct);
        if (removed.Length > 0)
        {
            uow.Db.OemInternalRecipientExclusions.RemoveRange(removed);
            await uow.Db.SaveChangesAsync(ct);
            var restoredIds = removed.Select(item => item.UserId).ToArray();
            var names = await uow.Db.Users.AsNoTracking().Where(user => Enumerable.Contains(restoredIds, user.Id))
                .Select(user => user.RealName + "（" + user.EmployeeNo + "）").ToArrayAsync(ct);
            await audit.WriteAsync(uow, current, "OEM_INTERNAL_RECIPIENT_RESTORE_ALL", "user", null, new { restored = names }, ct);
        }
        var candidates = (await OemRecipients.InboundCandidatesAsync(uow.Db, ct)).Select(item => item.Id).ToArray();
        var stillRemoved = (await uow.Db.OemInternalRecipientExclusions.AsNoTracking().Select(item => item.UserId).ToArrayAsync(ct)).ToHashSet();
        var rows = await InternalRecipientRowsAsync(uow.Db, candidates, stillRemoved, ct);
        await uow.CommitAsync(ct);
        return rows;
    }

    /// <summary>For a vendor account: the company staff it may choose to notify when sending files (names only).</summary>
    public async Task<OemRecipientChoiceResponse[]> TransferRecipientChoicesAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        if (current is not OemAccountActor account) throw ApiException.Forbidden();
        var candidates = await OemRecipients.InboundRecipientsAsync(uow.Db, ct);
        return candidates.OrderBy(candidate => candidate.Name, StringComparer.Ordinal)
            .Select(candidate => new OemRecipientChoiceResponse(candidate.Id, candidate.Name ?? string.Empty)).ToArray();
    }

    private static async Task<string> RecipientNameAsync(YfDbContext db, ulong userId, CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(user => user.Id == userId && user.UserType == "INTERNAL")
            .Select(user => user.RealName + "（" + user.EmployeeNo + "）").SingleOrDefaultAsync(ct)
        ?? throw ApiException.NotFound("人员不存在");

    private static async Task<OemInternalRecipientResponse[]> InternalRecipientRowsAsync(
        YfDbContext db, IReadOnlyCollection<ulong> userIds, IReadOnlySet<ulong> removed, CancellationToken ct)
    {
        if (userIds.Count == 0) return [];
        var ids = userIds.ToArray();
        var users = await db.Users.AsNoTracking().Where(user => Enumerable.Contains(ids, user.Id))
            .Select(user => new { user.Id, user.EmployeeNo, user.RealName, user.Email, user.DepartmentId })
            .ToArrayAsync(ct);
        var departmentIds = users.Where(user => user.DepartmentId.HasValue).Select(user => user.DepartmentId!.Value).Distinct().ToArray();
        var departments = await db.Departments.AsNoTracking().Where(item => Enumerable.Contains(departmentIds, item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.Name, ct);
        return users.OrderBy(user => user.EmployeeNo).Select(user =>
        {
            var reason = string.IsNullOrWhiteSpace(user.Email) ? "未填写邮箱" : null;
            return new OemInternalRecipientResponse(user.Id, user.EmployeeNo, user.RealName,
                user.DepartmentId is ulong departmentId ? departments.GetValueOrDefault(departmentId) : null,
                user.Email, reason is null, reason, removed.Contains(user.Id));
        }).ToArray();
    }

    private static async Task<OemCompany> LockCompanyAsync(OemUnitOfWork uow, ulong id, CancellationToken ct) =>
        await OemLocks.ForUpdate<OemCompany>(uow.Db, id).SingleOrDefaultAsync(ct)
        ?? throw ApiException.NotFound();

    private static async Task<OemAccount> LockAccountAsync(OemUnitOfWork uow, ulong id, CancellationToken ct) =>
        await OemLocks.ForUpdate<OemAccount>(uow.Db, id).SingleOrDefaultAsync(ct)
        ?? throw ApiException.NotFound();

    private static OemCompanyUpsert ValidateCompany(OemCompanyUpsert request) => new(
        OemValidation.RequiredText(request.Name, "厂商名称", 128),
        OemValidation.OptionalText(request.Remark, "备注", 512));

    private static OemCompanyResponse CompanyJson(OemCompany company) => new(
        company.Id, company.Name, company.Remark,
        company.Status, company.CreatedAt, company.UpdatedAt, company.AllowElectricalHandoff,
        EditVersion.Of(company.Name, company.Remark));

    /// <param name="now">The unit of work's database clock, which is also what login lockout compares against.</param>
    private static OemAccountResponse AccountJson(OemAccount account, DateTime now) => new(
        account.Id, account.EmployeeNo, account.OemCompanyId, account.Status,
        account.MustChangePassword, account.LockedUntil.HasValue && account.LockedUntil > now,
        account.LastLoginAt, account.CreatedAt, account.UpdatedAt);
}
