import http from '../../../api/client'
import { type PageResp } from '../../../api/types'
import type { ApiResponses } from '../../../api/types'
import type { DepartmentTreeNode as ApiDepartmentTreeNode, UserBatchUpdate, UserResponse } from '../../../api/generated/api-types'

export const NETWORK_SCOPE_LABELS = { INTERNAL_ONLY: '仅内网', ANY: '内外网均可' } as const
export type NetworkScope = keyof typeof NETWORK_SCOPE_LABELS & UserResponse['networkScope']

export interface UserRow {
  id: number
  employeeNo: string
  realName: string
  email: string
  departmentName?: string | null
  departmentId?: number | null
  roleId?: number | null
  roleName?: string | null
  /** 旧接口兼容字段，待外部消费者完成迁移后移除。 */
  roleIds?: number[]
  roleNames?: string[]
  status: 'ACTIVE' | 'DISABLED'
  networkScope: NetworkScope
  mustChangePassword?: boolean
  lastLoginAt?: string | null
  createdAt: string
}

export interface RoleOpt {
  id: number
  name: string
}

export const EMPTY_ROLE_OPTIONS: RoleOpt[] = []

export const MAX_BATCH_USERS = 100
export const BATCH_EDIT_LABELS = { roleId: '更换角色', networkScope: '设置访问范围', departmentId: '调整组织' } as const
export type BatchEditField = keyof typeof BATCH_EDIT_LABELS
export type BatchChanges = Omit<UserBatchUpdate, 'userIds'>

// Department tree from the API, with kind narrowed to the fixed three-level hierarchy.
export type DeptNode = Omit<ApiDepartmentTreeNode, 'kind' | 'children'> & {
  kind: 'DIVISION' | 'DEPARTMENT' | 'SECTION'
  children: DeptNode[]
}

export const ORG_KIND_LABEL = { DIVISION: '事业部', DEPARTMENT: '部门', SECTION: '课别' } as const
// 数据范围与动作权限分开：管理员在这里按人覆盖角色默认值，不需要新增权限点或改代码。
export const SCOPE_DOMAINS = [
  { domain: 'project', label: '项目范围' },
  { domain: 'oem_transfer', label: 'ODM/OEMA 传递单范围' },
  { domain: 'announcement', label: '公告管理范围' },
] as const
export const SCOPE_LABELS: Record<string, string> = {
  SELF: '仅本人', ORG: '本组织及下级', ALL: '全部',
}

export interface DepartmentSectionOption { id: number; name: string; active: boolean; kind: string }

export interface DeptTreeData { key: string; title: string; value: string; disabled?: boolean; children?: DeptTreeData[] }
export function toTreeData(
  nodes: DeptNode[],
  options: { disableInactive?: boolean; allowedInactiveId?: number | null; parentActive?: boolean } = {},
): DeptTreeData[] {
  const { disableInactive = false, allowedInactiveId = null, parentActive = true } = options
  return nodes.map((n) => {
    const active = parentActive && n.status === 'ACTIVE'
    const baseTitle = n.kind && ORG_KIND_LABEL[n.kind] ? `${n.name}（${ORG_KIND_LABEL[n.kind]}）` : n.name
    const title = active ? baseTitle : `${baseTitle}（已停用）`
    return {
      key: String(n.id),
      title,
      value: String(n.id),
      disabled: disableInactive && !active && n.id !== allowedInactiveId,
      children: n.children && n.children.length
        ? toTreeData(n.children, { disableInactive, allowedInactiveId, parentActive: active })
        : undefined,
    }
  })
}

export function departmentSections(nodes: DeptNode[], parentActive = true): DepartmentSectionOption[] {
  return nodes.flatMap(node => {
    const active = parentActive && node.status === 'ACTIVE'
    return [
      { id: node.id, name: node.name, active, kind: node.kind },
      ...departmentSections(node.children, active),
    ]
  })
}

/** 组织树搜索按显示名称匹配（Arco 默认匹配节点 value，即编号）。 */
export const filterTreeNodeByTitle = (input: string, node: { props?: { title?: unknown } }) =>
  String(node.props?.title ?? '').toLowerCase().includes(input.trim().toLowerCase())

export async function fetchAllUsers(query: { keyword?: string; departmentId?: number; status?: string } = {}): Promise<UserRow[]> {
  const pageSize = 100
  const first = await http.get<ApiResponses['GET /admin/users']>('/admin/users', { params: { ...query, page: 1, pageSize } })
  const firstPage = first.data as PageResp<UserRow>
  const users = [...firstPage.list]
  const pages = Math.ceil(firstPage.total / pageSize)
  for (let pageIndex = 2; pageIndex <= pages; pageIndex++) {
    const response = await http.get<ApiResponses['GET /admin/users']>('/admin/users', {
      params: { ...query, page: pageIndex, pageSize },
    })
    users.push(...(response.data as PageResp<UserRow>).list)
  }
  return users
}

export function isAuthorizationError(error: unknown): boolean {
  if (!error || typeof error !== 'object') return false
  const candidate = error as { status?: unknown; response?: { status?: unknown } }
  const status = candidate.response?.status ?? candidate.status
  return status === 401 || status === 403
}
