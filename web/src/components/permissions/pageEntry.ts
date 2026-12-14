import { pageGuard } from '../../layouts/navigation'
import { OEM_DIRECTORY_PERMISSIONS, OEM_SETTINGS_PERMISSIONS } from '../../oem/oemNavigation'
import { OUTSOURCE_SETTINGS_PAGE_PERMISSIONS } from '../../outsource/outsourceNavigation'

// 页面入口按完整授权判断，不受当前搜索结果影响。页签和记录本身仍有各自的业务限制。
const entries: Record<string, readonly string[]> = {
  project: pageGuard('projects').anyPermission,
  supplier: pageGuard('suppliers').anyPermission,
  user: pageGuard('users').anyPermission,
  dept: pageGuard('depts').anyPermission,
  role: pageGuard('roles').anyPermission,
  log: pageGuard('logs').anyPermission,
  system: pageGuard('system').anyPermission,
  dict: pageGuard('dictionaries').anyPermission,
  outsource: ['outsource:view'],
  transfer: ['oem:transfer_view', 'oem:transfer_create'],
  approval: ['oem:flow_approve', 'oem:approval_recover', ...OEM_SETTINGS_PERMISSIONS],
  vendor: OEM_DIRECTORY_PERMISSIONS,
  'outsource-settings': OUTSOURCE_SETTINGS_PAGE_PERMISSIONS,
  ipms: ['outsource:ipms_view'],
  records: ['outsource:mail_view', 'oem:audit_view'],
}

export function pageEntry(page: string, selected: ReadonlySet<string>) {
  const has = (code: string) => selected.has(code)
  if (page === 'contact-sheet') {
    if (OEM_DIRECTORY_PERMISSIONS.some(has) && (has('outsource:contact_manage') || has('outsource:view'))) return '从厂商与账号进入'
    return has('outsource:view') ? '可进入' : '无入口'
  }
  const codes = entries[page]
  if (!codes) return null
  return codes.some(has) ? '可进入' : '无入口'
}
