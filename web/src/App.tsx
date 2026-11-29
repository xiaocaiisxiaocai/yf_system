import { lazy, Suspense, useEffect, useState } from 'react'
import { Navigate, Route, Routes, useLocation } from 'react-router-dom'
import { Button, Result, Space, Spin } from '@arco-design/web-react'
import { useAuth } from './store/auth'
import { bootAuth, isOemPortalPath, isSafeLoginReturnPath, retryBootAuth } from './api/client'
import { OEM_SETTINGS_PERMISSIONS, OUTSOURCE_MANAGEMENT_PATH, OUTSOURCE_MANAGEMENT_PERMISSIONS } from './oem/oemNavigation'
import { OUTSOURCE_PERMISSIONS } from './outsource/outsourceNavigation'
import { ANNOUNCEMENT_MANAGEMENT_PERMISSIONS } from './announcements/announcementPermissions'
import { OEM_UI_ENABLED } from './features'
import { decideAuthStorageSync } from './store/authStorageSync'
import RouteErrorBoundary from './components/RouteErrorBoundary'
import { canManageLeaders, canOpenStorageWithoutSystemConfig, pageGuard } from './layouts/navigation'
import UploadLeaveGuard from './components/UploadLeaveGuard'
import UploadNavigationGuard from './components/UploadNavigationGuard'

const AdminLayout = lazy(() => import('./layouts/AdminLayout'))
const Login = lazy(() => import('./pages/Login'))
const ChangePassword = lazy(() => import('./pages/ChangePassword'))
const Profile = lazy(() => import('./pages/Profile'))
const Home = lazy(() => import('./pages/Home'))
const NotFound = lazy(() => import('./pages/NotFound'))
const ProjectList = lazy(() => import('./pages/project/ProjectList'))
const ProjectDetail = lazy(() => import('./pages/project/ProjectDetail'))
const SupplierList = lazy(() => import('./pages/supplier/SupplierList'))
const UserList = lazy(() => import('./pages/org/UserList'))
const DeptManage = lazy(() => import('./pages/org/DeptManage'))
const RoleList = lazy(() => import('./pages/rbac/RoleList'))
const AuditLog = lazy(() => import('./pages/system/AuditLog'))
const SysConfig = lazy(() => import('./pages/system/SysConfig'))
const Dictionaries = lazy(() => import('./pages/system/Dictionaries'))
// Internal work order routes share navigation. Vendor accounts use the isolated /oem-portal session.
const OemInternalLayout = lazy(() => import('./oem/layouts/OemLayouts').then((m) => ({ default: m.OemInternalLayout })))
const OemLanding = lazy(() => import('./oem/layouts/OemLayouts').then((m) => ({ default: m.OemLanding })))
const PortalLayout = lazy(() => import('./oem/layouts/OemLayouts').then((m) => ({ default: m.PortalLayout })))
const OemTransferList = lazy(() => import('./oem/pages/TransferListPage'))
const OemTransferDetail = lazy(() => import('./oem/pages/TransferDetailPage'))
const PortalOutsource = lazy(() => import('./oem/pages/PortalOutsourcePage'))
const OemApprovals = lazy(() => import('./oem/pages/OemHubs').then((m) => ({ default: m.ApprovalsHub })))
const AnnouncementCenter = lazy(() => import('./announcements/AnnouncementCenter'))
const AnnouncementDetail = lazy(() => import('./announcements/AnnouncementDetail'))
const AnnouncementManagement = lazy(() => import('./announcements/AnnouncementManagementPage'))
const OutsourceManagement = lazy(() => import('./oem/pages/admin/OutsourceManagementPage'))
const OemSettings = lazy(() => import('./oem/pages/OemHubs').then((m) => ({ default: m.SettingsHub })))
const OemAudit = lazy(() => import('./oem/pages/admin/PolicyPages').then((m) => ({ default: m.AuditPage })))
const OutsourceLayout = lazy(() => import('./outsource/OutsourceLayout'))
const OutsourceLanding = lazy(() => import('./outsource/OutsourceLayout').then((m) => ({ default: m.OutsourceLanding })))
const OutsourceSettings = lazy(() => import('./outsource/pages/OutsourceSettingsPage'))
const OutsourceList = lazy(() => import('./outsource/pages/OutsourceListPage'))
const OutsourceContacts = lazy(() => import('./outsource/pages/OutsourceContactsPage'))
const PortalContacts = lazy(() => import('./oem/pages/PortalContactsPage'))
const OutsourceMails = lazy(() => import('./outsource/pages/OutsourceMailsPage'))
const OutsourceIpmsData = lazy(() => import('./outsource/pages/MesOrdersPage'))
const PortalLogin = lazy(() => import('./oem/pages/portal/PortalAuthPages').then((m) => ({ default: m.PortalLoginPage })))
const PortalChangePassword = lazy(() => import('./oem/pages/portal/PortalAuthPages').then((m) => ({ default: m.PortalChangePasswordPage })))

function PageLoader() {
  return (
    <div className="page-loader">
      <Spin size={36} tip="正在加载页面…" />
    </div>
  )
}

function SessionRecoveryScreen({ onRetry, onRelogin }: { onRetry: () => Promise<void>; onRelogin: () => void }) {
  const [retrying, setRetrying] = useState(false)
  const handleRetry = async () => {
    if (retrying) return
    setRetrying(true)
    try {
      await onRetry()
    } finally {
      setRetrying(false)
    }
  }
  return (
    <div className="app-boot">
      <img src="/saa-logo.svg" alt="SAA" />
      <Result
        status="warning"
        title="暂时无法恢复登录状态"
        subTitle="当前网络连接异常或服务暂时不可用，已保留本地会话。您可以重试恢复，或重新登录。"
        extra={(
          <Space>
            <Button type="primary" loading={retrying} onClick={() => void handleRetry()}>重试恢复会话</Button>
            <Button disabled={retrying} onClick={onRelogin}>重新登录</Button>
          </Space>
        )}
      />
    </div>
  )
}

function Authenticated({ children }: { children: JSX.Element }) {
  const token = useAuth((state) => state.token)
  const bootUnavailable = useAuth((state) => state.bootUnavailable)
  const logout = useAuth((state) => state.logout)
  const loc = useLocation()
  if (!token && bootUnavailable) return <SessionRecoveryScreen onRetry={retryBootAuth} onRelogin={logout} />
  return token ? children : <Navigate to="/login" state={{ from: `${loc.pathname}${loc.search}` }} replace />
}

function LoginRoute() {
  const loc = useLocation() as ReturnType<typeof useLocation> & { state?: { from?: string } }
  const from = new URLSearchParams(loc.search).get('from')
  if (!loc.state?.from && isSafeLoginReturnPath(from)) {
    return <Navigate to="/login" state={{ from }} replace />
  }
  return <Login />
}

export function Guard({ children, menu, permission, anyPermission }: { children: JSX.Element; menu?: string; permission?: string; anyPermission?: string[] }) {
  const token = useAuth((state) => state.token)
  const bootUnavailable = useAuth((state) => state.bootUnavailable)
  const logout = useAuth((state) => state.logout)
  const mustChangePassword = useAuth((state) => state.mustChangePassword)
  const menus = useAuth((state) => state.menus)
  const permissions = useAuth((state) => state.permissions)
  const loc = useLocation()
  if (!token && bootUnavailable) return <SessionRecoveryScreen onRetry={retryBootAuth} onRelogin={logout} />
  if (!token) return <Navigate to="/login" state={{ from: `${loc.pathname}${loc.search}` }} replace />
  if (mustChangePassword) return <Navigate to="/change-password" replace />
  if (menu && !menus.includes(menu)) return <Navigate to="/" replace />
  if (permission && !permissions.includes(permission)) {
    return <Result status="403" title="无操作权限" subTitle="当前账号仅有此菜单权限，请联系管理员分配相应操作权限。" />
  }
  if (anyPermission && !anyPermission.some((item) => permissions.includes(item))) {
    return <Result status="403" title="无操作权限" subTitle="当前账号仅有此菜单权限，请联系管理员分配相应操作权限。" />
  }
  return children
}

function OrganizationRoute() {
  // 主管维护权限不需要组织架构菜单；其余情况与菜单同一规则。
  const leaderManager = useAuth((state) => canManageLeaders(state))
  return <Guard {...(leaderManager ? {} : pageGuard('org:dept'))}><DeptManage /></Guard>
}

function SystemConfigRoute() {
  const storageOnly = useAuth(canOpenStorageWithoutSystemConfig)
  const guard = storageOnly ? { permission: 'storage:manage' } : pageGuard('system:config')
  return <Guard {...guard}><SysConfig storageOnly={storageOnly} /></Guard>
}

export default function App() {
  const booted = useAuth((s) => s.booted)
  const token = useAuth((s) => s.token)
  const routeLocation = useLocation()
  const portalRoute = isOemPortalPath(routeLocation.pathname)

  // 启动引导：内存中的 token 随刷新丢失，用 refresh cookie 静默换新
  useEffect(() => {
    if (!portalRoute) void bootAuth()
  }, [portalRoute])

  // 多标签页同步：其他标签登出 → 本地登出；其他标签切换账号 → 跟随刷新
  useEffect(() => {
    if (portalRoute) return
    const onStorage = (e: StorageEvent) => {
      if (e.key !== 'yf-auth' || isOemPortalPath(location.pathname)) return
      const action = decideAuthStorageSync(e.newValue, useAuth.getState())
      if (action.type === 'logout') {
        useAuth.getState().logout()
        if (location.pathname !== '/login') location.href = '/login'
      } else if (action.type === 'reload') {
        location.reload()
      } else if (action.type === 'apply') {
        // 同一账号的权限变化直接生效（菜单、路由守卫和查询缓存范围随之更新），不重载页面。
        useAuth.setState({ permissions: action.permissions, menus: action.menus, mustChangePassword: action.mustChangePassword })
      }
    }
    window.addEventListener('storage', onStorage)
    return () => window.removeEventListener('storage', onStorage)
  }, [portalRoute])

  if (!portalRoute && !booted) {
    return (
      <div className="app-boot">
        <img src="/saa-logo.svg" alt="SAA" />
        <Spin size={40} tip="正在恢复登录状态…" />
      </div>
    )
  }

  return (
    <>
    <UploadLeaveGuard />
    <UploadNavigationGuard>
    <RouteErrorBoundary>
    <Suspense fallback={<PageLoader />}>
      <Routes>
        <Route path="/login" element={<LoginRoute />} />
        <Route path="/change-password" element={<Authenticated><ChangePassword /></Authenticated>} />
        <Route path="/oem/admin/leaders" element={<Guard><Navigate to="/org/depts" replace /></Guard>} />
        {OEM_UI_ENABLED && <>
          <Route path="/oem" element={<Guard><OemInternalLayout /></Guard>}>
            <Route index element={<OemLanding />} />
            <Route path="announcements" element={<AnnouncementCenter />} />
            <Route path="announcements/:id" element={<AnnouncementDetail />} />
            <Route path="admin/announcements" element={<Guard anyPermission={ANNOUNCEMENT_MANAGEMENT_PERMISSIONS}><AnnouncementManagement /></Guard>} />
            <Route path="transfers" element={<Guard anyPermission={['oem:transfer_view', 'oem:transfer_create']}><OemTransferList /></Guard>} />
            <Route path="transfers/:id" element={<Guard anyPermission={['oem:transfer_view', 'oem:transfer_create', 'oem:flow_approve', 'oem:approval_recover']}><OemTransferDetail /></Guard>} />
            <Route path="approvals" element={<Guard anyPermission={['oem:flow_approve', 'oem:approval_recover']}><OemApprovals /></Guard>} />
            <Route path="recovery" element={<Navigate to="/oem/approvals?tab=blocked" replace />} />
            <Route path="admin/companies" element={<Navigate to={`${OUTSOURCE_MANAGEMENT_PATH}?tab=companies`} replace />} />
            <Route path={OUTSOURCE_MANAGEMENT_PATH} element={<Guard anyPermission={OUTSOURCE_MANAGEMENT_PERMISSIONS}><OutsourceManagement /></Guard>} />
            <Route path="admin/flow-templates" element={<Navigate to="/oem/admin/settings?tab=flow" replace />} />
            <Route path="admin/retention" element={<Navigate to="/oem/admin/settings?tab=retention" replace />} />
            <Route path="admin/settings" element={<Guard anyPermission={OEM_SETTINGS_PERMISSIONS}><OemSettings /></Guard>} />
            <Route path="admin/audit" element={<Guard permission="oem:audit_view"><OemAudit /></Guard>} />
          </Route>
          <Route path="/oem-portal/login" element={<PortalLogin />} />
          <Route path="/oem-portal/change-password" element={<PortalChangePassword />} />
          <Route path="/oem-portal" element={<PortalLayout />}>
            <Route index element={<Navigate to="transfers" replace />} />
            <Route path="transfers" element={<OemTransferList />} />
            <Route path="transfers/:id" element={<OemTransferDetail />} />
            <Route path="outsource" element={<PortalOutsource />} />
            <Route path="contacts" element={<PortalContacts />} />
            <Route path="announcements" element={<AnnouncementCenter />} />
            <Route path="announcements/:id" element={<AnnouncementDetail />} />
          </Route>
        </>}
        <Route path="/outsource" element={<Guard><OutsourceLayout /></Guard>}>
          <Route index element={<OutsourceLanding />} />
          <Route path="items" element={<Guard permission={OUTSOURCE_PERMISSIONS.view}><OutsourceList /></Guard>} />
          <Route path="contacts" element={<OutsourceContacts />} />
          <Route path="mails" element={<Guard permission={OUTSOURCE_PERMISSIONS.send}><OutsourceMails /></Guard>} />
          <Route path="ipms-data" element={<Guard permission={OUTSOURCE_PERMISSIONS.settings}><OutsourceIpmsData /></Guard>} />
          <Route path="settings" element={<Guard permission={OUTSOURCE_PERMISSIONS.settings}><OutsourceSettings /></Guard>} />
        </Route>
        <Route
          path="/"
          element={
            <Guard>
              <AdminLayout />
            </Guard>
          }
        >
          <Route index element={<Home />} />
          <Route path="profile" element={<Profile />} />
          <Route path="projects" element={<Guard {...pageGuard('project:list')}><ProjectList /></Guard>} />
          <Route path="projects/:id" element={<Guard {...pageGuard('project:list')}><ProjectDetail /></Guard>} />
          <Route path="suppliers" element={<Guard {...pageGuard('supplier:list')}><SupplierList /></Guard>} />
          <Route path="org/users" element={<Guard {...pageGuard('org:user')}><UserList /></Guard>} />
          <Route path="org/depts" element={<OrganizationRoute />} />
          <Route path="rbac/roles" element={<Guard {...pageGuard('rbac:role')}><RoleList /></Guard>} />
          <Route path="logs" element={<Guard {...pageGuard('log:audit')}><AuditLog /></Guard>} />
          <Route path="system/config" element={<SystemConfigRoute />} />
          <Route path="system/dictionaries" element={<Guard {...pageGuard('system:dict')}><Dictionaries /></Guard>} />
          {token ? <Route path="*" element={<NotFound />} /> : null}
        </Route>
        <Route path="*" element={<NotFound />} />
      </Routes>
    </Suspense>
    </RouteErrorBoundary>
    </UploadNavigationGuard>
    </>
  )
}
