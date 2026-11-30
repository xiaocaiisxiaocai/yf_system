import { useState, type ReactNode } from 'react'
import { Badge, Layout, Menu, Tooltip } from '@arco-design/web-react'
import { IconMenuFold, IconMenuUnfold } from '@arco-design/web-react/icon'
import { useMediaQuery } from '../hooks/useMediaQuery'

const { Sider } = Layout
const STORAGE_KEY = 'yf:sider-collapsed'
const TABLET_QUERY = '(max-width: 1279px)'

export interface NavItem {
  key: string
  label: string
  icon: ReactNode
  /** Starts the administration group; a thin rule separates it from the items above. */
  dividerBefore?: boolean
  /** A count of things waiting there (e.g. outsourcing items to mail); 0 shows nothing. */
  badge?: number
}

/** Second-level navigation menu shared by the desktop sider and the mobile drawer of every section. */
export function NavMenu({ items, selectedKey, onSelect, collapsed = false }: {
  items: NavItem[]; selectedKey?: string; onSelect: (key: string) => void; collapsed?: boolean
}) {
  return <Menu theme="dark" collapse={collapsed} selectedKeys={selectedKey ? [selectedKey] : []}
    onClickMenuItem={onSelect} style={{ width: '100%' }}>
    {items.flatMap((item) => [
      item.dividerBefore && <div key={`${item.key}:divider`} className="oem-menu-divider" role="separator" />,
      <Menu.Item key={item.key} aria-label={collapsed ? item.label : undefined} renderItemInTooltip={() => item.badge ? `${item.label}（${item.badge}）` : item.label}>
        {collapsed && Boolean(item.badge) ? <Badge className="nav-menu-badge-dot" dot count={item.badge} offset={[-2, 2]}>{item.icon}</Badge> : item.icon}
        {!collapsed && item.label}
        {!collapsed && Boolean(item.badge) && <Badge className="nav-menu-badge" count={item.badge} maxCount={99} />}
      </Menu.Item>,
    ])}
  </Menu>
}

/**
 * Desktop second-level sider used by every section (collaboration, ODM/OEMA, outsourcing, vendor portal).
 * The collapsed state is one per-browser preference shared by all sections.
 */
export default function NavSider({ items, selectedKey, onSelect }: {
  items: NavItem[]; selectedKey?: string; onSelect: (key: string) => void
}) {
  // 用户没有手动选择过时，平板宽度（桌面侧栏仍显示的 901–1279px）自动收起为图标栏，把宽度让给内容。
  const [preference, setPreference] = useState<boolean | null>(() => {
    try {
      const stored = window.localStorage.getItem(STORAGE_KEY)
      return stored === null ? null : stored === 'true'
    } catch { return null }
  })
  const tablet = useMediaQuery(TABLET_QUERY)
  const collapsed = preference ?? tablet
  const toggle = () => {
    const next = !collapsed
    setPreference(next)
    try { window.localStorage.setItem(STORAGE_KEY, String(next)) } catch { /* 本地存储不可用时仍保留当前会话状态 */ }
  }
  return <Sider className={`layout-sider${collapsed ? ' layout-sider--collapsed' : ''}`} width={200} collapsedWidth={64}
    collapsed={collapsed} collapsible trigger={null} theme="dark">
    <NavMenu items={items} selectedKey={selectedKey} onSelect={onSelect} collapsed={collapsed} />
    <Tooltip content="展开侧边栏" position="right" disabled={!collapsed}>
      <button className="layout-sider-toggle" type="button" aria-label={collapsed ? '展开侧边栏' : '折叠侧边栏'} aria-expanded={!collapsed} onClick={toggle}>
        {collapsed ? <IconMenuUnfold /> : <><IconMenuFold /><span>收起导航</span></>}
      </button>
    </Tooltip>
  </Sider>
}
