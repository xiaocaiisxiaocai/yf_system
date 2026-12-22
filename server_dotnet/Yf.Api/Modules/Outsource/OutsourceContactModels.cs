using System.Text.Json.Serialization;

namespace Yf.Api.Modules.Outsource;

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

/// <summary>Vendor portal: the vendor's own header note, of one department when <paramref name="DepartmentId"/> is given.</summary>
public sealed record OutsourceSheetHeaderNoteUpdate(string? HeaderNote, uint? ExpectedVersion = null, ulong? DepartmentId = null);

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
    ulong? ColumnId,
    string? Text = null,
    bool? Merge = null,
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

/// <summary>One worksheet of an Excel import: a department's columns and rows; it replaces that department's rows and header notes.</summary>
public sealed record OutsourceContactImportSheet(
    string? Name,
    string[]? Headers,
    string? HeaderNote,
    string? VendorHeaderNote,
    string[][]? Rows);

public sealed record OutsourceSheetImportRequest(OutsourceContactImportSheet[]? Sheets);

public sealed record OutsourceSheetImportPreviewRow(int RowNumber, string Project, string Status, string? Message, string Detail);

public sealed record OutsourceSheetImportPreviewResponse(int Ready, int Skipped, int Invalid, OutsourceSheetImportPreviewRow[] Rows);
