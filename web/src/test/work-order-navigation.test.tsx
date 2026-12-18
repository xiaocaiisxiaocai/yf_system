import { render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import http from '../api/client'
import App from '../App'
import AppRail from '../layouts/AppRail'
import { OemInternalLayout } from '../oem/layouts/OemLayouts'
import OutsourceLayout, { OutsourceLanding } from '../outsource/OutsourceLayout'
import { useSendQueue } from '../outsource/sendQueue'
import { useAuth } from '../store/auth'

const features = vi.hoisted(() => ({ OEM_UI_ENABLED: true }))
vi.mock('../features', () => features)

const employee = {
  id: 6, employeeNo: 'E06', realName: '导航测试员', email: 'nav@example.test',
  userType: 'INTERNAL' as const, supplierId: null, isSystemAdmin: false,
}
const allScreens = ['外发工令', '文件传递单', '审批', '对接联络表', '公告中心', '记录', 'IPMS 资料', '外协管理设定', '外发工令设定']
const allGrants = ['outsource:contact_view', 'outsource:view', 'oem:transfer_view', 'oem:flow_approve', 'outsource:send', 'outsource:mail_view', 'outsource:settings', 'outsource:field_settings', 'outsource:ipms_settings', 'outsource:ipms_view', 'oem:notify_manage', 'oem:audit_view', 'announcement:publish']

function Location() {
  const { pathname, search } = useLocation()
  return <output aria-label="当前地址">{pathname}{search}</output>
}

function renderWorkArea(initialPath = '/outsource/items') {
  return render(
    <MemoryRouter initialEntries={[initialPath]}>
      <Routes>
        <Route path="/profile" element={<AppRail active="collaboration" />} />
        <Route path="/oem/*" element={<OemInternalLayout />} />
        <Route path="/outsource" element={<OutsourceLayout />}>
          <Route index element={<OutsourceLanding />} />
          <Route path="*" element={null} />
        </Route>
      </Routes>
      <Location />
    </MemoryRouter>,
  )
}

function menuLabels() {
  return screen.queryAllByRole('menuitem').map((item) => item.textContent)
}

describe('工令协作模块导航', () => {
  beforeEach(() => {
    features.OEM_UI_ENABLED = true
    useAuth.setState({ user: employee, token: 'nav', permissions: [], })
    useSendQueue.setState({ count: 0 })
    vi.spyOn(http, 'get').mockResolvedValue({ data: { count: 0 } })
  })
  afterEach(() => { vi.restoreAllMocks() })

  it.each([true, false])('仅能查看外发邮件记录时可打开记录直链（OEM=%s）', async (enabled) => {
    features.OEM_UI_ENABLED = enabled
    useAuth.setState({ booted: true, permissions: ['outsource:mail_view'] })
    vi.mocked(http.get).mockImplementation((url: string) => Promise.resolve({
      data: url === '/outsource/mails' ? { list: [], total: 0, page: 1, pageSize: 100 } : [],
    } as never))
    render(<MemoryRouter initialEntries={['/oem/records']}><App /></MemoryRouter>)
    expect(await screen.findByText('暂无发送记录')).toBeVisible()
    expect(screen.queryByRole('menuitem', { name: '外发工令' })).not.toBeInTheDocument()
  })

  it.each(['outsource:send', 'outsource:mail_retry'])('只有 %s 时拒绝记录直链', async (permission) => {
    useAuth.setState({ booted: true, permissions: [permission] })
    render(<MemoryRouter initialEntries={['/oem/records']}><App /></MemoryRouter>)
    expect(await screen.findByText(/没有 ODM\/OEM工令协作 的可用功能/)).toBeVisible()
    expect(http.get).not.toHaveBeenCalled()
  })

  it('两个路由树使用相同标题、菜单顺序与管理分组，跨区后高亮随路由更新', async () => {
    const user = userEvent.setup()
    useAuth.setState({ permissions: allGrants })
    renderWorkArea('/oem/transfers/18')
    expect(menuLabels()).toEqual(allScreens)
    expect(screen.getByText('ODM/OEM工令协作')).toBeVisible()
    expect(screen.getByRole('menuitem', { name: '文件传递单' })).toHaveClass('arco-menu-selected')
    expect(screen.getByRole('separator').nextElementSibling).toBe(screen.getByRole('menuitem', { name: 'IPMS 资料' }))
    await user.click(screen.getByRole('menuitem', { name: '外发工令' }))
    expect(screen.getByLabelText('当前地址')).toHaveTextContent(/^\/outsource\/items$/)
    expect(screen.getByText('ODM/OEM工令协作')).toBeVisible()
    expect(menuLabels()).toEqual(allScreens)
    expect(screen.getByRole('menuitem', { name: '外发工令' })).toHaveClass('arco-menu-selected')
    await user.click(screen.getByRole('menuitem', { name: '外协管理设定' }))
    expect(screen.getByLabelText('当前地址')).toHaveTextContent('/oem/admin/outsource-settings')
    expect(screen.getByRole('menuitem', { name: '外协管理设定' })).toHaveClass('arco-menu-selected')
  })

  it.each([
    ['', []],
    ['outsource:view', ['外发工令']],
    ['outsource:sync_view', ['IPMS 同步明细']],
    ['outsource:sync_view,outsource:view', ['外发工令']],
    // 有厂商目录权限的人在「外协管理设定」里看联络表，不再多一个入口。
    ['outsource:view,outsource:contact_view,oem:directory_view', ['外发工令', '外协管理设定']],
    ['outsource:fill', []],
    ['outsource:send', []],
    ['outsource:mail_retry', []],
    ['outsource:mail_view', ['记录']],
    ['outsource:settings,outsource:field_settings,outsource:ipms_settings', ['外协管理设定', '外发工令设定']],
    // 看 IPMS 资料与改连接设置各自授权。
    ['outsource:ipms_view', ['IPMS 资料']],
    ['oem:company_manage', ['外协管理设定']],
    ['oem:account_manage', ['外协管理设定']],
    ['oem:directory_view', ['外协管理设定']],
    ['oem:transfer_create', ['文件传递单']],
    ['oem:approval_recover', ['审批']],
    ['oem:file_policy_manage', ['审批']],
    ['oem:audit_view', ['记录']],
    ['outsource:spec_read_log', ['记录']],
    ['outsource:spec_download_log', ['记录']],
    ['outsource:contact_view', ['对接联络表']],
    ['outsource:contact_manage', []],
    ['outsource:view,outsource:contact_view', ['外发工令', '对接联络表']],
    ['announcement:view', ['公告中心']],
    ['announcement:reads', ['公告中心']],
  ] as [string, string[]][])('仅显示权限 %s 可用的菜单', (permission, expected) => {
    useAuth.setState({ permissions: permission ? permission.split(',') : [] })
    renderWorkArea()
    expect(menuLabels()).toEqual(expected)
  })

  it.each([
    ['oem:transfer_create', '/oem/transfers'],
    ['oem:directory_view', '/oem/admin/outsource-settings'],
    ['outsource:settings', '/outsource/settings'],
    ['outsource:ipms_view', '/outsource/ipms-data'],
    ['outsource:mail_view', '/oem/records'],
    ['outsource:spec_read_log', '/oem/records'],
    ['outsource:spec_download_log', '/oem/records'],
    ['outsource:contact_view', '/outsource/contacts'],
    ['outsource:sync_view', '/outsource/sync-details'],
    ['announcement:view', '/oem/announcements'],
    ['outsource:view', '/outsource/items'],
  ])('切换栏按权限 %s 进入 %s', async (permission, path) => {
    const user = userEvent.setup()
    useAuth.setState({ permissions: [permission] })
    renderWorkArea('/profile')
    await user.click(screen.getByRole('button', { name: 'ODM/OEM工令协作' }))
    expect(screen.getByLabelText('当前地址').textContent).toBe(path)
  })

  it.each([
    ['outsource:view', '/outsource/items'],
    ['outsource:mail_view', '/oem/records'],
    ['outsource:spec_read_log', '/oem/records'],
    ['outsource:spec_download_log', '/oem/records'],
    ['outsource:settings', '/outsource/settings'],
    ['outsource:ipms_view', '/outsource/ipms-data'],
    ['oem:approval_recover', '/oem/approvals'],
  ])('外发根路径按授权 %s 进入 %s', (permission, home) => {
    useAuth.setState({ permissions: permission ? [permission] : [] })
    renderWorkArea('/outsource')
    expect(screen.getByLabelText('当前地址').textContent).toBe(home)
  })

  it('发送人点击带有队列数量的外发工令时打开待发送筛选', async () => {
    const user = userEvent.setup()
    vi.mocked(http.get).mockResolvedValue({ data: { count: 3 } })
    useAuth.setState({ permissions: ['oem:transfer_view', 'outsource:view', 'outsource:send'] })
    renderWorkArea('/oem/transfers')
    const item = screen.getByRole('menuitem', { name: /^外发工令/ })
    expect(await within(item).findByText('3')).toBeVisible()
    await user.click(item)
    expect(screen.getByLabelText('当前地址').textContent).toBe('/outsource/items?sendQueue=1')
  })

  it('关闭 OEM 时模块仍然可进入，只显示外发工令相关菜单', async () => {
    features.OEM_UI_ENABLED = false
    const user = userEvent.setup()
    useAuth.setState({ permissions: allGrants })
    renderWorkArea('/profile')
    await user.click(screen.getByRole('button', { name: 'ODM/OEM工令协作' }))
    expect(screen.getByLabelText('当前地址').textContent).toBe('/outsource/items')
    expect(menuLabels()).toEqual(['外发工令', '对接联络表', '记录', 'IPMS 资料', '外发工令设定'])
  })
})
