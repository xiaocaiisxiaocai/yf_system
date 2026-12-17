import http, { type QuietRequestConfig } from '../../api/client'
import type { ApiResponses } from '../../api/types'
import { saveBlob } from '../../utils/saveBlob'
import type { CellEdit } from './sheetMerge'
import type { saveRequestOf } from './sheetDraft'

export type VendorSheet = ApiResponses['GET /outsource/contacts/vendors/{vendorId}/sheet']
export type VendorSheetRow = VendorSheet['rows'][number]
export interface RowDraft {
  project: string
  groupChat: string
  remark: string
  internalNote: string
  internalWindow: string
  internalManager: string
  vendorWindow: string
  vendorManager: string
}

export interface ContactColumn { id: number; name: string; kind: string; sortNo: number }
export interface ContactCell { columnId: number; text: string; mergeUp: boolean; mergeLeft: boolean }
export interface ContactDepartmentRow { id: number; version: number; cells: ContactCell[] }
export interface ContactDepartment {
  id: number
  name: string
  version: number
  internalTitle: string
  vendorTitle: string
  headerNote: string
  vendorHeaderNote: string
  internalColumns: ContactColumn[]
  vendorColumns: ContactColumn[]
  rows: ContactDepartmentRow[]
  orgId?: number | null
  canManage?: boolean
}

/** 响应里没有 departments 时沿用旧表；空数组是一张还没有部门的新表。 */
export const departmentsOf = (sheet: object | null | undefined): ContactDepartment[] | null => {
  if (sheet === null || sheet === undefined || !Object.prototype.hasOwnProperty.call(sheet, 'departments')) return null
  const value = (sheet as { departments?: ContactDepartment[] }).departments
  return Array.isArray(value) ? value : null
}

/** 保存冲突由页面自己载入最新内容并说明，不需要全局错误提示。 */
const quietVersionConflict: QuietRequestConfig = { quietVersionConflict: true }

export const sheetApi = {
  get: async (vendorId: number, signal?: AbortSignal) =>
    (await http.get<ApiResponses['GET /outsource/contacts/vendors/{vendorId}/sheet']>(`/outsource/contacts/vendors/${vendorId}/sheet`, { signal })).data,
  saveHeaderNote: async (vendorId: number, headerNote: string, expectedVersion: number, vendorSide = false) =>
    (await http.put<ApiResponses['PUT /outsource/contacts/vendors/{vendorId}/header-note']>(`/outsource/contacts/vendors/${vendorId}/header-note`, { headerNote, expectedVersion, vendorSide })).data,
  applyCells: async (vendorId: number, edits: CellEdit[]) =>
    (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/cells']>(`/outsource/contacts/vendors/${vendorId}/cells`, { edits })).data,
  copyFrom: async (vendorId: number, body: { sourceVendorId: number; replaceRows: boolean }) =>
    (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/copy']>(`/outsource/contacts/vendors/${vendorId}/copy`, body)).data,
  createRow: async (vendorId: number, draft: RowDraft) =>
    (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/rows']>(`/outsource/contacts/vendors/${vendorId}/rows`, draft)).data,
  deleteRow: async (vendorId: number, row: VendorSheetRow) =>
    (await http.delete<ApiResponses['DELETE /outsource/contacts/vendors/{vendorId}/rows/{id}']>(`/outsource/contacts/vendors/${vendorId}/rows/${row.id}`, { params: { expectedVersion: row.version } })).data,
  duplicateRow: async (vendorId: number, rowId: number) =>
    (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/rows/{id}/duplicate']>(`/outsource/contacts/vendors/${vendorId}/rows/${rowId}/duplicate`, {})).data,
  reorder: async (vendorId: number, rowIds: number[]) =>
    (await http.put<ApiResponses['PUT /outsource/contacts/vendors/{vendorId}/rows/order']>(`/outsource/contacts/vendors/${vendorId}/rows/order`, { rowIds })).data,
  vendors: async () =>
    (await http.get<ApiResponses['GET /outsource/contacts/vendors']>('/outsource/contacts/vendors')).data,
  orgDepartments: async () =>
    (await http.get<{ id: number; name: string }[]>('/outsource/contacts/org-departments')).data,
  createDepartment: async (vendorId: number, orgId: number, expectedSheetVersion: number) =>
    (await http.post<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/departments`, { orgId, expectedSheetVersion })).data,
  updateDepartment: async (vendorId: number, department: ContactDepartment, patch: Partial<Pick<ContactDepartment, 'internalTitle' | 'vendorTitle' | 'headerNote' | 'vendorHeaderNote'>>) =>
    (await http.put<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/departments/${department.id}`, {
      internalTitle: patch.internalTitle ?? department.internalTitle,
      vendorTitle: patch.vendorTitle ?? department.vendorTitle,
      headerNote: patch.headerNote ?? department.headerNote,
      vendorHeaderNote: patch.vendorHeaderNote ?? department.vendorHeaderNote,
      expectedVersion: department.version,
    })).data,
  orderDepartments: async (vendorId: number, departmentIds: number[]) =>
    (await http.put<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/departments/order`, { departmentIds })).data,
  deleteDepartment: async (vendorId: number, departmentId: number, expectedVersion: number, confirm: boolean) =>
    (await http.delete<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/departments/${departmentId}`, { data: { expectedVersion, confirm } })).data,
  createColumn: async (vendorId: number, departmentId: number, side: 'INTERNAL' | 'VENDOR', expectedVersion: number) =>
    (await http.post<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/departments/${departmentId}/columns`, { side, expectedVersion })).data,
  orderColumns: async (vendorId: number, departmentId: number, side: 'INTERNAL' | 'VENDOR', columnIds: number[], expectedVersion: number) =>
    (await http.put<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/departments/${departmentId}/columns/order`, { side, columnIds, expectedVersion })).data,
  renameColumn: async (vendorId: number, columnId: number, name: string, expectedVersion: number) =>
    (await http.put<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/columns/${columnId}`, { name, expectedVersion })).data,
  deleteColumn: async (vendorId: number, columnId: number, expectedVersion: number) =>
    (await http.delete<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/columns/${columnId}`, { data: { expectedVersion, confirm: true } })).data,
  createDepartmentRow: async (vendorId: number, departmentId: number, project: string) =>
    (await http.post<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/departments/${departmentId}/rows`, { project })).data,
  /**
   * 编辑 → 保存：一次提交整个编辑期间的修改（服务端一个事务内按顺序重放，任一步失败则全部不写）。
   * 版本冲突不弹全局提示：页面会载入最新内容、重放修改并给出自己的说明。
   */
  saveSheet: async (vendorId: number, body: ReturnType<typeof saveRequestOf>) =>
    (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/save']>(`/outsource/contacts/vendors/${vendorId}/save`, body,
      quietVersionConflict)).data,
  saveColumnCells: async (vendorId: number, edits: { rowId: number; columnId: number; expectedVersion: number; text?: string; merge?: boolean }[]) =>
    (await http.post<VendorSheet>(`/outsource/contacts/vendors/${vendorId}/cells`, { edits })).data,
  copyTo: async (vendorId: number, targetVendorIds: number[], mode: 'replace' | 'fillMissing') =>
    (await http.post<{ copiedVendorIds: number[] }>(`/outsource/contacts/vendors/${vendorId}/copy-to`, { targetVendorIds, mode })).data,
  exportSheet: async (vendorId: number, vendorName: string) => {
    const response = await http.get<ApiResponses['GET /outsource/contacts/vendors/{vendorId}/export']>(`/outsource/contacts/vendors/${vendorId}/export`, { responseType: 'blob', timeout: 0 })
    saveBlob(response.data as Blob, `对接联络表_${vendorName}.xlsx`)
  },
}

export const draftOf = (project = ''): RowDraft => ({
  project, groupChat: '', remark: '', internalNote: '', internalWindow: '', internalManager: '', vendorWindow: '', vendorManager: '',
})
