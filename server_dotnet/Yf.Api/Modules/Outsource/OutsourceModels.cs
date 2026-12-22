using System.Text.Json.Serialization;
using Yf.Api.Modules.Admin;

namespace Yf.Api.Modules.Outsource;



/// <param name="VendorSpecVisible">Whether vendors can preview this type’s specifications; missing means it does.</param>
public sealed record OutsourceTypeCreate(string? Code, string? Name, int? SortNo,
    ulong[]? VendorIds = null, bool? VendorSpecVisible = null, bool? VendorSpecDownloadable = null);

/// <param name="VendorSpecVisible">Whether vendors can preview this type’s specifications; missing leaves it unchanged.</param>
public sealed record OutsourceTypeUpsert(string? Code, string? Name, int? SortNo,
    ulong[]? VendorIds = null, string? Status = null, bool? VendorSpecVisible = null, bool? VendorSpecDownloadable = null,
    string? ExpectedVersion = null);

public sealed record OutsourceDefaultCcEntry(ulong UserId, IReadOnlyList<string>? Modules);
public sealed record OutsourceDefaultCcRequest(IReadOnlyList<OutsourceDefaultCcEntry>? Entries);

/// <summary>客户全称 → 简称; <paramref name="Manual"/> marks a short name set by hand, which syncs keep.</summary>
public sealed record OutsourceCustomerAliasResponse(ulong Id, string FullName, string ShortName, bool Manual, DateTime UpdatedAt);

/// <summary>A pair added by hand (for a customer IPMS gives no short name); it is marked manual like an edit.</summary>
public sealed record OutsourceCustomerAliasCreate(string? FullName, string? ShortName);

/// <summary>
/// A customer full name used by the IPMS data (MES mirror) or the outsourcing list that has no short name yet, with how many
/// work orders carry it there.
/// </summary>
public sealed record OutsourceMissingCustomerResponse(string FullName, int MesWorkOrders, int OutsourceItems);

/// <summary>A short name set by hand; an empty text hands the row back to the next IPMS sync.</summary>
public sealed record OutsourceCustomerAliasRequest(string? ShortName);

/// <summary>What one sync from the IPMS 工单查询 list changed.</summary>
public sealed record OutsourceCustomerSyncResponse(int Rows, int Customers, int Added, int Updated, int KeptManual,
    OutsourceCustomerAliasResponse[] Aliases);


/// <summary>An ODM/OEMA company used as an outsourcing vendor (its contacts are maintained and read in the ODM/OEMA directory).</summary>
public sealed record OutsourceVendorResponse(ulong Id, string Name, string Status);

/// <summary>An account that owns an action for an outsourcing type (maintained on the account, shown read-only on the type).</summary>
public sealed record OutsourceTypeOwnerResponse(ulong UserId, string RealName, string Status);

/// <param name="VendorSpecVisible">
/// Whether vendors can preview this type’s specifications. Download is controlled separately.
/// </param>
public sealed record OutsourceTypeResponse(ulong Id, string Code, string Name, string Status, int SortNo, ulong[] VendorIds,
    OutsourceTypeOwnerResponse[] ImportOwners, OutsourceTypeOwnerResponse[] SendOwners, bool VendorSpecVisible, bool VendorSpecDownloadable, string Version);

/// <summary>The outsourcing types one account owns for importing / sending, with the types to pick from.</summary>
public sealed record UserOutsourceTypesResponse(OutsourceTypeOptionResponse[] Options, ulong[] ImportTypeIds, ulong[] SendTypeIds,
    ulong[] LastImportTypeIds, ulong[] LastSendTypeIds);

public sealed record OutsourceTypeOptionResponse(ulong Id, string Code, string Name, string Status);

public sealed record OutsourceCcUserResponse(ulong UserId, string EmployeeNo, string RealName, string Email, string Status);
public sealed record OutsourceDefaultCcResponse(ulong UserId, string EmployeeNo, string RealName, string Email, string Status,
    IReadOnlyList<string> Modules);

public sealed record OutsourceImportRow(int RowNumber, string? OutsourceDate, string? WorkOrderNo, string? VendorName, string? TypeName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string?>? FieldValues = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? ExpectedItemId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? ExpectedUpdatedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedChangeHash = null);

public sealed record OutsourceImportRequest(OutsourceImportRow[]? Rows);

/// <summary>READY rows show the values resolved from IPMS, Excel, and field settings before confirmation.</summary>
public sealed record OutsourceImportPreviewRow(
    int RowNumber, string WorkOrderNo, string Status, string? Message, string? VendorName, string? OutsourceDate,
    string? Customer, string? MachineModel, string? TypeLabel, int? Quantity, DateOnly? LatestDueDate,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string?>? FieldValues = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? ExpectedItemId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? ExpectedUpdatedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ChangedFields = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedChangeHash = null);

public sealed record OutsourceImportPreviewResponse(int Ready, int Skipped, int Invalid, OutsourceImportPreviewRow[] Rows);
public sealed record OutsourceImportResponse(int Created, int Updated, int Skipped, int Failed, IReadOnlyList<AdminImportRowResult> Rows);

public sealed record OutsourceItemResponse(
    ulong Id, uint SerialNo, string WorkOrderNo, DateOnly OutsourceDate, ulong VendorId, string VendorName,
    string? Customer, string? MachineModel, string? Supervisor, string? MechanicalOwner, string? ElectricalOwner,
    DateOnly? WorkOrderIssuedOn, DateOnly? BomOn, DateOnly? DrawingReleasedOn,
    string? TypeCode, ulong? TypeId, string? TypeLabel, int? Quantity, DateOnly? OriginalDueDate, DateOnly? LatestDueDate,
    string? Remark, string Status, string SendStatus, string MatchState, bool Closed, DateTime? IpmsSyncedAt, DateTime UpdatedAt,
    bool ElectricalHandoff, DateTime? ElectricalHandoffAt, string? ElectricalHandoffSigner,
    string[]? ChangedFields = null, string? ImportedBy = null, DateTime? ImportedAt = null, string? ModifiedBy = null, DateTime? ModifiedAt = null,
    string? CustomerFullName = null, IReadOnlyDictionary<string, string?>? CustomValues = null,
    int FileCount = 0, int PurgedFileCount = 0, bool HandoffNotOpened = false, string? FunctionSpec = null);

// HandoffNotOpened: the vendor has no 转迅得电控 switch, so the internal 转迅得研发电控设计 column shows "-" unless a handoff really happened (the stored value is untouched).
// Customer is the short name from the 客户简称 table when there is one; CustomerFullName is always IPMS's full name.
// ImportedBy/At: who imported the row and when; ModifiedBy/At: who last edited it by hand (never IPMS syncs or sending).
// ChangedFields: the vendor column keys whose value differs from what was last mailed to this vendor; shown yellow like in the mail.
// FunctionSpec: the name of the work order's IPMS 功能规范书 (生产任务单-研发), null until one is fetched.
// CustomValues: the stored value of every active custom field by key (BOOLEAN as "true"/"false", null when empty).

/// <summary><paramref name="TypeId"/> is optional: null keeps the current type (a record whose type was disabled can still be edited).
/// <paramref name="Values"/>: custom field values by key; an absent key keeps, an empty text clears.</summary>
public sealed record OutsourceItemUpdate(string? OutsourceDate, ulong? VendorId, ulong? TypeId, string? Remark, string? Status, DateTime? ExpectedUpdatedAt, string? LatestDueDate = null,
    Dictionary<string, string?>? Values = null);

public sealed record OutsourceItemVersion(ulong Id, DateTime ExpectedUpdatedAt);

/// <summary>Batch edit: only the fields that are present change; an empty remark clears it.</summary>
public sealed record OutsourceBatchUpdate(OutsourceItemVersion[]? Items, string? OutsourceDate, ulong? VendorId, ulong? TypeId, string? Remark, string? Status, string? LatestDueDate = null,
    Dictionary<string, string?>? Values = null);

public sealed record OutsourceBatchDelete(OutsourceItemVersion[]? Items);

/// <summary>Items a sender decides not to mail (外协清单契约 → 无需通知).</summary>
public sealed record OutsourceSkipNoticeRequest(OutsourceItemVersion[]? Items);

/// <summary>Open items that wait for a sender: never mailed, or changed since the last mail.</summary>
public sealed record OutsourceSendQueueResponse(int Count, IReadOnlyList<string> BlockedTypeCodes);

public sealed record OutsourceBatchResponse(OutsourceItemResponse[] Items);

public sealed record OutsourceSyncTimeRequest(string? SyncTime);

/// <summary>Starts (<c>true</c>) or stops (<c>false</c>) a daily scheduled task; manual runs work either way.</summary>
public sealed record ScheduleSwitchRequest(bool Enabled);

/// <summary>Manual sync: the given open items, or every open item when none are given.</summary>
public sealed record OutsourceSyncRequest(ulong[]? ItemIds, string? RetryRunId = null);

public sealed record OutsourceSyncStatusResponse(
    string SyncTime, bool ScheduleEnabled, bool IpmsConfigured, bool Running, DateTime? LastStartedAt, DateTime? LastFinishedAt,
    DateTime? LastSuccessAt, string? LastError, string? LastTrigger, int LastProcessed, int LastChanged, int LastClosed, int LastMissing,
    OutsourceSyncReport? LastReport, int PendingImports, bool WorkerEnabled,
    string? RunId, int Retryable, OutsourceSyncLive? Live, bool VendorRestricted = false);

public sealed record OutsourceSyncLive(string Stage, string? WorkOrderNo, int Processed, int Total,
    int Succeeded, int Failed, int Missing);

public sealed record OutsourceSyncReport(int Total, int Succeeded, int Failed, int Unprocessed, int TaskCount,
    int SpecsAdded, int SpecsUpdated, int SpecsUnchanged, int SpecsCached, int SpecsAbsent, int SpecsRemoved,
    OutsourceSyncIssue[] Issues);

public sealed record OutsourceSyncIssue(string WorkOrderNo, string Stage, string Reason, string Suggestion);

/// <summary><paramref name="SignerName"/>: for a change the vendor made (<c>VENDOR</c>), the name it signed with.</summary>
public sealed record OutsourceItemChangeResponse(
    ulong Id, string Field, string Label, string? OldValue, string? NewValue, string Source, string? ActorName, DateTime ChangedAt,
    string? SignerName = null);

public sealed record OutsourceMailPreviewRequest(ulong[]? ItemIds);

public sealed record OutsourceMailAddress(string Email, string? Name);

/// <summary>One mail the confirmation would send: vendor recipients and the default copy list are fixed.</summary>
public sealed record OutsourceMailDraft(
    string Key, string Kind, ulong VendorId, string VendorName, string Subject, OutsourceMailAddress[] To,
    OutsourceMailAddress[] DefaultCc, ulong[] ItemIds, string[] WorkOrderNos, int CustomerCount, string HtmlBody);

public sealed record OutsourceMailPreviewResponse(string Fingerprint, OutsourceMailDraft[] Mails);

/// <summary>Extra copy recipients for one draft, identified by its key.</summary>
public sealed record OutsourceExtraCc(string? Key, ulong[]? UserIds, string[]? Emails);

public sealed record OutsourceMailSendRequest(ulong[]? ItemIds, string? Fingerprint, string? RequestKey, OutsourceExtraCc[]? ExtraCc);

public sealed record OutsourceMailRecipientResponse(string Kind, string Email, string? Name, string Source, bool Rejected);

public sealed record OutsourceMailResponse(
    ulong Id, string BatchKey, string Kind, ulong VendorId, string VendorName, string Subject, string Status,
    OutsourceMailRecipientResponse[] Recipients, string[] WorkOrderNos, string? AttachmentName, int Attempts, string? LastError,
    string? CreatedByName, DateTime CreatedAt, DateTime? SentAt, bool CanSend,
    // Set when the body and attachment were cleared after the content retention period; the record stays.
    DateTime? ContentPurgedAt);

public sealed record OutsourceMailSendResponse(OutsourceMailResponse[] Mails);
