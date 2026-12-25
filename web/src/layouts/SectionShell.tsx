import { Suspense, useRef, useState, type ReactNode } from 'react'
import { Button, Drawer, Layout } from '@arco-design/web-react'
import { IconMenu } from '@arco-design/web-react/icon'
import { Outlet, useLocation, useNavigate } from 'react-router-dom'
import PageLoader from '../components/PageLoader'
import RouteErrorBoundary from '../components/RouteErrorBoundary'
import AppRail, { type BusinessLine } from './AppRail'
import NavSider, { NavMenu, type NavItem } from './NavSider'
import './SectionShell.css'

const { Header, Content } = Layout

export interface MenuEntry {
  path: string; label: string; icon: ReactNode; visible: boolean; admin?: boolean
  /** Shown as a count next to the label; with `to`, a click opens that address (e.g. a filtered list) instead of `path`. */
  badge?: number; to?: string
}

/**
 * Shell for work order collaboration and the vendor portal: its own header
 * title and second-level menu. The `oem-shell` class carries the section card styling shared by these areas.
 */
export default function SectionShell({ title, shortTitle, subtitle, menu, account, line }: {
  title: string; /** 手机宽度下顶栏显示的简称，避免长标题被截成 `ODM/OE…`。 */ shortTitle?: string; subtitle?: string; menu: MenuEntry[]; account: ReactNode; line?: BusinessLine
}) {
  const navigate = useNavigate()
  const location = useLocation()
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false)
  const mobileMenuTrigger = useRef<HTMLElement | null>(null)
  const items = menu.filter((item) => item.visible)
  const selected = items.filter(({ path }) => location.pathname === path || location.pathname.startsWith(`${path}/`))
    .sort((a, b) => b.path.length - a.path.length)[0]?.path
  const target = (key: string) => items.find((item) => item.path === key)?.to ?? key
  // 只有业务线切换、没有二级菜单时，手机上也要能打开导航抽屉。
  const hasNavigation = items.length > 0 || Boolean(line)
  const navItems: NavItem[] = items.map((item, index) => ({
    key: item.path, label: item.label, icon: item.icon, badge: item.badge,
    // A thin rule separates daily work from administration; no heading text.
    dividerBefore: item.admin && index > 0 && !items[index - 1].admin,
  }))
  return (
    <Layout className="layout-shell oem-shell">
      <Header className="layout-header">
        {hasNavigation && <Button ref={(node) => { mobileMenuTrigger.current = node as HTMLElement | null }}
          className="mobile-menu-trigger" type="text" aria-label="打开导航菜单" aria-expanded={mobileMenuOpen}
          icon={<IconMenu />} onClick={() => setMobileMenuOpen(true)} />}
        <div className="layout-logo" title={subtitle ? `${title} · ${subtitle}` : title}>
          <img src="/saa-logo.svg" alt="SAA" />
          <span className="layout-brand-title">{shortTitle ? <><span className="layout-brand-full">{title}</span><span className="layout-brand-short">{shortTitle}</span></> : title}</span>
          {subtitle && <span className="layout-brand-subtitle">{subtitle}</span>}
        </div>
        <div className="layout-header-account">{account}</div>
      </Header>
      <Layout className="layout-main">
        {line && <AppRail active={line} />}
        {items.length > 0 && <NavSider items={navItems} selectedKey={selected} onSelect={(key) => navigate(target(key))} />}
        {/* 导航不走 transition（见 AppRouter），新页面的分包没到时只在内容区显示加载，导航栏保持不动。 */}
        <Content className="layout-content"><RouteErrorBoundary><Suspense fallback={<PageLoader />}><Outlet /></Suspense></RouteErrorBoundary></Content>
      </Layout>
      {hasNavigation && <Drawer className="mobile-nav-drawer" title={(
        <div className="drawer-brand"><img className="drawer-logo" src="/saa-logo.svg" alt="SAA" /><span>{title}</span></div>
      )} placement="left" width={240} visible={mobileMenuOpen} footer={null} unmountOnExit focusLock autoFocus
        onCancel={() => setMobileMenuOpen(false)} afterClose={() => mobileMenuTrigger.current?.focus({ preventScroll: true })}>
        {line && <AppRail active={line} variant="drawer" onNavigate={() => setMobileMenuOpen(false)} />}
        <NavMenu items={navItems} selectedKey={selected} onSelect={(key) => { navigate(target(key)); setMobileMenuOpen(false) }} />
      </Drawer>}
    </Layout>
  )
}
