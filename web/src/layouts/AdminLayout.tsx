import { Suspense, useRef, useState } from 'react'
import { Layout, Button, Drawer } from '@arco-design/web-react'
import {
  IconHome,
  IconFile,
  IconUserGroup,
  IconUser,
  IconMindMapping,
  IconSafe,
  IconHistory,
  IconSettings,
  IconBook,
  IconMenu,
} from '@arco-design/web-react/icon'
import { Outlet, useLocation, useNavigate } from 'react-router-dom'
import { useShallow } from 'zustand/react/shallow'
import { useAuth } from '../store/auth'
import CollaborationNotifications from '../components/CollaborationNotifications'
import PageLoader from '../components/PageLoader'
import RouteErrorBoundary from '../components/RouteErrorBoundary'
import AccountMenu from '../components/AccountMenu'
import AppRail from './AppRail'
import NavSider, { NavMenu } from './NavSider'
import { businessHomes, collaborationPages } from './navigation'

const { Header, Content } = Layout

const MENU_ICONS = {
  dashboard: <IconHome />, projects: <IconFile />, suppliers: <IconUserGroup />,
  users: <IconUser />, depts: <IconMindMapping />, roles: <IconSafe />,
  logs: <IconHistory />, system: <IconSettings />, dictionaries: <IconBook />,
}

export default function AdminLayout() {
  const { generation, permissions, token, user } = useAuth(useShallow((state) => ({
    generation: state.generation,
    permissions: state.permissions,
    token: state.token,
    user: state.user,
  })))
  const nav = useNavigate()
  const loc = useLocation()
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false)
  const mobileMenuTrigger = useRef<HTMLElement | null>(null)

  const items = collaborationPages({ permissions, user })
  const hasMenus = items.length > 0
  const homes = businessHomes({ permissions, user })
  const hasNavigation = hasMenus || Boolean(homes.workOrder)
  const canUseCollaboration = Boolean(
    token && permissions.includes('project:view'),
  )
  const selected =
    items
      .filter((m) => (m.path === '/'
        ? loc.pathname === '/'
        : m.path === '/projects'
          ? loc.pathname.startsWith('/projects')
          : loc.pathname.startsWith(m.path)))
      .map((m) => m.path)
      .slice(0, 1) || []

  const navItems = items.map((m) => ({ key: m.path, label: m.label, icon: MENU_ICONS[m.code] }))

  return (
    <Layout className="layout-shell">
      <Header className="layout-header">
        {hasNavigation && <Button
          ref={(node) => { mobileMenuTrigger.current = node as HTMLElement | null }}
          className="mobile-menu-trigger"
          type="text"
          aria-label="打开导航菜单"
          aria-expanded={mobileMenuOpen}
          icon={<IconMenu />}
          onClick={() => setMobileMenuOpen(true)}
        />}
        <div className="layout-logo" title="供应商协作平台">
          <img src="/saa-logo.svg" alt="SAA" />
          <span>供应商协作平台</span>
        </div>
        <div className="layout-header-account">
          {canUseCollaboration && <CollaborationNotifications key={`${generation}:${user?.id}`} />}
          <AccountMenu />
        </div>
      </Header>
      <Layout className="layout-main">
        <AppRail active="collaboration" />
        {hasMenus && <NavSider items={navItems} selectedKey={selected[0]} onSelect={(key) => nav(key)} />}
        <Content className="layout-content">
          <RouteErrorBoundary>
            {/* 导航不走 transition（见 AppRouter），新页面的分包没到时只在内容区显示加载，导航栏保持不动。 */}
            <Suspense fallback={<PageLoader />}><Outlet /></Suspense>
          </RouteErrorBoundary>
        </Content>
      </Layout>
      {hasNavigation && <Drawer
        className="mobile-nav-drawer"
        title={(
          <div className="drawer-brand">
            <img className="drawer-logo" src="/saa-logo.svg" alt="SAA" />
            <span>供应商协作平台</span>
          </div>
        )}
        placement="left"
        width={240}
        visible={mobileMenuOpen}
        footer={null}
        unmountOnExit
        focusLock
        autoFocus
        onCancel={() => setMobileMenuOpen(false)}
        afterClose={() => mobileMenuTrigger.current?.focus({ preventScroll: true })}
      >
        <AppRail active="collaboration" variant="drawer" onNavigate={() => setMobileMenuOpen(false)} />
        {hasMenus && <NavMenu items={navItems} selectedKey={selected[0]} onSelect={(key) => { nav(key); setMobileMenuOpen(false) }} />}
      </Drawer>}
    </Layout>
  )
}
