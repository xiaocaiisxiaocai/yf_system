import { useState, type ReactNode } from 'react'
import { Button, Space } from '@arco-design/web-react'
import { IconFilter } from '@arco-design/web-react/icon'
import { useMediaQuery } from '../hooks/useMediaQuery'

/**
 * 列表页的筛选控件：桌面宽度照常排成一行；手机宽度只常驻 `primary`（通常是搜索框）和一个「筛选」按钮，
 * 其余筛选项点开后才展开，避免筛选区占掉大半个屏幕。
 */
export default function ResponsiveFilters({ primary, active = false, children }: {
  primary?: ReactNode
  /** 是否已设置了折叠起来的筛选项；用来在按钮上提示。 */
  active?: boolean
  children: ReactNode
}) {
  const mobile = useMediaQuery('(max-width: 767px)')
  const [open, setOpen] = useState(false)
  if (!mobile) return <Space wrap>{primary}{children}</Space>
  return (
    <div className="mobile-filters">
      <div className="mobile-filters-bar">
        {primary}
        <Button icon={<IconFilter />} aria-expanded={open} onClick={() => setOpen((current) => !current)}>
          筛选{active ? '（已设置）' : ''}
        </Button>
      </div>
      {open && <div className="mobile-filters-body">{children}</div>}
    </div>
  )
}
