using System.Text.Json.Serialization;

namespace Yf.Api.Modules.Outsource;

internal static class ContactPersonScopes
{
    internal const string Internal = "INTERNAL";
    internal const string Vendor = "VENDOR";
    internal static bool IsValid(string? value) => value is Internal or Vendor;
}

internal static class ContactPersonKinds
{
    internal const string Person = "PERSON";
    /// <summary>A department or role without a fixed contact: it can be referenced like a person, the phone is optional.</summary>
    internal const string Department = "DEPARTMENT";
    internal static bool IsValid(string? value) => value is Person or Department;
}

/// <summary>The four people slots of a contact row: 内部 窗口/主管, 厂商 窗口/主管.</summary>
internal static class ContactSlots
{
    internal const string InternalWindow = "INTERNAL_WINDOW";
    internal const string InternalManager = "INTERNAL_MANAGER";
    internal const string VendorWindow = "VENDOR_WINDOW";
    internal const string VendorManager = "VENDOR_MANAGER";
    internal static readonly string[] All = [InternalWindow, InternalManager, VendorWindow, VendorManager];
    internal static bool IsVendorSide(string slot) => slot is VendorWindow or VendorManager;
}

/// <summary>The editable columns of a contact row; <see cref="Bit"/> is the position in <c>merge_up</c> (cell merged with the cell above).</summary>
internal static class ContactCells
{
    internal static readonly string[] Fields =
        ["project", "internalWindow", "internalManager", "groupChat", "vendorWindow", "vendorManager", "remark", "internalNote"];
    internal static bool IsKnown(string field) => Array.IndexOf(Fields, field) >= 0;
    internal static int Bit(string field) => 1 << Array.IndexOf(Fields, field);
    internal static bool IsText(string field) => field is "project" or "groupChat" or "remark" or "internalNote";
    /// <summary>Text columns merge automatically when a row repeats the cell above; people columns only merge when asked to.</summary>
    internal static readonly int AutoMergeBits = Bit("project") | Bit("groupChat") | Bit("remark") | Bit("internalNote");
    /// <summary>Bits that survive copying another vendor's sheet: the internal side only.</summary>
    internal static readonly int InternalBits = Bit("project") | Bit("internalWindow") | Bit("internalManager") | Bit("groupChat") | Bit("internalNote");
    internal static readonly int AllBits = (1 << Fields.Length) - 1;
    internal static string? SlotOf(string field) => field switch
    {
        "internalWindow" => ContactSlots.InternalWindow,
        "internalManager" => ContactSlots.InternalManager,
        "vendorWindow" => ContactSlots.VendorWindow,
        "vendorManager" => ContactSlots.VendorManager,
        _ => null,
    };
}

public sealed record OutsourceContactPersonResponse(
    ulong Id,
    string ScopeType,
    ulong? VendorId,
    string? VendorName,
    ulong? UserId,
    string? UserEmployeeNo,
    string? UserRealName,
    string Kind,
    string Name,
    string Phone,
    string? Email,
    string? Wechat,
    string? TitleHint,
    string Status,
    DateTime UpdatedAt);

public sealed record OutsourceContactVendorOption(ulong Id, string Name, string Status);

public sealed record OutsourceContactUserOption(ulong Id, string EmployeeNo, string RealName, string? Email);

public sealed record OutsourceContactPeopleResponse(
    OutsourceContactPersonResponse[] People,
    OutsourceContactVendorOption[] Vendors);

/// <summary>Where a person is used: which vendor's sheet, which project row and which slot.</summary>
public sealed record OutsourceContactPersonReferenceResponse(
    ulong RowId,
    ulong VendorId,
    string VendorName,
    string Project,
    string Slot);

public sealed record OutsourceSheetPersonResponse(
    ulong PersonId,
    string Kind,
    string Name,
    string Phone,
    string? Email,
    string? Wechat,
    string ScopeType,
    string Status);

public sealed record OutsourceSheetRowResponse(
    ulong Id,
    int SortNo,
    string Project,
    string InternalNote,
    string GroupChat,
    string Remark,
    uint Version,
    int MergeUp,
    OutsourceSheetPersonResponse[] InternalWindow,
    OutsourceSheetPersonResponse[] InternalManager,
    OutsourceSheetPersonResponse[] VendorWindow,
    OutsourceSheetPersonResponse[] VendorManager);

public sealed record OutsourceVendorSheetResponse(
    ulong VendorId,
    string VendorName,
    string HandoffText,
    string HeaderNote,
    uint HandoffVersion,
    OutsourceSheetRowResponse[] Rows,
    bool CanManage);

public sealed record OutsourceSheetRowUpsert(
    string? Project,
    string? InternalNote = null,
    string? GroupChat = null,
    string? Remark = null,
    ulong[]? InternalWindow = null,
    ulong[]? InternalManager = null,
    ulong[]? VendorWindow = null,
    ulong[]? VendorManager = null,
    uint? ExpectedVersion = null);

public sealed record OutsourceSheetHandoffUpdate(string? HandoffText, uint? ExpectedVersion = null);

public sealed record OutsourceSheetHeaderNoteUpdate(string? HeaderNote, uint? ExpectedVersion = null);

/// <summary>
/// One cell change from the spreadsheet view. <paramref name="Text"/> sets a text cell, or the people of a people cell (the exported
/// text format; people are matched by name, new ones are created). <paramref name="PersonIds"/> sets a people cell by id (used when
/// merging cells). <paramref name="Merge"/> sets or clears "merged with the cell above"; when omitted a text cell merges
/// automatically if it repeats the cell above.
/// </summary>
public sealed record OutsourceCellEdit(
    ulong RowId,
    uint ExpectedVersion,
    string? Field,
    string? Text = null,
    ulong[]? PersonIds = null,
    bool? Merge = null);

public sealed record OutsourceCellEditRequest(OutsourceCellEdit[]? Edits);

public sealed record OutsourceSheetRowOrderRequest(ulong[]? RowIds);

/// <summary>Copy another vendor's sheet: its rows (internal side only; vendor-side people and remark are specific to a vendor) and/or its 串接工作 text.</summary>
public sealed record OutsourceSheetCopyRequest(
    ulong SourceVendorId,
    bool IncludeRows = true,
    bool IncludeHandoff = true,
    bool ReplaceRows = false);

public sealed record OutsourceContactPersonUpsert(
    string? ScopeType,
    ulong? VendorId = null,
    ulong? UserId = null,
    string? Name = null,
    string? Phone = null,
    string? Email = null,
    string? TitleHint = null,
    string? Kind = null,
    string? Wechat = null);

public sealed record OutsourceContactHandoverRequest(
    ulong TargetPersonId,
    ulong[]? RowIds = null);

public sealed record OutsourceContactHandoverResponse(int ReplacedCount);

/// <summary>The vendor portal view: the vendor's own sheet only; no internal ids or employee numbers.</summary>
public sealed record OemSheetPersonResponse(
    string Kind, string Name, string Phone, string? Email, string? Wechat);

public sealed record OemSheetRowResponse(
    ulong Id,
    string Project,
    string GroupChat,
    string Remark,
    int MergeUp,
    OemSheetPersonResponse[] InternalWindow,
    OemSheetPersonResponse[] InternalManager,
    OemSheetPersonResponse[] VendorWindow,
    OemSheetPersonResponse[] VendorManager);

public sealed record OemContactSheetResponse(string VendorName, string HandoffText, string HeaderNote, OemSheetRowResponse[] Rows);

/// <summary>One sheet row of an Excel import: the people columns still hold the exported text (name, 电话：, 邮箱：, 微信：).</summary>
public sealed record OutsourceSheetImportRow(
    int RowNumber,
    string? Project,
    string? InternalWindow = null,
    string? InternalManager = null,
    string? GroupChat = null,
    string? Remark = null,
    string? InternalNote = null,
    string? VendorWindow = null,
    string? VendorManager = null,
    int MergeUp = 0);

/// <summary>An Excel import into one vendor's sheet: the rows are appended (or replace the current rows); a non-empty 串接工作 or 表头说明 overwrites the stored text.</summary>
public sealed record OutsourceSheetImportRequest(
    OutsourceSheetImportRow[]? Rows,
    string? HandoffText = null,
    bool ReplaceRows = false,
    string? HeaderNote = null);

public sealed record OutsourceSheetImportPreviewRow(int RowNumber, string Project, string Status, string? Message, string Detail);

public sealed record OutsourceSheetImportPreviewResponse(int Ready, int Skipped, int Invalid, OutsourceSheetImportPreviewRow[] Rows);
