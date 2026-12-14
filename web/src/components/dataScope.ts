import type { DataScopeResponse } from '../api/generated/api-types'

/** 数据范围与动作权限分开：范围只决定看得到谁的记录；“与我相关”的记录总是可见。 */
export const SCOPE_DOMAINS = [
  { domain: 'project', label: '项目范围', mine: '我负责的项目' },
  { domain: 'oem_transfer', label: 'ODM/OEMA 传递单范围', mine: '我发送、审批过或通知到我的传递单' },
  { domain: 'announcement', label: '公告管理范围', mine: '我发布的公告' },
] as const

export const SCOPE_LABELS: Record<string, string> = {
  SELF: '仅与我相关', ORG: '本组织及下级', ORGS: '指定组织', ALL: '全部',
}

export interface ScopeDraft { scope: string; orgIds: number[] }

export const draftOf = (row: DataScopeResponse): ScopeDraft => ({ scope: row.localScope ?? '', orgIds: row.localOrgIds ?? [] })

export const draftsOf = (rows: DataScopeResponse[]): Record<string, ScopeDraft> =>
  Object.fromEntries(rows.map((row) => [row.domain, draftOf(row)]))

const EMPTY: ScopeDraft = { scope: '', orgIds: [] }

export const sameScope = (a: ScopeDraft = EMPTY, b: ScopeDraft = EMPTY) =>
  a.scope === b.scope && (a.scope !== 'ORGS' || (a.orgIds.length === b.orgIds.length && a.orgIds.every((id) => b.orgIds.includes(id))))

export const scopePayload = (domain: string, draft: ScopeDraft = EMPTY) =>
  ({ domain, scope: draft.scope || null, ...(draft.scope === 'ORGS' ? { orgIds: draft.orgIds } : {}) })
