export const OUTSOURCE_PERMISSIONS = {
  view: 'outsource:view',
  history: 'outsource:history',
  specView: 'outsource:spec_view',
  specDownload: 'outsource:spec_download',
  specReadLog: 'outsource:spec_read_log',
  specDownloadLog: 'outsource:spec_download_log',
  fileView: 'outsource:file_view',
  fileDownload: 'outsource:file_download',
  syncView: 'outsource:sync_view',
  syncAll: 'outsource:sync_all',
  skipNotice: 'outsource:skip_notice',
  revertToSent: 'outsource:revert_to_sent',
  importUpdate: 'outsource:import_update',
  fieldAccess: 'outsource:field_access',
  contactView: 'outsource:contact_view',
  contactExport: 'outsource:contact_export',
  mailAttachment: 'outsource:mail_attachment',
  vendorScope: 'outsource:vendor_scope',
  recipientSettings: 'outsource:recipient_settings',
  export: 'outsource:export',
  import: 'outsource:import',
  delete: 'outsource:delete',
  /** The columns whose editor setting is "everyone". */
  edit: 'outsource:fill',
  /** Run an IPMS sync by hand. */
  sync: 'outsource:sync',
  /** New vendor mails and the send-queue count. */
  send: 'outsource:send',
  mailView: 'outsource:mail_view',
  mailRetry: 'outsource:mail_retry',
  /** Types, default copies, customer aliases and vendor mail addresses. */
  settings: 'outsource:settings',
  fieldSettings: 'outsource:field_settings',
  /** The IPMS connection, sync schedule and running a fetch. */
  ipmsSettings: 'outsource:ipms_settings',
  /** Reads the IPMS data page. */
  ipmsView: 'outsource:ipms_view',
  /** Imports BOM时间 and 发图 from Excel; the list never edits these two columns. */
  dateImport: 'outsource:date_import',
  /** Manages per-vendor contact sheets (外协管理设定 → 厂商与账号) and the people master. */
  contactManage: 'outsource:contact_manage',
  /** Names the outsourcing types an account imports and sends (用户管理 → 编辑用户). */
  typeOwnerManage: 'outsource:type_owner_manage',
} as const

/** Any of these opens 外发工令设定; each tab then needs its own. */
export const OUTSOURCE_SETTINGS_PAGE_PERMISSIONS: string[] = [OUTSOURCE_PERMISSIONS.settings, OUTSOURCE_PERMISSIONS.fieldSettings, OUTSOURCE_PERMISSIONS.ipmsSettings]

export const OEM_RECORDS_PATH = '/oem/records'
export const OUTSOURCE_HOME = '/outsource/items'
/** 对接联络表的只读入口：给看不到「外协管理设定 → 厂商与账号」的人。 */
export const CONTACT_SHEET_PATH = '/outsource/contacts'

export function outsourceHome(permissions: readonly string[]) {
  if (permissions.includes(OUTSOURCE_PERMISSIONS.view)) return OUTSOURCE_HOME
  if (permissions.includes(OUTSOURCE_PERMISSIONS.contactView)) return CONTACT_SHEET_PATH
  if (permissions.includes(OUTSOURCE_PERMISSIONS.mailView)) return OEM_RECORDS_PATH
  if (OUTSOURCE_SETTINGS_PAGE_PERMISSIONS.some((code) => permissions.includes(code))) return '/outsource/settings'
  if (permissions.includes(OUTSOURCE_PERMISSIONS.ipmsView)) return '/outsource/ipms-data'
  if (permissions.includes(OUTSOURCE_PERMISSIONS.syncView)) return '/outsource/sync-details'
  return null
}
