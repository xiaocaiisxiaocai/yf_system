import { fireEvent, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import OverdueTag from '../components/OverdueTag'
import ResponsiveFilters from '../components/ResponsiveFilters'
import StatusTag from '../components/StatusTag'
import ToolbarMenuButton from '../components/ToolbarMenuButton'

afterEach(() => vi.unstubAllGlobals())

function mockPhone(matches: boolean) {
  vi.stubGlobal('matchMedia', (query: string) => ({
    matches, media: query, addEventListener: () => {}, removeEventListener: () => {},
  }))
}

describe('StatusTag', () => {
  it('ACTIVE 显示启用，其余一律显示停用', () => {
    const view = render(<><StatusTag status="ACTIVE" /><StatusTag status="DISABLED" /><StatusTag status="WHATEVER" /></>)
    expect(view.getAllByText('启用')).toHaveLength(1)
    expect(view.getAllByText('停用')).toHaveLength(2)
  })
})

describe('OverdueTag', () => {
  it('不是进行中或没有日期时不显示', () => {
    const view = render(<><OverdueTag date="2020-01-01" status="COMPLETED" /><OverdueTag date={null} status="IN_PROGRESS" /></>)
    expect(view.container).toBeEmptyDOMElement()
  })

  it('进行中且已过需求完成日期时显示逾期天数', () => {
    render(<OverdueTag date="2020-01-01" status="IN_PROGRESS" />)
    expect(screen.getByText(/^逾期 \d+ 天$/)).toBeInTheDocument()
  })
})

describe('ToolbarMenuButton', () => {
  it('没有可见菜单项时不渲染', () => {
    const view = render(<ToolbarMenuButton label="导入" items={[false, null, undefined]} />)
    expect(view.container).toBeEmptyDOMElement()
  })

  it('点开后选择菜单项，触发对应操作', async () => {
    const user = userEvent.setup()
    const onCompanies = vi.fn()
    const onAccounts = vi.fn()
    render(<ToolbarMenuButton label="导入" items={[
      { key: 'companies', label: '导入厂商', onClick: onCompanies },
      false,
      { key: 'accounts', label: '导入账号', onClick: onAccounts },
    ]} />)
    await user.click(screen.getByRole('button', { name: /导入/ }))
    // Arco 的下拉层在 jsdom 里带着进场动画的 pointer-events: none，直接派发点击。
    fireEvent.click(await screen.findByText('导入账号'))
    expect(onAccounts).toHaveBeenCalledTimes(1)
    expect(onCompanies).not.toHaveBeenCalled()
  })
})

describe('ResponsiveFilters', () => {
  it('桌面宽度直接显示全部筛选项', () => {
    mockPhone(false)
    render(<ResponsiveFilters primary={<span>搜索</span>}><span>状态筛选</span></ResponsiveFilters>)
    expect(screen.getByText('搜索')).toBeInTheDocument()
    expect(screen.getByText('状态筛选')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /筛选/ })).toBeNull()
  })

  it('手机宽度只显示搜索和「筛选」按钮，点开后才展开其余筛选项', async () => {
    mockPhone(true)
    const user = userEvent.setup()
    render(<ResponsiveFilters primary={<span>搜索</span>} active><span>状态筛选</span></ResponsiveFilters>)
    expect(screen.getByText('搜索')).toBeInTheDocument()
    expect(screen.queryByText('状态筛选')).toBeNull()
    const toggle = screen.getByRole('button', { name: '筛选（已设置）' })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    await user.click(toggle)
    expect(screen.getByText('状态筛选')).toBeInTheDocument()
    expect(toggle).toHaveAttribute('aria-expanded', 'true')
  })
})
