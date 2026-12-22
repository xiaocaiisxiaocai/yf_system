using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yf.Api.Modules.Oem.Common;

public sealed record OemPageResponse<T>(IReadOnlyList<T> List, ulong Total, ulong Page, uint PageSize);

public sealed record OemOptionResponse(ulong Id, string Name);

public sealed record OemCompanyOptionResponse(ulong Id, string Name, bool CanReceive, string? UnavailableReason);

public sealed record OemSendableItemResponse(ulong Id, string WorkOrderNo, string? Customer, string VendorName, string? DisabledReason);

/// <summary>
/// A vendor row of the directory list. <c>AccountNames</c> lists the vendor's login accounts (oldest first) and is
/// present only for callers allowed to read accounts (<c>oem:directory_view</c> or <c>oem:account_manage</c>).
/// </summary>
public sealed record OemCompanyListItemResponse(
    ulong Id,
    string Name,
    string? Remark,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    long AccountCount,
    long ActiveAccountCount,
    long ContactCount,
    bool AllowElectricalHandoff,
    string Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? AccountNames = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasOutsourceRecipients = null);

/// <summary>A person a vendor may choose to notify when sending files: name only, no employee number.</summary>
public sealed record OemRecipientChoiceResponse(ulong UserId, string RealName);

/// <summary>
/// An internal staff member on a notification list (everyone with ODM/OEMA view + download is on it by default, the same for every vendor).
/// <c>Removed</c> marks someone taken off the list; <c>CanReceive</c> is false when they would get no mail (no email).
/// </summary>
public sealed record OemInternalRecipientResponse(
    ulong UserId,
    string EmployeeNo,
    string RealName,
    string? DepartmentName,
    string? Email,
    bool CanReceive,
    string? UnavailableReason,
    bool Removed);

public sealed record OemCompanyResponse(
    ulong Id,
    string Name,
    string? Remark,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    bool AllowElectricalHandoff,
    string Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasOutsourceRecipients = null);

public sealed record OemAccountResponse(
    ulong Id,
    string EmployeeNo,
    ulong CompanyId,
    string Status,
    bool MustChangePassword,
    bool Locked,
    DateTime? LastLoginAt,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record OemCompanyContactResponse(
    ulong Id,
    ulong CompanyId,
    string Name,
    string? Email,
    int SortNo,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    bool OutsourceRecipient,
    bool TransferRecipient,
    string Version);

public sealed record OemRetentionTemplateResponse(
    ulong Id,
    string Name,
    string Mode,
    uint? ReleaseTtlMinutes,
    uint? ReceiptGraceMinutes,
    string Status,
    ulong Version,
    string Summary,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record OemSettingResponse(
    string Key,
    string Label,
    string Kind,
    string Value,
    long? Min,
    long? Max,
    bool ReadOnly,
    string? UnsupportedReason,
    string? Hint);

public sealed record OemFlowPersonResponse(ulong Id, string EmployeeNo, string RealName);

public sealed record OemFlowNodePersonResponse(ulong Id, string? EmployeeNo, string? RealName, bool Eligible);

public sealed record OemFlowNodeResponse(
    int SortNo,
    string Name,
    string ApproverSource,
    string ApprovalMode,
    string SelfPolicy,
    bool Enabled,
    IReadOnlyList<OemFlowNodePersonResponse> Approvers,
    IReadOnlyList<OemFlowNodePersonResponse> Fallbacks);

public sealed record OemFlowScopeResponse(ulong Id, string Name, string Kind, string Status);

public sealed record OemFlowTemplateResponse(
    ulong Id,
    string Name,
    bool IsDefault,
    string Status,
    ulong Version,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<OemFlowNodeResponse> Nodes,
    IReadOnlyList<OemFlowScopeResponse> Scopes);

public sealed record OemRoutingScopeResponse(ulong Id, string Name, string Kind);

public sealed record OemRoutingApproverResponse(ulong Id, string EmployeeNo, string RealName);

public sealed record OemRoutingNodeResponse(
    int SortNo,
    string Name,
    string ApproverSource,
    string ApprovalMode,
    bool Skipped,
    string? SkipReason,
    bool UsedFallback,
    string? ScopeName,
    IReadOnlyList<OemRoutingApproverResponse?> Approvers);

public sealed record OemRoutingPreviewResponse(
    bool Ok,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OemOptionResponse? Template,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OemRoutingScopeResponse? MatchedScope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? RequiresApproval,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<OemRoutingNodeResponse>? Nodes);

public sealed record OemInternalUserOptionResponse(
    ulong Id,
    string EmployeeNo,
    string RealName,
    bool CanApprove,
    string? DepartmentName);

public sealed record OemPersonRefResponse(string Realm, ulong Id, string EmployeeNo, string RealName);

public sealed record OemTransferSummaryResponse(
    ulong Id,
    string Direction,
    ulong CompanyId,
    string? CompanyName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? OutsourceItemId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorkOrderNo,
    string Title,
    OemPersonRefResponse Sender,
    /// <summary>For a vendor-sent transfer: the vendor contact who signed it.</summary>
    string? SignerName,
    /// <summary>For a vendor-sent transfer: the internal people the vendor chose to notify (names only, never employee numbers).</summary>
    IReadOnlyList<string> RecipientNames,
    string LifecycleStatus,
    string? ApprovalStatus,
    string? ApprovalBlockedReason,
    string? ValidationSummary,
    int FileCount,
    ulong TotalBytes,
    int AvailableCount,
    int PurgePendingCount,
    int PurgedCount,
    int MissingCount,
    /// <summary>Files the caller may download right now (same rule as the detail view's <c>downloadable</c>).</summary>
    int DownloadableCount,
    int PreviewableCount,
    DateTime CreatedAt,
    DateTime? SentAt,
    DateTime? ReleasedAt,
    DateTime? PurgeDueAt,
    ulong Version);

public sealed record OemTransferRetentionResponse(
    ulong TemplateId,
    string? TemplateName,
    string? Mode,
    uint? ReleaseTtlMinutes,
    uint? ReceiptGraceMinutes,
    string? Summary);

public sealed record OemTransferCapabilitiesResponse(
    bool CanEdit,
    bool CanSend,
    bool CanDelete,
    bool CanReadContent,
    string ContentPurpose,
    bool CanWithdraw = false);

public sealed record OemTransferFileResponse(
    ulong Id,
    string OriginalName,
    string Ext,
    ulong SizeBytes,
    string Sha256,
    string ValidationStatus,
    string PayloadStatus,
    int? ValidationAttempts,
    string? ValidationMessage,
    DateTime CreatedAt,
    DateTime? FirstRecipientDownloadAt,
    DateTime? PurgeDueAt,
    DateTime? PurgedAt,
    bool Downloadable,
    bool Previewable);

public sealed record OemApprovalTaskResponse(
    ulong Id,
    string Status,
    ulong ApproverUserId,
    string? ApproverName,
    string? ApproverEmployeeNo,
    string? Reason,
    DateTime? DecidedAt,
    ulong Version);

public sealed record OemApprovalNodeResponse(
    int SortNo,
    string Name,
    string ApproverSource,
    string ApprovalMode,
    string Status,
    string? SkipReason,
    bool UsedFallback,
    DateTime? CompletedAt,
    IReadOnlyList<OemApprovalTaskResponse> Tasks);

public sealed record OemApprovalInfoResponse(
    ulong InstanceId,
    string Status,
    string? BlockedReason,
    int? CurrentSortNo,
    ulong Version,
    string? TemplateName,
    IReadOnlyList<OemApprovalNodeResponse> Nodes);

public sealed record OemTransferDetailResponse(
    OemTransferSummaryResponse Summary,
    string? Description,
    OemTransferRetentionResponse Retention,
    string? ManifestSha256,
    DateTime? ExpiresAt,
    string? ClosedReason,
    DateTime? ClosedAt,
    OemTransferCapabilitiesResponse Capabilities,
    IReadOnlyList<OemTransferFileResponse> Files,
    OemApprovalInfoResponse? Approval);

/// <summary>The file extensions the signed-in side may upload (company: outbound list, vendor: inbound list), lower-case without a dot.</summary>
public sealed record OemUploadRulesResponse(IReadOnlyList<string> AllowedExtensions);

/// <summary>What the signed-in side may do when it starts a send: whether the work order can be skipped when the search finds none.</summary>
public sealed record OemSendOptionsResponse(bool AllowSendWithoutWorkOrder);

public sealed record OemUploadSessionInitResponse(
    string SessionId,
    uint ChunkSize,
    uint TotalChunks,
    IReadOnlyList<uint> UploadedChunks,
    bool Resumed);

public sealed record OemUploadSessionResponse(
    string SessionId,
    string Status,
    uint ChunkSize,
    uint TotalChunks,
    string FileName,
    ulong FileSize,
    IReadOnlyList<uint> UploadedChunks,
    ulong? ResultFileId,
    bool Expired);

public sealed record OemUploadedFileResponse(
    ulong Id,
    ulong TransferId,
    string OriginalName,
    string Ext,
    ulong SizeBytes,
    string Sha256,
    string ValidationStatus,
    string PayloadStatus,
    DateTime CreatedAt);

public sealed record OemFileValidationStatusResponse(ulong Id, string ValidationStatus, string PayloadStatus);

public sealed record OemPendingApprovalResponse(
    ulong TaskId,
    ulong Version,
    ulong TransferId,
    string Title,
    string CompanyName,
    string SenderName,
    string SenderEmployeeNo,
    string NodeName,
    string ApprovalMode,
    DateTime? SentAt,
    DateTime ActivatedAt);

public sealed record OemDownloadSessionResponse(
    string DownloadSessionId,
    string Url,
    DateTime ExpiresAt,
    string Purpose);

public sealed record OemDownloadStatusResponse(
    string DownloadSessionId,
    string Status,
    string Purpose,
    DateTime CreatedAt,
    DateTime? CompletedAt,
    ulong ExpectedSize,
    ulong DeliveredBytes);

public sealed record OemAuditLogResponse(
    ulong Id,
    string Action,
    string ActorRealm,
    ulong? ActorId,
    string? EmployeeNo,
    string? TargetType,
    string? TargetId,
    string? Ip,
    DateTime CreatedAt,
    JsonElement? Detail);
