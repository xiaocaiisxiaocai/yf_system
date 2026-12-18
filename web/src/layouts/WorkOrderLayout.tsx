import { ANNOUNCEMENT_CENTER_PERMISSIONS } from '../announcements/announcementPermissions'
import { Button, Result } from '@arco-design/web-react'
import { IconSync, IconBook, IconCheckCircle, IconEmail, IconFile, IconList, IconNotification, IconSettings, IconStorage, IconUserGroup } from '@arco-design/web-react/icon'
import { useNavigate } from 'react-router-dom'
import { useShallow } from 'zustand/react/shallow'
import AccountMenu from '../components/AccountMenu'
import { OEM_UI_ENABLED } from '../features'
import { OEM_LOG_PERMISSIONS, OEM_DIRECTORY_PERMISSIONS, OEM_SETTINGS_PERMISSIONS, OUTSOURCE_MANAGEMENT_PATH, OUTSOURCE_MANAGEMENT_PERMISSIONS } from '../oem/oemNavigation'
import { CONTACT_SHEET_PATH, OUTSOURCE_HOME, OUTSOURCE_PERMISSIONS, OUTSOURCE_SETTINGS_PAGE_PERMISSIONS } from '../outsource/outsourceNavigation'
import { canViewSendQueue, SEND_QUEUE_PATH, useSendQueue, useSendQueuePolling } from '../outsource/sendQueue'
import { useAuth } from '../store/auth'
import { WORK_ORDER_SHORT_TITLE, WORK_ORDER_TITLE } from './navigation'
import SectionShell, { type MenuEntry } from './SectionShell'

export function WorkOrderUnavailable() {
  const navigate = useNavigate()
  return <Result status="403" title={`没有 ${WORK_ORDER_TITLE} 的可用功能`}
    extra={<Button type="primary" onClick={() => navigate('/')}>返回首页</Button>} />
}

export default function WorkOrderLayout() {
  const { permissions, user } = useAuth(useShallow((state) => ({ permissions: state.permissions, user: state.user })))
  const internal = user?.userType === 'INTERNAL'
  const has = (code: string) => internal && permissions.includes(code)
  const oem = OEM_UI_ENABLED && internal
  const canViewMail = has(OUTSOURCE_PERMISSIONS.mailView)
  const showSendQueue = internal && canViewSendQueue(permissions)
  useSendQueuePolling(showSendQueue)
  const queued = useSendQueue((state) => state.count)

  const menu: MenuEntry[] = [
    {
      path: OUTSOURCE_HOME, label: '外发工令', icon: <IconList />, visible: has(OUTSOURCE_PERMISSIONS.view),
      badge: showSendQueue ? queued : undefined, to: showSendQueue && queued > 0 ? SEND_QUEUE_PATH : undefined,
    },
    { path: '/oem/transfers', label: '文件传递单', icon: <IconFile />, visible: oem && (has('oem:transfer_create') || has('oem:transfer_view')) },
    { path: '/oem/approvals', label: '审批', icon: <IconCheckCircle />, visible: oem && (has('oem:flow_approve') || has('oem:approval_recover') || OEM_SETTINGS_PERMISSIONS.some(has)) },
    // 有厂商目录权限的人在「外协管理设定 → 厂商与账号」里看联络表，这里不再重复一个入口。
    { path: CONTACT_SHEET_PATH, label: '对接联络表', icon: <IconBook />, visible: has(OUTSOURCE_PERMISSIONS.contactView) && !(oem && OEM_DIRECTORY_PERMISSIONS.some(has)) },
    { path: '/oem/announcements', label: '公告中心', icon: <IconNotification />, visible: oem && ANNOUNCEMENT_CENTER_PERMISSIONS.some(has) },
    { path: '/oem/records', label: '记录', icon: <IconEmail />, visible: canViewMail || (oem && OEM_LOG_PERMISSIONS.some(has)) },
    { path: '/outsource/sync-details', label: 'IPMS 同步明细', icon: <IconSync />,
      visible: has(OUTSOURCE_PERMISSIONS.syncView) && !has(OUTSOURCE_PERMISSIONS.view) && !has(OUTSOURCE_PERMISSIONS.ipmsSettings) },
    { path: '/outsource/ipms-data', label: 'IPMS 资料', icon: <IconStorage />, visible: has(OUTSOURCE_PERMISSIONS.ipmsView), admin: true },
    { path: OUTSOURCE_MANAGEMENT_PATH, label: '外协管理设定', icon: <IconUserGroup />, visible: oem && OUTSOURCE_MANAGEMENT_PERMISSIONS.some(has), admin: true },
    { path: '/outsource/settings', label: '外发工令设定', icon: <IconSettings />, visible: OUTSOURCE_SETTINGS_PAGE_PERMISSIONS.some(has), admin: true },
  ]
  return menu.some((item) => item.visible)
    ? <SectionShell title={WORK_ORDER_TITLE} shortTitle={WORK_ORDER_SHORT_TITLE} menu={menu} line="workOrder" account={<AccountMenu />} />
    : <WorkOrderUnavailable />
}
