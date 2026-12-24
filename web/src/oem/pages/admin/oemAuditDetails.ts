import type { AuditRow } from '../../api/types'
import { DIRECTION_LABEL, VALIDATION } from '../../components/statusLabels'
import { fmtTime } from '../../../api/types'
import {
  ACTIONS, detailNotes, detailSummary,
  actorIdentity, displayChanges, formatAuditValue, formatByteSize, formatChangeValue, formatDuration, formatSpeed, targetIdentity,
  type ActionMeta, type AuditLogRow, type DetailNote, type DisplayIdentity,
} from '../../../pages/system/auditLogDetails'
import type { AuditPresenter } from '../../../components/AuditLogParts'
import { mailReasonText } from '../../../utils/mailReasons'

const action = (label: string, categoryCode: string, categoryLabel: string, color: string): ActionMeta => ({
  label, categoryCode, categoryLabel, color,
})

/** OEM 审计动作编码 → 中文名称与分类；编码取自服务端 OemAuditWriter 的全部写入点。 */
export const OEM_ACTIONS: Record<string, ActionMeta> = {
  OEM_SPEC_LIST: action('查看规范书清单', 'SPEC', '功能规范书', 'arcoblue'),
  OEM_SPEC_OPEN: action('请求规范书文件', 'SPEC', '功能规范书', 'gray'),
  OEM_SPEC_PREVIEW: action('预览规范书文件', 'SPEC', '功能规范书', 'purple'),
  OEM_SPEC_DOWNLOAD: action('下载规范书文件', 'SPEC', '功能规范书', 'green'),
  // 外发工令动作与系统审计页共用同一份名称表，两处不会各自漏项。
  ...Object.fromEntries(Object.entries(ACTIONS).filter(([code]) => code.startsWith('OUTSOURCE_'))),
  OUTSOURCE_ELECTRICAL_HANDOFF: action('转迅得电控', 'OUTSOURCE', '外发工令', 'arcoblue'),
  OUTSOURCE_ELECTRICAL_HANDOFF_WITHDRAW: action('撤回转迅得电控', 'OUTSOURCE', '外发工令', 'orange'),
  OEM_LOGIN: action('登录成功', 'AUTH', '认证安全', 'green'),
  OEM_EMAIL_SENT: action('邮件发送成功', 'MAIL', '邮件通知', 'green'),
  OEM_EMAIL_FAILED: action('邮件发送失败', 'MAIL', '邮件通知', 'red'),
  OEM_EMAIL_RETRY: action('邮件等待重试', 'MAIL', '邮件通知', 'orange'),
  OEM_EMAIL_CANCELLED_STALE: action('邮件已取消', 'MAIL', '邮件通知', 'gray'),
  OEM_EMAIL_SKIPPED_MISSING_EMAIL: action('邮件未入队（缺少邮箱）', 'MAIL', '邮件通知', 'orange'),
  OEM_LOGIN_FAILED: action('登录失败', 'AUTH', '认证安全', 'red'),
  OEM_LOGOUT: action('退出登录', 'AUTH', '认证安全', 'gray'),
  OEM_PASSWORD_CHANGE: action('修改密码', 'AUTH', '认证安全', 'orange'),
  OEM_TRANSFER_CREATE: action('创建传递单', 'TRANSFER', '传递单', 'arcoblue'),
  OEM_TRANSFER_UPDATE: action('更新传递单', 'TRANSFER', '传递单', 'purple'),
  OEM_TRANSFER_SEND: action('提交传递单', 'TRANSFER', '传递单', 'arcoblue'),
  OEM_TRANSFER_RELEASE: action('发送完成', 'TRANSFER', '传递单', 'green'),
  OEM_TRANSFER_REJECT: action('传递单驳回', 'TRANSFER', '传递单', 'red'),
  OEM_TRANSFER_BLOCK: action('文件阻断', 'TRANSFER', '传递单', 'red'),
  OEM_TRANSFER_CANCEL: action('终止传递单', 'TRANSFER', '传递单', 'red'),
  OEM_TRANSFER_ABANDON: action('废弃草稿', 'TRANSFER', '传递单', 'gray'),
  OEM_TRANSFER_WITHDRAW: action('撤回传递单', 'TRANSFER', '传递单', 'orange'),
  OEM_APPROVAL_APPROVE: action('审批通过', 'APPROVAL', '审批', 'green'),
  OEM_APPROVAL_AUTO_APPROVE: action('自动通过', 'APPROVAL', '审批', 'green'),
  OEM_APPROVAL_REASSIGN: action('转交审批', 'APPROVAL', '审批', 'purple'),
  OEM_APPROVAL_BLOCKED: action('审批异常', 'APPROVAL', '审批', 'orange'),
  OEM_FILE_UPLOAD: action('上传文件', 'FILE', '文件', 'arcoblue'),
  OEM_FILE_REMOVE: action('移除文件', 'FILE', '文件', 'orange'),
  OEM_FILE_PREVIEW: action('预览文件', 'FILE', '文件', 'cyan'),
  OEM_DOWNLOAD_START: action('开始下载', 'FILE', '文件', 'cyan'),
  OEM_DOWNLOAD_COMPLETE: action('下载完成', 'FILE', '文件', 'cyan'),
  OEM_FILE_FIRST_RECEIPT: action('首次接收', 'FILE', '文件', 'green'),
  OEM_VALIDATION_RESULT: action('文件校验结果', 'FILE', '文件', 'arcoblue'),
  OEM_PROMOTION_FAILED: action('文件入库失败', 'FILE', '文件', 'red'),
  OEM_COMPANY_CREATE: action('创建厂商', 'DIRECTORY', '厂商与账号', 'arcoblue'),
  OEM_COMPANY_UPDATE: action('更新厂商', 'DIRECTORY', '厂商与账号', 'purple'),
  OEM_COMPANY_STATUS: action('变更厂商状态', 'DIRECTORY', '厂商与账号', 'orange'),
  OEM_COMPANY_DELETE: action('删除厂商', 'DIRECTORY', '厂商与账号', 'red'),
  OEM_COMPANY_REORDER: action('调整厂商顺序', 'DIRECTORY', '厂商与账号', 'purple'),
  OEM_COMPANY_CONTACT_CREATE: action('新增厂商联络人', 'DIRECTORY', '厂商与账号', 'arcoblue'),
  OEM_COMPANY_CONTACT_UPDATE: action('更新厂商联络人', 'DIRECTORY', '厂商与账号', 'purple'),
  OEM_COMPANY_CONTACT_DELETE: action('删除厂商联络人', 'DIRECTORY', '厂商与账号', 'red'),
  OEM_COMPANY_CONTACT_STATUS: action('变更联络人状态', 'DIRECTORY', '厂商与账号', 'orange'),
  OEM_INTERNAL_RECIPIENT_REMOVE_ALL: action('移出通知名单', 'DIRECTORY', '厂商与账号', 'orange'),
  OEM_INTERNAL_RECIPIENT_RESTORE_ALL: action('恢复通知名单', 'DIRECTORY', '厂商与账号', 'green'),
  OEM_ACCOUNT_CREATE: action('创建厂商账号', 'DIRECTORY', '厂商与账号', 'arcoblue'),
  OEM_ACCOUNT_UPDATE: action('更新厂商账号', 'DIRECTORY', '厂商与账号', 'purple'),
  OEM_ACCOUNT_STATUS: action('变更厂商账号状态', 'DIRECTORY', '厂商与账号', 'orange'),
  OEM_ACCOUNT_RESET_PASSWORD: action('重置厂商账号密码', 'DIRECTORY', '厂商与账号', 'orange'),
  OEM_ACCOUNT_DELETE: action('删除厂商账号', 'DIRECTORY', '厂商与账号', 'red'),
  OEM_FLOW_TEMPLATE_CREATE: action('创建审批流程', 'POLICY', '策略与设置', 'arcoblue'),
  OEM_FLOW_TEMPLATE_UPDATE: action('更新审批流程', 'POLICY', '策略与设置', 'purple'),
  OEM_FLOW_TEMPLATE_NODES: action('调整审批节点', 'POLICY', '策略与设置', 'purple'),
  OEM_FLOW_TEMPLATE_SCOPES: action('调整流程适用组织', 'POLICY', '策略与设置', 'purple'),
  OEM_RETENTION_TEMPLATE_CREATE: action('创建删除策略', 'POLICY', '策略与设置', 'arcoblue'),
  OEM_RETENTION_TEMPLATE_UPDATE: action('更新删除策略', 'POLICY', '策略与设置', 'purple'),
  OEM_SETTINGS_UPDATE: action('更新设置', 'POLICY', '策略与设置', 'orange'),
  DEPT_LEADER_CHANGE: action('变更部门负责人', 'POLICY', '策略与设置', 'purple'),
  OEM_PURGE: action('删除文件内容', 'SYSTEM', '系统维护', 'gray'),
  OEM_PURGE_FAILING: action('文件删除失败', 'SYSTEM', '系统维护', 'red'),
  OEM_RECONCILE_COMPLETED: action('存储核对完成', 'SYSTEM', '系统维护', 'green'),
  OEM_RECONCILE_FILE_RELOCATED: action('文件位置已修复', 'SYSTEM', '系统维护', 'arcoblue'),
  OEM_RECONCILE_ORPHAN_PURGED: action('清理孤立文件', 'SYSTEM', '系统维护', 'gray'),
  OEM_RECONCILE_ORPHAN_ISOLATED: action('隔离恢复点之后的文件', 'SYSTEM', '系统维护', 'orange'),
  OEM_RECONCILE_ORPHAN_RETURNED: action('移回隔离文件', 'SYSTEM', '系统维护', 'green'),
  OEM_FILE_STORAGE_RESTORED: action('文件存储已恢复', 'SYSTEM', '系统维护', 'green'),
  OEM_RECONCILE_STORAGE_SUSPECT: action('存储核对暂停（疑似大量丢失）', 'SYSTEM', '系统维护', 'red'),
  OEM_FILE_STORAGE_LOST: action('文件存储丢失', 'SYSTEM', '系统维护', 'red'),
  OEM_FILE_MISSING_UNVERIFIED: action('文件缺失待核实', 'SYSTEM', '系统维护', 'red'),
}

export const OEM_CATEGORY_LABELS: Record<string, string> = {
  SPEC: '功能规范书',
  AUTH: '认证安全', TRANSFER: '传递单', APPROVAL: '审批', FILE: '文件',
  DIRECTORY: '厂商与账号', POLICY: '策略与设置', MAIL: '邮件通知', OUTSOURCE: '外发工令', SYSTEM: '系统维护',
}

/** 「具体操作」下拉按分类分组，分类顺序与上表一致。 */
export const OEM_ACTION_GROUPS = Object.entries(OEM_CATEGORY_LABELS).map(([code, label]) => ({
  code, label,
  options: Object.entries(OEM_ACTIONS).filter(([, meta]) => meta.categoryCode === code),
}))

const OEM_TARGET_LABELS: Record<string, string> = {
  spec_open: '规范书文件请求',
  oem_transfer: '传递单', oem_file: '文件', oem_company: '厂商', oem_account: '厂商账号',
  oem_flow_template: '审批流程', oem_retention_template: '删除策略', oem_settings: '设置', oem_storage: '存储',
  department: '组织', user: '用户', outsource_item: '外发工令',
  outsource_mail: '外协邮件', oem_company_contact: '厂商联络人',
}

/** 外发工令动作沿用系统审计页的解读，厂商端的转迅得电控仍走 OEM 的变更摘要。 */
const usesOutsourceDetails = (action: string) => action.startsWith('OUTSOURCE_') && !action.startsWith('OUTSOURCE_ELECTRICAL_HANDOFF')

const PURPOSE_LABELS: Record<string, string> = { RECIPIENT: '接收方', SENDER: '发送方', REVIEW: '审批人', NONE: '无', DOWNLOAD: '下载', PREVIEW: '预览' }
const SEND_APPROVAL_LABELS: Record<string, string> = { REQUIRED: '需要审批', NOT_REQUIRED: '无需审批', SKIPPED: '按策略免审' }
const RETENTION_LABELS: Record<string, string> = {
  KEEP: '不自动删除', AFTER_RELEASE: '发布后到期删除', AFTER_FIRST_RECEIPT: '首次下载后删除',
  FIRST_RECEIPT_OR_DEADLINE: '首次下载后删除或发布后到期',
}
const PURGE_REASON_LABELS: Record<string, string> = {
  RETENTION: '保留期到期', BLOCKED: '文件阻断', DRAFT_EXPIRED: '草稿过期', DRAFT_DELETED: '草稿删除',
  FILE_REMOVED: '文件被移除', CANCELLED: '传递单终止', REJECTED: '传递单驳回', ORPHAN: '孤立文件',
}
const SETTINGS_GROUP_LABELS: Record<string, string> = { file: '文件策略', notify: '邮件提醒', File: '文件策略', Notify: '邮件提醒' }
const SESSION_CAP = 'SESSION_CAP'

function text(value: unknown): string | undefined {
  return typeof value === 'string' && value.trim() ? value.trim() : undefined
}

function nameList(value: unknown) {
  return Array.isArray(value) ? value.filter((item): item is string => typeof item === 'string' && item.trim() !== '').join('、') : ''
}

function hasValue(value: unknown) {
  return value != null && value !== ''
}

function label(map: Record<string, string>, value: unknown) {
  const key = text(value)
  return key ? map[key] ?? key : undefined
}

function validationLabel(value: unknown) {
  const key = text(value)
  return key ? VALIDATION[key as keyof typeof VALIDATION]?.[0] ?? key : undefined
}

function approvalLabel(value: unknown) {
  return label(SEND_APPROVAL_LABELS, value)
}

function accessSummary(row: AuditLogRow) {
  const detail = row.detail ?? {}
  if (row.action === 'OEM_FILE_PREVIEW') {
    const who = label(PURPOSE_LABELS, detail.purpose)
    return who ? `${who}预览` : '-'
  }
  if (detail.purpose === 'REVIEW') return '审批人查看'
  if (typeof detail.recipientSide === 'boolean') return detail.recipientSide ? '接收方下载' : '发送方下载'
  return '-'
}

function directionLabel(value: unknown) {
  const key = text(value)
  return key ? DIRECTION_LABEL[key as keyof typeof DIRECTION_LABEL] ?? key : undefined
}

function timeOrNever(value: unknown, never: string) {
  return text(value) ? fmtTime(String(value)) : never
}

/** OEM 行按协作日志的行结构解读：只有内部账号的 actorId 才是协作用户 ID。 */
export function toAuditLogRow(row: AuditRow): AuditLogRow {
  return {
    id: row.id,
    userId: row.actorRealm === 'internal' ? row.actorId : null,
    employeeNo: row.employeeNo,
    action: row.action,
    targetType: row.targetType,
    targetId: row.targetId,
    detail: row.detail as AuditLogRow['detail'],
    ip: row.ip,
    createdAt: row.createdAt,
    actorRealm: row.actorRealm,
    ...(row.action.startsWith('OEM_SPEC_') && {
      actorName: text(row.detail?.actorName),
      actorNameSource: 'snapshot',
      targetName: text(row.detail?.workOrderNo),
      targetNameSource: 'snapshot',
    }),
  }
}

function oemActor(row: AuditLogRow): DisplayIdentity {
  const identity = actorIdentity(row)
  if (row.actorRealm !== 'oem') return identity
  const employeeNo = text(row.employeeNo)
  return { ...identity, identifier: join(employeeNo ? `账号 ${employeeNo}` : undefined, text(row.detail?.vendorName) ?? '厂商账号') }
}

function changeSummary(row: AuditLogRow) {
  const changes = displayChanges(row)
  if (!changes.length) return undefined
  const first = changes[0]
  return `${first.label}：${formatChangeValue(first, 'before')} → ${formatChangeValue(first, 'after')}${changes.length > 1 ? `；另有 ${changes.length - 1} 项变化` : ''}`
}

function join(...parts: (string | undefined | false)[]) {
  return parts.filter(Boolean).join(' · ')
}

export function oemDetailSummary(row: AuditLogRow): string {
  if (row.action.startsWith('OEM_SPEC_')) {
    return join(specResult(row.detail?.result), text(row.detail?.fileName) ?? text(row.detail?.specificationName))
  }
  if (usesOutsourceDetails(row.action)) return detailSummary(row)
  if (row.action.startsWith('OEM_EMAIL_')) return [row.detail?.recipient ? `收件人 ${formatAuditValue(row.detail.recipient)}` : '', row.detail?.error ? formatAuditValue(row.detail.error) : row.detail?.reason ? mailReasonText(row.detail.reason) || formatAuditValue(row.detail.reason) : '', row.detail?.retryCount ? `尝试次数 ${formatAuditValue(row.detail.retryCount)}` : ''].filter(Boolean).join('；') || '邮件处理记录'
  const detail = row.detail ?? {}
  const reason = text(detail.reason)
  switch (row.action) {
    case 'OEM_LOGIN':
      return detail.reason === SESSION_CAP ? `登录会话超过上限，已退出最早的 ${formatAuditValue(detail.evictedSessions)} 个会话` : '-'
    case 'OEM_TRANSFER_CREATE':
      return directionLabel(detail.direction) ?? '-'
    case 'OEM_TRANSFER_SEND':
      return join(text(detail.companyName) && `厂商 ${text(detail.companyName)}`,
        nameList(detail.recipientNames) && `${detail.direction === 'OEM_TO_INTERNAL' ? '通知' : '联络人'} ${nameList(detail.recipientNames)}`,
        hasValue(detail.files) && `${formatAuditValue(detail.files)} 个文件`, approvalLabel(detail.approval),
        label(RETENTION_LABELS, detail.retentionMode)) || '-'
    case 'OEM_TRANSFER_RELEASE':
      return join(text(detail.companyName) && `厂商 ${text(detail.companyName)}`, text(detail.expiresAt) ? `有效期至 ${fmtTime(String(detail.expiresAt))}` : '长期有效', label(RETENTION_LABELS, detail.retentionMode))
    case 'OEM_FILE_UPLOAD':
      return join(hasValue(detail.sizeBytes) && formatByteSize(detail.sizeBytes),
        hasValue(detail.durationMs) && `耗时 ${formatDuration(detail.durationMs)}`,
        hasValue(detail.bytesPerSecond) && `平均 ${formatSpeed(detail.bytesPerSecond)}`) || '-'
    case 'OEM_FILE_REMOVE':
    case 'OEM_RECONCILE_FILE_RELOCATED':
    case 'OEM_FILE_STORAGE_LOST':
    case 'OEM_FILE_MISSING_UNVERIFIED':
      return hasValue(detail.sizeBytes) ? formatByteSize(detail.sizeBytes) : '-'
    case 'OEM_PURGE':
      return join(label(PURGE_REASON_LABELS, detail.reason), hasValue(detail.sizeBytes) && formatByteSize(detail.sizeBytes)) || '-'
    case 'OEM_PURGE_FAILING':
      return join(hasValue(detail.attempts) && `第 ${formatAuditValue(detail.attempts)} 次失败`, reason) || '-'
    case 'OEM_VALIDATION_RESULT':
      return join(validationLabel(detail.verdict), reason) || '-'
    case 'OEM_FILE_PREVIEW':
    case 'OEM_DOWNLOAD_START':
      return accessSummary(row)
    case 'OEM_DOWNLOAD_COMPLETE':
      return join(accessSummary(row) !== '-' && accessSummary(row), hasValue(detail.sizeBytes) && formatByteSize(detail.sizeBytes),
        hasValue(detail.durationMs) && `耗时 ${formatDuration(detail.durationMs)}`,
        hasValue(detail.bytesPerSecond) && `平均 ${formatSpeed(detail.bytesPerSecond)}`)
    case 'OEM_FILE_FIRST_RECEIPT':
      return `计划删除：${timeOrNever(detail.purgeDueAt, '不自动删除')}`
    case 'OEM_RECONCILE_COMPLETED':
      return `缺失 ${formatAuditValue(detail.missing)}，完成删除 ${formatAuditValue(detail.completedPurges)}，清理孤立 ${formatAuditValue(detail.orphansDeleted)}，恢复入库 ${formatAuditValue(detail.resumedPromotions)}`
        + (Number(detail.orphansIsolated) > 0 ? `，隔离 ${formatAuditValue(detail.orphansIsolated)}（${text(detail.isolationDirectory)}）` : '')
    case 'OEM_RECONCILE_ORPHAN_ISOLATED':
    case 'OEM_RECONCILE_ORPHAN_RETURNED':
      return join(hasValue(detail.items) && `${formatAuditValue(detail.items)} 项`, text(detail.directory)) || '-'
    case 'OEM_RECONCILE_ORPHAN_PURGED':
      return join(text(detail.storedName), hasValue(detail.size) && formatByteSize(detail.size)) || '-'
    case 'OEM_ACCOUNT_CREATE':
      return join(text(detail.companyName), text(detail.email)) || '-'
    case 'OEM_ACCOUNT_DELETE':
      return join(text(detail.realName), text(detail.employeeNo)) || '-'
    case 'OEM_FLOW_TEMPLATE_CREATE':
      return join(`${formatAuditValue(detail.nodes)} 个审批节点`, `${formatAuditValue(detail.scopes)} 个适用组织`, detail.isDefault === true && '默认流程')
    case 'OEM_RETENTION_TEMPLATE_CREATE':
      return label(RETENTION_LABELS, detail.mode) ?? '-'
    case 'OEM_SETTINGS_UPDATE':
      return join(label(SETTINGS_GROUP_LABELS, detail.group), changeSummary(row)) || '-'
    default:
      break
  }
  const changes = changeSummary(row)
  if (changes) return reason ? `${changes}；原因：${reason}` : changes
  if (reason) return reason
  if (typeof detail.revokedSessions === 'number' && detail.revokedSessions > 0) return `已注销 ${detail.revokedSessions} 个登录会话`
  if (Array.isArray(detail.changes) && detail.changes.length === 0 && /_(UPDATE|STATUS)$/.test(row.action)) return '已保存，未发生字段变化'
  return '-'
}

const specResult = (value: unknown) => value === 'success' ? '成功' : value === 'failure' ? '失败' : '结果未记录'

const NOTE_FIELDS: [key: string, label: string, format?: (value: unknown) => string | undefined][] = [
  ['transferId', '所属传递单', (value) => `#${formatAuditValue(value)}`],
  ['direction', '传递方向', directionLabel],
  ['files', '文件数', (value) => `${formatAuditValue(value)} 个`],
  ['approval', '审批', approvalLabel],
  ['retentionMode', '删除策略', (value) => label(RETENTION_LABELS, value)],
  ['mode', '删除方式', (value) => label(RETENTION_LABELS, value)],
  ['expiresAt', '有效期至', (value) => timeOrNever(value, '长期有效')],
  ['purgeDueAt', '计划删除', (value) => timeOrNever(value, '不自动删除')],
  ['verdict', '校验结果', validationLabel],
  ['purpose', '用途', (value) => label(PURPOSE_LABELS, value)],
  ['recipientSide', '接收方身份', formatAuditValue],
  ['sizeBytes', '文件大小', formatByteSize],
  ['size', '文件大小', formatByteSize],
  ['durationMs', '耗时', formatDuration],
  ['bytesPerSecond', '平均速度', formatSpeed],
  ['sha256', 'SHA-256'],
  ['manifest', '清单摘要'],
  ['attempts', '尝试次数'],
  ['companyName', '所属厂商'],
  ['email', '邮箱'],
  ['revokedSessions', '注销会话', (value) => `${formatAuditValue(value)} 个`],
  ['evictedSessions', '退出会话', (value) => `${formatAuditValue(value)} 个`],
  ['group', '设置分组', (value) => label(SETTINGS_GROUP_LABELS, value)],
  ['storedName', '存储文件名'],
]

const DANGER_ACTIONS = new Set([
  'OEM_TRANSFER_REJECT', 'OEM_TRANSFER_BLOCK', 'OEM_TRANSFER_CANCEL', 'OEM_APPROVAL_BLOCKED', 'OEM_PURGE_FAILING',
  'OEM_PROMOTION_FAILED', 'OEM_FILE_STORAGE_LOST', 'OEM_FILE_MISSING_UNVERIFIED',
])

export function oemDetailNotes(row: AuditLogRow): DetailNote[] {
  if (usesOutsourceDetails(row.action)) return detailNotes(row)
  const detail = row.detail
  if (!detail) return []
  const notes: DetailNote[] = []
  if (row.action.startsWith('OEM_SPEC_')) {
    notes.push({ label: '操作结果', value: specResult(detail.result), tone: detail.result === 'failure' ? 'danger' : 'normal' })
    for (const [key, title] of Object.entries({
      vendorName: '所属厂商', workOrderNo: '工令编号', specificationName: '功能规范书',
      fileName: '文件名称', fileId: '文件 ID', version: '文件版本',
    })) {
      if (hasValue(detail[key])) notes.push({ label: title, value: formatAuditValue(detail[key]), tone: 'normal' })
    }
  }
  for (const [key, title, format] of NOTE_FIELDS) {
    const value = detail[key]
    if (!hasValue(value) && key !== 'expiresAt' && key !== 'purgeDueAt') continue
    if (!Object.hasOwn(detail, key)) continue
    const formatted = format ? format(value) : formatAuditValue(value)
    if (formatted) notes.push({ label: title, value: formatted, tone: 'normal' })
  }
  const reason = text(detail.reason)
  if (reason && reason !== SESSION_CAP) {
    const title = row.action === 'OEM_PURGE' ? '删除原因' : DANGER_ACTIONS.has(row.action) ? '原因' : '说明'
    notes.push({ label: title, value: label(PURGE_REASON_LABELS, reason) ?? mailReasonText(reason), tone: DANGER_ACTIONS.has(row.action) ? 'danger' : 'normal' })
  }
  return notes
}

export const OEM_AUDIT_PRESENTER: AuditPresenter = {
  meta: (row) => OEM_ACTIONS[row.action] || { label: row.action, categoryCode: '', categoryLabel: '其他', color: 'gray' },
  actor: oemActor,
  target: (row) => targetIdentity(row, OEM_TARGET_LABELS),
  summary: oemDetailSummary,
  notes: oemDetailNotes,
}
