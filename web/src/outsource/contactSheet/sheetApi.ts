import http from '../../api/client'
import type { ApiResponses } from '../../api/types'
import { saveBlob } from '../../utils/saveBlob'
import type { CellEdit } from './sheetMerge'

export type VendorSheet = ApiResponses['GET /outsource/contacts/vendors/{vendorId}/sheet']
export type VendorSheetRow = VendorSheet['rows'][number]
export type ContactPerson = ApiResponses['GET /outsource/contacts/people']['people'][number]
export type PersonReference = ApiResponses['GET /outsource/contacts/people/{id}/references'][number]
export type SlotKey = 'internalWindow' | 'internalManager' | 'vendorWindow' | 'vendorManager'
export interface RowDraft {
  project: string
  groupChat: string
  remark: string
  internalNote: string
  internalWindow: number[]
  internalManager: number[]
  vendorWindow: number[]
  vendorManager: number[]
}

export const sheetApi = {
  get: async (vendorId: number, signal?: AbortSignal) =>
    (await http.get<ApiResponses['GET /outsource/contacts/vendors/{vendorId}/sheet']>(`/outsource/contacts/vendors/${vendorId}/sheet`, { signal })).data,
  saveHandoff: async (vendorId: number, handoffText: string, expectedVersion: number) =>
    (await http.put<ApiResponses['PUT /outsource/contacts/vendors/{vendorId}/handoff']>(`/outsource/contacts/vendors/${vendorId}/handoff`, { handoffText, expectedVersion })).data,
  saveHeaderNote: async (vendorId: number, headerNote: string, expectedVersion: number) =>
    (await http.put<ApiResponses['PUT /outsource/contacts/vendors/{vendorId}/header-note']>(`/outsource/contacts/vendors/${vendorId}/header-note`, { headerNote, expectedVersion })).data,
  applyCells: async (vendorId: number, edits: CellEdit[]) =>
    (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/cells']>(`/outsource/contacts/vendors/${vendorId}/cells`, { edits })).data,
  copyFrom: async (vendorId: number, body: { sourceVendorId: number; includeRows: boolean; includeHandoff: boolean; replaceRows: boolean }) =>
    (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/copy']>(`/outsource/contacts/vendors/${vendorId}/copy`, body)).data,
  createRow: async (vendorId: number, draft: RowDraft) =>
    (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/rows']>(`/outsource/contacts/vendors/${vendorId}/rows`, draft)).data,
  deleteRow: async (vendorId: number, row: VendorSheetRow) =>
    (await http.delete<ApiResponses['DELETE /outsource/contacts/vendors/{vendorId}/rows/{id}']>(`/outsource/contacts/vendors/${vendorId}/rows/${row.id}`, { params: { expectedVersion: row.version } })).data,
  duplicateRow: async (vendorId: number, rowId: number) =>
    (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/rows/{id}/duplicate']>(`/outsource/contacts/vendors/${vendorId}/rows/${rowId}/duplicate`, {})).data,
  reorder: async (vendorId: number, rowIds: number[]) =>
    (await http.put<ApiResponses['PUT /outsource/contacts/vendors/{vendorId}/rows/order']>(`/outsource/contacts/vendors/${vendorId}/rows/order`, { rowIds })).data,
  people: async (vendorId: number) => {
    const [internal, vendor] = await Promise.all([
      http.get<ApiResponses['GET /outsource/contacts/people']>('/outsource/contacts/people', { params: { scopeType: 'INTERNAL' } }),
      http.get<ApiResponses['GET /outsource/contacts/people']>('/outsource/contacts/people', { params: { scopeType: 'VENDOR', vendorId } }),
    ])
    return { people: [...internal.data.people, ...vendor.data.people], vendors: internal.data.vendors }
  },
  references: async (personId: number) =>
    (await http.get<ApiResponses['GET /outsource/contacts/people/{id}/references']>(`/outsource/contacts/people/${personId}/references`)).data,
  savePerson: async (id: number | null, body: Record<string, unknown>) => id === null
    ? (await http.post<ApiResponses['POST /outsource/contacts/people']>('/outsource/contacts/people', body)).data
    : (await http.put<ApiResponses['PUT /outsource/contacts/people/{id}']>(`/outsource/contacts/people/${id}`, body)).data,
  setPersonStatus: async (id: number, status: 'ACTIVE' | 'DISABLED') =>
    (await http.put<ApiResponses['PUT /outsource/contacts/people/{id}/status']>(`/outsource/contacts/people/${id}/status`, { status })).data,
  exportSheet: async (vendorId: number, vendorName: string) => {
    const response = await http.get<ApiResponses['GET /outsource/contacts/vendors/{vendorId}/export']>(`/outsource/contacts/vendors/${vendorId}/export`, { responseType: 'blob', timeout: 0 })
    saveBlob(response.data as Blob, `对接联络表_${vendorName}.xlsx`)
  },
}

export const draftOf = (row?: VendorSheetRow): RowDraft => ({
  project: row?.project ?? '', groupChat: row?.groupChat ?? '', remark: row?.remark ?? '', internalNote: row?.internalNote ?? '',
  internalWindow: row?.internalWindow.map((p) => p.personId) ?? [], internalManager: row?.internalManager.map((p) => p.personId) ?? [],
  vendorWindow: row?.vendorWindow.map((p) => p.personId) ?? [], vendorManager: row?.vendorManager.map((p) => p.personId) ?? [],
})
