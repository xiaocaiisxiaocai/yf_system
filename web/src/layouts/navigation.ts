import { ANNOUNCEMENT_CENTER_PERMISSIONS } from '../announcements/announcementPermissions'
import { OEM_UI_ENABLED } from '../features'
import { oemHome } from '../oem/oemNavigation'
import { outsourceHome } from '../outsource/outsourceNavigation'

export const WORK_ORDER_TITLE = 'ODM/OEM工令协作'
export const WORK_ORDER_SHORT_TITLE = '工令协作'

interface NavigationGrants {
  permissions: readonly string[]
  user: { userType: string } | null
}

// Single source of the collaboration pages' access rules: menu visibility, the default landing page and the
// route guards in App.tsx (via pageGuard) all read this list, so a page cannot be visible but forbidden or vice versa.
// A page opens to anyone holding one of its permissions; there is no separate menu grant.
export const COLLABORATION_PAGES = [
  { code: 'dashboard', path: '/', label: '工作台', anyPermission: ['project:view'] },
  { code: 'projects', path: '/projects', label: 'Robot仿真协作', anyPermission: ['project:view'] },
  { code: 'suppliers', path: '/suppliers', label: '供应商管理', anyPermission: ['supplier:manage', 'supplier:account', 'supplier:view', 'supplier:reset_password', 'supplier:account_export', 'supplier:contact_export'] },
  { code: 'users', path: '/org/users', label: '用户管理', anyPermission: ['user:manage', 'user:view', 'user:create', 'user:status', 'user:reset_password', 'user:export'] },
  { code: 'depts', path: '/org/depts', label: '组织架构', anyPermission: ['dept:view', 'dept:manage', 'dept:delete', 'dept:leader_manage'] },
  { code: 'roles', path: '/rbac/roles', label: '角色与权限', anyPermission: ['role:manage', 'role:view'] },
  { code: 'logs', path: '/logs', label: '操作日志', anyPermission: ['log:view'] },
  { code: 'system', path: '/system/config', label: '系统参数', anyPermission: ['config:manage', 'mail:manage', 'storage:view', 'backup:view'] },
  { code: 'dictionaries', path: '/system/dictionaries', label: '数据字典', anyPermission: ['dict:view', 'dict:create', 'dict:manage'] },
] as const

export type CollaborationPageCode = (typeof COLLABORATION_PAGES)[number]['code']

/** 内部主管维护权限：可以进入组织架构维护主管。 */
export function canManageLeaders({ permissions, user }: Pick<NavigationGrants, 'permissions' | 'user'>) {
  return user?.userType === 'INTERNAL' && permissions.includes('dept:leader_manage')
}

/** 只管理存储位置的账号，系统页直接落在存储位置上。 */
export function isStorageOnly({ permissions, user }: NavigationGrants) {
  return user?.userType === 'INTERNAL' && permissions.includes('storage:view')
    && !['config:manage', 'mail:manage', 'backup:view'].some((code) => permissions.includes(code))
}

/**
 * 页面路由守卫的条件，与菜单共用 COLLABORATION_PAGES 这一份规则：持有任一所需权限。
 * 工作台（首页）由 Home 按同一规则决定落点，不走这里。
 */
export function pageGuard(code: Exclude<CollaborationPageCode, 'dashboard'>): { anyPermission: string[] } {
  return { anyPermission: [...COLLABORATION_PAGES.find(item => item.code === code)!.anyPermission] }
}

export function collaborationPages(grants: NavigationGrants) {
  const storageOnly = isStorageOnly(grants)
  // 供应商账号只有项目相关页面；其他页面即使混入同名权限也不显示。
  const pages = grants.user?.userType === 'SUPPLIER'
    ? COLLABORATION_PAGES.filter(page => page.code === 'dashboard' || page.code === 'projects')
    : COLLABORATION_PAGES
  return pages.filter(page => page.anyPermission.some(permission => grants.permissions.includes(permission)))
    .map(page => page.code === 'system' && storageOnly ? { ...page, label: '存储位置' } : page)
}

export function workOrderHome({ permissions, user }: Pick<NavigationGrants, 'permissions' | 'user'>) {
  if (user?.userType !== 'INTERNAL') return null
  return (OEM_UI_ENABLED && oemHome(permissions)) || outsourceHome(permissions)
    || (OEM_UI_ENABLED && ANNOUNCEMENT_CENTER_PERMISSIONS.some(code => permissions.includes(code)) ? '/oem/announcements' : null)
}

export function businessHomes(grants: NavigationGrants) {
  return {
    collaboration: collaborationPages(grants)[0]?.path ?? null,
    workOrder: workOrderHome(grants),
  }
}
