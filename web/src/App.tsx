import { ANNOUNCEMENT_CENTER_PERMISSIONS } from './announcements/announcementPermissions'
import { lazy, Suspense, useEffect } from 'react'
import { Navigate, Route, Routes, useLocation } from 'react-router-dom'
import { Result, Spin } from '@arco-design/web-react'
import SessionRecoveryScreen from './components/SessionRecoveryScreen'
import { useAuth } from './store/auth'
import { bootAuth, refreshSessionPermissions, isOemPortalPath, isSafeLoginReturnPath, retryBootAuth } from './api/client'
import { OEM_LOG_PERMISSIONS, OEM_SETTINGS_PERMISSIONS, OUTSOURCE_MANAGEMENT_PATH, OUTSOURCE_MANAGEMENT_PERMISSIONS } from './oem/oemNavigation'
import { OUTSOURCE_PERMISSIONS, OUTSOURCE_SETTINGS_PAGE_PERMISSIONS } from './outsource/outsourceNavigation'
import { OEM_UI_ENABLED } from './features'
import { decideAuthStorageSync } from './store/authStorageSync'
import RouteErrorBoundary from './components/RouteErrorBoundary'
import { isStorageOnly, pageGuard } from './layouts/navigation'
import UploadLeaveGuard from './components/UploadLeaveGuard'
import UploadNavigationGuard from './components/UploadNavigationGuard'
import AppUpdateNotice from './components/AppUpdateNotice'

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
const OutsourceManagement = lazy(() => import('./oem/pages/admin/OutsourceManagementPage'))
const OemRecords = lazy(() => import('./oem/pages/OemHubs').then((m) => ({ default: m.RecordsHub })))
const OutsourceMails = lazy(() => import('./outsource/pages/OutsourceMailsPage'))
const ContactSheetPage = lazy(() => import('./outsource/contactSheet/ContactSheetPage'))
const OutsourceLayout = lazy(() => import('./outsource/OutsourceLayout'))
const OutsourceLanding = lazy(() => import('./outsource/OutsourceLayout').then((m) => ({ default: m.OutsourceLanding })))
const OutsourceSyncDetails = lazy(() => import('./outsource/pages/OutsourceSettingsPage').then(m => ({ default: m.SyncDetailsPage })))
const OutsourceSettings = lazy(() => import('./outsource/pages/OutsourceSettingsPage'))
const OutsourceList = lazy(() => import('./outsource/pages/OutsourceListPage'))
const PortalContacts = lazy(() => import('./oem/pages/PortalContactsPage'))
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

export function Guard({ children, permission, anyPermission }: { children: JSX.Element; permission?: string; anyPermission?: string[] }) {
  const token = useAuth((state) => state.token)
  const bootUnavailable = useAuth((state) => state.bootUnavailable)
  const logout = useAuth((state) => state.logout)
  const mustChangePassword = useAuth((state) => state.mustChangePassword)
  const permissions = useAuth((state) => state.permissions)
  const loc = useLocation()
  if (!token && bootUnavailable) return <SessionRecoveryScreen onRetry={retryBootAuth} onRelogin={logout} />
  if (!token) return <Navigate to="/login" state={{ from: `${loc.pathname}${loc.search}` }} replace />
  if (mustChangePassword) return <Navigate to="/change-password" replace />
  if (permission && !permissions.includes(permission)) {
    return <Result status="403" title="无操作权限" subTitle="当前账号没有访问此页面的权限，请联系管理员分配。" />
  }
  if (anyPermission && !anyPermission.some((item) => permissions.includes(item))) {
    return <Result status="403" title="无操作权限" subTitle="当前账号没有访问此页面的权限，请联系管理员分配。" />
  }
  return children
}

function OrganizationRoute() {
  return <Guard {...pageGuard('depts')}><DeptManage /></Guard>
}

function SystemConfigRoute() {
  const storageOnly = useAuth(isStorageOnly)
  return <Guard {...pageGuard('system')}><SysConfig storageOnly={storageOnly} /></Guard>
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
        useAuth.setState({ permissions: action.permissions, mustChangePassword: action.mustChangePassword })
      }
    }
    const onReturn = () => {
      if (document.visibilityState === 'visible') void refreshSessionPermissions()
    }
    // An idle open panel makes no API requests, so it may never receive a 403 after revocation.
    const timer = token ? window.setInterval(onReturn, 30_000) : undefined
    document.addEventListener('visibilitychange', onReturn)
    window.addEventListener('storage', onStorage)
    return () => {
      window.clearInterval(timer)
      document.removeEventListener('visibilitychange', onReturn)
      window.removeEventListener('storage', onStorage)
    }
  }, [portalRoute, token])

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
    <AppUpdateNotice />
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
            <Route path="announcements" element={<Guard anyPermission={[...ANNOUNCEMENT_CENTER_PERMISSIONS]}><AnnouncementCenter /></Guard>} />
            <Route path="announcements/:id" element={<Guard permission="announcement:view"><AnnouncementDetail /></Guard>} />
            <Route path="transfers" element={<Guard anyPermission={['oem:transfer_view', 'oem:transfer_create']}><OemTransferList /></Guard>} />
            <Route path="transfers/:id" element={<Guard anyPermission={['oem:transfer_view', 'oem:transfer_create', 'oem:flow_approve', 'oem:approval_recover']}><OemTransferDetail /></Guard>} />
            <Route path="approvals" element={<Guard anyPermission={['oem:flow_approve', 'oem:approval_recover', ...OEM_SETTINGS_PERMISSIONS]}><OemApprovals /></Guard>} />
            <Route path="recovery" element={<Navigate to="/oem/approvals?tab=blocked" replace />} />
            <Route path="admin/companies" element={<Navigate to={`${OUTSOURCE_MANAGEMENT_PATH}?tab=companies`} replace />} />
            <Route path={OUTSOURCE_MANAGEMENT_PATH} element={<Guard anyPermission={OUTSOURCE_MANAGEMENT_PERMISSIONS}><OutsourceManagement /></Guard>} />
            <Route path="admin/flow-templates" element={<Navigate to="/oem/approvals?tab=flow" replace />} />
            <Route path="admin/retention" element={<Navigate to="/oem/approvals?tab=retention" replace />} />
            <Route path="records" element={<Guard anyPermission={[OUTSOURCE_PERMISSIONS.mailView, ...OEM_LOG_PERMISSIONS]}><OemRecords /></Guard>} />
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
        {!OEM_UI_ENABLED && <Route path="/oem" element={<Guard><OutsourceLayout /></Guard>}>
          <Route path="records" element={<Guard permission={OUTSOURCE_PERMISSIONS.mailView}><OutsourceMails /></Guard>} />
        </Route>}
        <Route path="/outsource" element={<Guard><OutsourceLayout /></Guard>}>
          <Route index element={<OutsourceLanding />} />
          <Route path="items" element={<Guard permission={OUTSOURCE_PERMISSIONS.view}><OutsourceList /></Guard>} />
          <Route path="contacts" element={<Guard permission={OUTSOURCE_PERMISSIONS.contactView}><ContactSheetPage /></Guard>} />
          <Route path="sync-details" element={<Guard permission={OUTSOURCE_PERMISSIONS.syncView}><OutsourceSyncDetails /></Guard>} />
          <Route path="ipms-data" element={<Guard permission={OUTSOURCE_PERMISSIONS.ipmsView}><OutsourceIpmsData /></Guard>} />
          <Route path="settings" element={<Guard anyPermission={OUTSOURCE_SETTINGS_PAGE_PERMISSIONS}><OutsourceSettings /></Guard>} />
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
          <Route path="projects" element={<Guard {...pageGuard('projects')}><ProjectList /></Guard>} />
          <Route path="projects/:id" element={<Guard {...pageGuard('projects')}><ProjectDetail /></Guard>} />
          <Route path="suppliers" element={<Guard {...pageGuard('suppliers')}><SupplierList /></Guard>} />
          <Route path="org/users" element={<Guard {...pageGuard('users')}><UserList /></Guard>} />
          <Route path="org/depts" element={<OrganizationRoute />} />
          <Route path="rbac/roles" element={<Guard {...pageGuard('roles')}><RoleList /></Guard>} />
          <Route path="logs" element={<Guard {...pageGuard('logs')}><AuditLog /></Guard>} />
          <Route path="system/config" element={<SystemConfigRoute />} />
          <Route path="system/dictionaries" element={<Guard {...pageGuard('dictionaries')}><Dictionaries /></Guard>} />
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
