import type { DataScopeResponse } from '../api/generated/api-types'

/** 业务动作和记录范围分别判定。 */
export const SCOPE_DOMAINS = [
  { domain: 'project', label: '可查看的项目', help: '本人负责的项目，以及按项目课别或负责人所属组织匹配的项目。可见不代表可以编辑。' },
  { domain: 'oem_transfer', label: '可查看的传递单', help: '按发送人或通知接收人的组织扩大可见范围。审批任务另看审批权限和任务状态，列表不含草稿。' },
  { domain: 'announcement', label: '可管理的公告', help: '按发布部门匹配，影响置顶和阅读统计。指定组织请选部门或事业部，下架限发布人。' },
] as const

export const SCOPE_LABELS: Record<string, string> = {
  SELF: '仅与我相关', ORG: '本组织及下级', ORGS: '指定组织', ALL: '全部',
}

/** 问号里的说明；角色默认值另外说明“未设置”时的结果。 */
export function scopeHelp(domain: (typeof SCOPE_DOMAINS)[number]['domain'], forRole: boolean) {
  const { help } = SCOPE_DOMAINS.find((item) => item.domain === domain)!
  const unset = domain === 'announcement'
    ? '未设置时，有公告管理权限的账号按所属部门管理。'
    : '未设置时组织主管按所辖组织扩大；选“仅与我相关”则主管也只看与本人相关的记录。'
  return `${help}本组织含兼管组织，指定组织含下级。${forRole ? `成员可单独覆盖。${unset}` : ''}`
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
