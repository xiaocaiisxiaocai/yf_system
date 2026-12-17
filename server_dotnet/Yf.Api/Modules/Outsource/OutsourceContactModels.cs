using System.Text.Json.Serialization;

namespace Yf.Api.Modules.Outsource;

/// <summary>The editable columns of a contact row; <see cref="Bit"/> is the position in <c>merge_up</c> (cell merged with the cell above).</summary>
internal static class ContactCells
{
    internal static readonly string[] Fields =
        ["project", "internalWindow", "internalManager", "groupChat", "vendorWindow", "vendorManager", "remark", "internalNote", "vendorProject", "handoff"];
    internal static bool IsKnown(string field) => Array.IndexOf(Fields, field) >= 0;
    internal static int Bit(string field) => 1 << Array.IndexOf(Fields, field);
    internal static bool IsPeople(string field) => field is "internalWindow" or "internalManager" or "vendorWindow" or "vendorManager";
    /// <summary>These columns merge automatically when a row repeats the cell above; the people columns only merge when asked to.</summary>
    internal static readonly int AutoMergeBits = Bit("project") | Bit("groupChat") | Bit("remark") | Bit("internalNote") | Bit("vendorProject") | Bit("handoff");
    /// <summary>Bits that survive copying another vendor's sheet: the internal side only.</summary>
    internal static readonly int InternalBits = Bit("project") | Bit("internalWindow") | Bit("internalManager") | Bit("groupChat") | Bit("internalNote") | Bit("handoff");
    internal static readonly int AllBits = (1 << Fields.Length) - 1;
}

public sealed record OutsourceContactVendorOption(ulong Id, string Name, string Status);

public sealed record OutsourceSheetRowResponse(
    ulong Id,
    int SortNo,
    string Project,
    string InternalNote,
    string GroupChat,
    string Remark,
    uint Version,
    int MergeUp,
    string InternalWindow,
    string InternalManager,
    string VendorWindow,
    string VendorManager,
    string VendorProject,
    string Handoff);

public sealed record OutsourceContactColumnResponse(ulong Id, string Name, string Kind, int SortNo);

public sealed record OutsourceContactCellResponse(ulong ColumnId, string Text, bool MergeUp, bool MergeLeft = false);

public sealed record OutsourceContactDepartmentRowResponse(ulong Id, uint Version, OutsourceContactCellResponse[] Cells);

public sealed record OutsourceContactDepartmentResponse(
    ulong Id,
    string Name,
    uint Version,
    string InternalTitle,
    string VendorTitle,
    string HeaderNote,
    string VendorHeaderNote,
    OutsourceContactColumnResponse[] InternalColumns,
    OutsourceContactColumnResponse[] VendorColumns,
    OutsourceContactDepartmentRowResponse[] Rows,
    ulong? OrgId = null,
    bool CanManage = false);

public sealed record OutsourceVendorSheetResponse(
    ulong VendorId,
    string VendorName,
    string HeaderNote,
    string VendorHeaderNote,
    uint Version,
    OutsourceSheetRowResponse[] Rows,
    bool CanManage,
    OutsourceContactDepartmentResponse[] Departments);

public sealed record OutsourceSheetRowUpsert(
    string? Project,
    string? InternalNote = null,
    string? GroupChat = null,
    string? Remark = null,
    string? InternalWindow = null,
    string? InternalManager = null,
    string? VendorWindow = null,
    string? VendorManager = null,
    uint? ExpectedVersion = null,
    string? VendorProject = null,
    string? Handoff = null);

public sealed record OutsourceSheetHeaderNoteUpdate(string? HeaderNote, uint? ExpectedVersion = null, bool VendorSide = false, ulong? DepartmentId = null);

/// <summary>Adds an organisation department (<c>departments.kind = DEPARTMENT</c>) to a vendor's sheet; the name is the organisation's.</summary>
public sealed record OutsourceDepartmentCreate(ulong? OrgId, uint? ExpectedSheetVersion);

/// <summary>The organisation departments the caller may add to a vendor's sheet (all of them for an administrator, otherwise their own).</summary>
public sealed record OutsourceContactOrgOption(ulong Id, string Name);

public sealed record OutsourceDepartmentUpdate(
    string? InternalTitle,
    string? VendorTitle,
    string? HeaderNote,
    string? VendorHeaderNote,
    uint? ExpectedVersion);

public sealed record OutsourceDepartmentOrder(ulong[]? DepartmentIds);

public sealed record OutsourceDepartmentDelete(uint? ExpectedVersion, bool Confirm = false);

public sealed record OutsourceColumnCreate(string? Side, uint? ExpectedVersion);

public sealed record OutsourceColumnRename(string? Name, uint? ExpectedVersion);

public sealed record OutsourceColumnOrder(string? Side, ulong[]? ColumnIds, uint? ExpectedVersion);

public sealed record OutsourceColumnDelete(uint? ExpectedVersion, bool Confirm = false);

/// <summary>
/// One cell change from the spreadsheet view. <paramref name="Text"/> sets the cell's text. <paramref name="Merge"/> sets or clears
/// "merged with the cell above"; when omitted a text cell merges automatically if it repeats the cell above.
/// </summary>
public sealed record OutsourceCellEdit(
    ulong RowId,
    uint ExpectedVersion,
    string? Field,
    string? Text = null,
    bool? Merge = null,
    ulong? ColumnId = null,
    bool? MergeLeft = null);

public sealed record OutsourceDepartmentRowCreate(string? Project);

/// <summary>
/// 编辑 → 保存: every change of one editing session, replayed in order in one transaction. Existing departments, columns and rows are
/// referred to by their id; new ones by the negative temporary id the step that creates them gives in
/// <see cref="OutsourceSheetSaveOperation.NewId"/> (or <see cref="OutsourceSheetSaveOperation.NewColumnIds"/> for a new department's
/// standard columns). <paramref name="Departments"/> and <paramref name="Rows"/> are the versions the page started from; every existing
/// department or row a versioned step changes must be listed. <paramref name="ExpectedSheetVersion"/> is required when a department is added.
/// </summary>
public sealed record OutsourceSheetSaveRequest(
    uint? ExpectedSheetVersion,
    OutsourceSheetSaveVersion[]? Departments,
    OutsourceSheetSaveVersion[]? Rows,
    OutsourceSheetSaveOperation[]? Operations);

/// <summary>The version a department or row had when the page started editing.</summary>
public sealed record OutsourceSheetSaveVersion(ulong Id, uint Version);

/// <summary>
/// One step of a save. <paramref name="Kind"/>: addDepartment (OrgId, NewId, NewColumnIds), updateDepartment (DepartmentId, the two
/// titles and notes), orderDepartments (Order), deleteDepartment (DepartmentId), addColumn (DepartmentId, Side, NewId), renameColumn
/// (ColumnId, Name), orderColumns (DepartmentId, Side, Order), deleteColumn (ColumnId), addRow (DepartmentId, Project, NewId),
/// deleteRow (RowId) or cells (Cells).
/// </summary>
public sealed record OutsourceSheetSaveOperation(
    string? Kind,
    long? DepartmentId = null,
    long? ColumnId = null,
    long? RowId = null,
    long? NewId = null,
    long[]? NewColumnIds = null,
    ulong? OrgId = null,
    string? Side = null,
    string? Name = null,
    string? Project = null,
    long[]? Order = null,
    string? InternalTitle = null,
    string? VendorTitle = null,
    string? HeaderNote = null,
    string? VendorHeaderNote = null,
    OutsourceSheetSaveCell[]? Cells = null);

/// <summary>One cell of a <c>cells</c> step: the same text and merge marks as <see cref="OutsourceCellEdit"/>, by row and column id.</summary>
public sealed record OutsourceSheetSaveCell(long RowId, long ColumnId, string? Text = null, bool? Merge = null, bool? MergeLeft = null);

public sealed record OutsourceCellEditRequest(OutsourceCellEdit[]? Edits);

public sealed record OutsourceSheetRowOrderRequest(ulong[]? RowIds);

/// <summary>Copy another vendor's sheet: its rows (internal side only; vendor-side people and remark are specific to a vendor) and/or its 串接工作 text.</summary>
public sealed record OutsourceSheetCopyRequest(
    ulong SourceVendorId,
    bool ReplaceRows = false);

public sealed record OutsourceSheetCopyToRequest(ulong[]? TargetVendorIds, string? Mode);

public sealed record OutsourceSheetCopyToResponse(ulong[] CopiedVendorIds);

/// <summary>The vendor portal view: the vendor's own sheet only; no internal ids or employee numbers.</summary>
public sealed record OemSheetRowResponse(
    ulong Id,
    string Project,
    string GroupChat,
    string Remark,
    int MergeUp,
    string InternalWindow,
    string InternalManager,
    string VendorWindow,
    string VendorManager,
    string VendorProject,
    uint Version,
    string Handoff);

/// <summary>Vendor portal: set the vendor-side project name of one or more rows (a merged cell covers several), each with its row version.</summary>
public sealed record OemVendorProjectEdit(ulong RowId, uint ExpectedVersion);

public sealed record OemVendorProjectUpdate(OemVendorProjectEdit[]? Rows, string? VendorProject, ulong? ColumnId = null);

public sealed record OemContactSheetResponse(
    string VendorName, string HeaderNote, string VendorHeaderNote, uint Version, OemSheetRowResponse[] Rows,
    OutsourceContactDepartmentResponse[] Departments);

/// <summary>One sheet row of an Excel import; the people columns hold the exported text (name, 电话：, 邮箱：, 微信：).</summary>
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
    int MergeUp = 0,
    string? VendorProject = null,
    string? Handoff = null);

/// <summary>An Excel import into one vendor's sheet: the rows are appended (or replace the current rows); a non-empty 串接工作 or 表头说明 overwrites the stored text.</summary>
public sealed record OutsourceContactImportSheet(
    string? Name,
    string[]? Headers,
    string? HeaderNote,
    string? VendorHeaderNote,
    string[][]? Rows);

public sealed record OutsourceSheetImportRequest(
    OutsourceSheetImportRow[]? Rows,
    bool ReplaceRows = false,
    string? HeaderNote = null,
    OutsourceContactImportSheet[]? Sheets = null);

public sealed record OutsourceSheetImportPreviewRow(int RowNumber, string Project, string Status, string? Message, string Detail);

public sealed record OutsourceSheetImportPreviewResponse(int Ready, int Skipped, int Invalid, OutsourceSheetImportPreviewRow[] Rows);
