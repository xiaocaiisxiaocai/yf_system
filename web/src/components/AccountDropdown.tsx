import type { ReactNode } from 'react'
import { Avatar, Dropdown, Menu } from '@arco-design/web-react'
import { IconDown } from '@arco-design/web-react/icon'

export interface AccountMenuEntry { key: string; label: string; icon: ReactNode }

/** 顶栏账号菜单的外观：内部端与供应商门户共用，只有账号名和菜单项不同。 */
export default function AccountDropdown({ name, title, items, onSelect }: {
  name: string | undefined
  /** 悬停提示，默认是账号名。 */
  title?: string
  items: AccountMenuEntry[]
  onSelect: (key: string) => void
}) {
  return (
    <Dropdown
      trigger="click"
      droplist={
        <Menu onClickMenuItem={onSelect}>
          {items.map((item) => (
            <Menu.Item key={item.key}>
              <span style={{ marginRight: 8 }}>{item.icon}</span>
              {item.label}
            </Menu.Item>
          ))}
        </Menu>
      }
    >
      <button className="layout-profile" type="button" aria-label={`账号菜单：${name || '当前用户'}`}>
        <Avatar size={30} style={{ background: 'rgb(var(--primary-6))' }}>
          {name?.slice(0, 1)}
        </Avatar>
        <span title={title ?? name}>{name}</span>
        <IconDown />
      </button>
    </Dropdown>
  )
}
