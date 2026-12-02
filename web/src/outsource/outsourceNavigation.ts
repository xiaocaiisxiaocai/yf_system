export const OUTSOURCE_PERMISSIONS = {
  view: 'outsource:view',
  export: 'outsource:export',
  import: 'outsource:import',
  delete: 'outsource:delete',
  /** Complete/reopen, manual sync, and the columns whose editor setting is "everyone who manages". */
  manage: 'outsource:manage',
  /** Vendor mails, the mail records and the send-queue count. */
  send: 'outsource:send',
  /** The settings page (field settings included) and the IPMS data page. */
  settings: 'outsource:settings',
  /** Imports BOM时间 and 发图 from Excel; the list never edits these two columns. */
  dateImport: 'outsource:date_import',
  /** Manages unified contact matrix rows, visibility, people master, and Excel imports. */
  contactManage: 'outsource:contact_manage',
  /** Configures dynamic columns of the unified contact matrix. */
  contactSettings: 'outsource:contact_settings',
} as const

export const OEM_RECORDS_PATH = '/oem/records'
export const OUTSOURCE_HOME = '/outsource/items'
export const OUTSOURCE_CONTACTS_PATH = '/outsource/contacts'

export function outsourceHome(permissions: readonly string[]) {
  if (permissions.includes(OUTSOURCE_PERMISSIONS.view)) return OUTSOURCE_HOME
  if (permissions.includes(OUTSOURCE_PERMISSIONS.send)) return OEM_RECORDS_PATH
  if (permissions.includes(OUTSOURCE_PERMISSIONS.settings)) return '/outsource/settings'
  return null
}
