import type { DataScopeResponse } from '../api/generated/api-types'

/** 数据范围与动作权限分开：范围只决定看得到谁的记录；“与我相关”的记录总是可见。 */
export const SCOPE_DOMAINS = [
  { domain: 'project', label: '可查看的项目', mine: '我负责的项目', help: '决定看得到哪些项目，不代表能修改别人的。' },
  { domain: 'oem_transfer', label: '可查看的传递单', mine: '我发送、审批过或通知到我的传递单', help: '决定看得到哪些传递单。' },
  { domain: 'announcement', label: '可管理的公告', mine: '我发布的公告', help: '决定能管理哪些部门的公告。' },
] as const

export const SCOPE_LABELS: Record<string, string> = {
  SELF: '仅与我相关', ORG: '本组织及下级', ORGS: '指定组织', ALL: '全部',
}

/** 问号里的说明；角色默认值另外说明“未设置”时的结果。 */
export function scopeHelp(domain: (typeof SCOPE_DOMAINS)[number]['domain'], forRole: boolean) {
  const { help, mine } = SCOPE_DOMAINS.find((item) => item.domain === domain)!
  const unset = domain === 'announcement'
    ? '未设置时，有公告管理权限的账号按所属部门管理。'
    : '未设置时组织主管按所辖组织扩大；选“仅与我相关”则主管也只看与本人相关的记录。'
  return `${help}总是可见：${mine}。${forRole ? `成员的默认值，可在用户上单独覆盖。${unset}` : ''}`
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
