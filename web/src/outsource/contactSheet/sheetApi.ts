import http from '../../api/client'
import type { ApiResponses } from '../../api/types'
import { saveBlob } from '../../utils/saveBlob'
import type { CellEdit } from './sheetMerge'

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
  exportSheet: async (vendorId: number, vendorName: string) => {
    const response = await http.get<ApiResponses['GET /outsource/contacts/vendors/{vendorId}/export']>(`/outsource/contacts/vendors/${vendorId}/export`, { responseType: 'blob', timeout: 0 })
    saveBlob(response.data as Blob, `对接联络表_${vendorName}.xlsx`)
  },
}

export const draftOf = (project = ''): RowDraft => ({
  project, groupChat: '', remark: '', internalNote: '', internalWindow: '', internalManager: '', vendorWindow: '', vendorManager: '',
})
