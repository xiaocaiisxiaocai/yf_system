import { act, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import App from '../App'
import http from '../api/client'
import * as sessionApi from '../api/client'
import AdminLayout from '../layouts/AdminLayout'
import AppRail from '../layouts/AppRail'
import { businessHomes, canManageLeaders, collaborationPages, COLLABORATION_PAGES, pageGuard } from '../layouts/navigation'
import Home from '../pages/Home'
import { useAuth, type UserBrief } from '../store/auth'

const internalUser: UserBrief = {
  id: 71, employeeNo: 'NAV71', realName: '导航测试员工', email: 'navigation@example.test',
  userType: 'INTERNAL', supplierId: null, isSystemAdmin: false,
}

function CurrentLocation() {
  const location = useLocation()
  return <output aria-label="当前地址">{location.pathname}</output>
}

function renderShell(path = '/') {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route element={<AdminLayout />}>
          <Route path="/" element={<Home />} />
          <Route path="/profile" element={<h1>个人资料页面</h1>} />
        </Route>
        <Route path="/oem/records" element={<><AppRail active="workOrder" /><h1>OEM 审计页面</h1></>} />
        <Route path="/oem/announcements" element={<><AppRail active="workOrder" /><h1>公告页面</h1></>} />
        <Route path="/outsource/items" element={<><AppRail active="workOrder" /><h1>外发工令页面</h1></>} />
        <Route path="/org/depts" element={<h1>组织架构页面</h1>} />
      </Routes>
      <CurrentLocation />
    </MemoryRouter>,
  )
}

describe('按可用功能决定模块导航与首页', () => {
  beforeEach(() => {
    useAuth.setState({
      token: 'navigation-test-token', user: internalUser, permissions: [],
      mustChangePassword: false, booted: true, generation: 71,
    })
  })

  afterEach(() => { vi.restoreAllMocks() })

  it.each([[], ['outsource'], ['outsource:send'], ['outsource:export', 'outsource:import', 'outsource:delete', 'outsource:date_import']].map(permissions => ({ permissions })))(
    '没有查看权时拦截清单直链且不请求数据 $permissions', async ({ permissions }) => {
      useAuth.setState({ permissions })
      const get = vi.spyOn(http, 'get')
      render(<MemoryRouter initialEntries={['/outsource/items?sendQueue=1']}><App /></MemoryRouter>)
      expect(await screen.findByText(/没有 ODM\/OEM工令协作 的可用功能/)).toBeVisible()
      expect(screen.queryByRole('menuitem', { name: '外发工令' })).not.toBeInTheDocument()
      expect(screen.queryByRole('menuitem', { name: '公告中心' })).not.toBeInTheDocument()
      expect(get).not.toHaveBeenCalled()
    })

  it('只有外发查看权限时首页进入外发工令，没有无意义的单模块切换', async () => {
    useAuth.setState({ permissions: ['outsource:view'] })
    renderShell()
    expect(await screen.findByRole('heading', { name: '外发工令页面' })).toBeInTheDocument()
    expect(screen.getByRole('status', { name: '当前地址' })).toHaveTextContent('/outsource/items')
    expect(screen.queryByText('暂未开通功能权限')).not.toBeInTheDocument()
    expect(screen.queryByRole('navigation', { name: '业务切换' })).not.toBeInTheDocument()
  })

  it('仅有 OEM 权限时首页进入其获授权页面，当前只有一个模块时隐藏切换栏', async () => {
    useAuth.setState({ permissions: ['oem:audit_view'] })
    renderShell()
    expect(await screen.findByRole('heading', { name: 'OEM 审计页面' })).toBeInTheDocument()
    expect(screen.getByRole('status', { name: '当前地址' })).toHaveTextContent('/oem/records')
    expect(screen.queryByRole('navigation', { name: '业务切换' })).not.toBeInTheDocument()
    expect(screen.queryByText('暂未开通功能权限')).not.toBeInTheDocument()
  })

  it('跨模块切换栏中仅有一个工令协作入口', async () => {
    useAuth.setState({ permissions: ['user:manage', 'oem:audit_view'] })
    renderShell('/oem/records')
    const rail = await screen.findByRole('navigation', { name: '业务切换' })
    expect(within(rail).getAllByRole('button').map((button) => button.getAttribute('aria-label')))
      .toEqual(['Robot仿真协作', 'ODM/OEM工令协作'])
  })

  it.each([
    ['supplier:account', '/suppliers'],
    ['user:manage', '/org/users'],
    ['dept:view', '/org/depts'],
    ['role:manage', '/rbac/roles'],
    ['log:view', '/logs'],
    ['config:manage', '/system/config'],
    ['mail:manage', '/system/config'],
    ['dict:manage', '/system/dictionaries'],
  ])('持有 %s 即可进入对应页面，不需要另外的菜单权限', (permission, path) => {
    expect(businessHomes({ user: internalUser, permissions: [] }).collaboration).toBeNull()
    expect(businessHomes({ user: internalUser, permissions: [permission] }).collaboration).toBe(path)
  })

  it('页面停留时复核权限，后台暂停且卸载后不再轮询', async () => {
    vi.useFakeTimers()
    const visibility = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible')
    const recheck = vi.spyOn(sessionApi, 'refreshSessionPermissions').mockResolvedValue()
    try {
      const mounted = render(<MemoryRouter initialEntries={['/org/depts']}><App /></MemoryRouter>)
      await act(async () => { await vi.advanceTimersByTimeAsync(30_000) })
      expect(recheck).toHaveBeenCalledTimes(1)
      visibility.mockReturnValue('hidden')
      await act(async () => { await vi.advanceTimersByTimeAsync(30_000) })
      expect(recheck).toHaveBeenCalledTimes(1)
      mounted.unmount()
      visibility.mockReturnValue('visible')
      await vi.advanceTimersByTimeAsync(30_000)
      expect(recheck).toHaveBeenCalledTimes(1)
    } finally { vi.useRealTimers() }
  })

  it('单授删除组织不能打开组织管理，补上维护组织后开放', async () => {
    useAuth.setState({ permissions: ['dept:delete'] })
    const get = vi.spyOn(http, 'get')
    render(<MemoryRouter initialEntries={['/org/depts']}><App /></MemoryRouter>)
    expect(await screen.findByText('无操作权限')).toBeVisible()
    expect(get).not.toHaveBeenCalled()
    expect(businessHomes({ user: internalUser, permissions: ['dept:delete'] }).collaboration).toBeNull()
    expect(businessHomes({ user: internalUser, permissions: ['dept:delete', 'dept:manage'] }).collaboration).toBe('/org/depts')
  })

  it('没有授权时仅提供个人资料入口', async () => {
    renderShell()
    expect(await screen.findByRole('heading', { name: '暂未开通功能权限' })).toBeVisible()
    expect(screen.queryByText('公告页面')).not.toBeInTheDocument()
  })

  it.each(['/outsource/sync-details','/outsource/contacts','/oem/announcements','/oem/announcements/1'])('只有查看工令时拒绝独立页面 %s 且不读取资料', async (path) => {
    useAuth.setState({ permissions: ['outsource:view'] })
    const get = vi.spyOn(http, 'get')
    render(<MemoryRouter initialEntries={[path]}><App /></MemoryRouter>)
    expect(await screen.findByText('无操作权限')).toBeVisible()
    expect(screen.queryAllByRole('menuitem').map(x => x.textContent)).toEqual(['外发工令'])
    expect(get).not.toHaveBeenCalled()
  })

  it('仅有公告阅读权时首页进入公告', async () => {
    useAuth.setState({ permissions: ['announcement:view'] })
    const get = vi.spyOn(http, 'get')
    renderShell()
    expect(await screen.findByRole('heading', { name: '公告页面' })).toBeInTheDocument()
    expect(get).not.toHaveBeenCalled()
  })

  it('内部主管维护权限可作为首页，供应商即使带同名权限也不行', async () => {
    useAuth.setState({ permissions: ['dept:leader_manage'] })
    renderShell()
    expect(await screen.findByRole('heading', { name: '组织架构页面' })).toBeInTheDocument()
    expect(businessHomes({ user: { userType: 'SUPPLIER' }, permissions: ['dept:leader_manage'] }).collaboration).toBeNull()
  })

  it('供应商收到内部模块权限字符串也不能获得 OEM 或外协入口', () => {
    useAuth.setState({ user: { ...internalUser, userType: 'SUPPLIER', supplierId: 71 }, permissions: ['oem:audit_view', 'outsource:settings'] })
    renderShell()
    expect(screen.getByRole('heading', { name: '暂未开通功能权限' })).toBeInTheDocument()
    expect(screen.queryByRole('navigation', { name: '业务切换' })).not.toBeInTheDocument()
  })

  it('撤回管理权限后在个人资料只保留通往工令协作的入口', async () => {
    useAuth.setState({ permissions: ['user:manage', 'oem:audit_view'] })
    renderShell('/profile')
    expect(screen.getByRole('button', { name: 'Robot仿真协作' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'ODM/OEM工令协作' })).toBeInTheDocument()
    act(() => { useAuth.setState({ permissions: ['oem:audit_view'] }) })
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Robot仿真协作' })).not.toBeInTheDocument())
    expect(screen.getByRole('button', { name: 'ODM/OEM工令协作' })).toBeInTheDocument()
    expect(screen.queryByRole('menuitem', { name: '用户管理' })).not.toBeInTheDocument()
    expect(screen.getByRole('heading', { name: '个人资料页面' })).toBeInTheDocument()
  })

  it('厂商账号的无权限空状态可以进入个人资料', async () => {
    const user = userEvent.setup()
    useAuth.setState({ user: { ...internalUser, userType: 'SUPPLIER', supplierId: 71 } })
    renderShell()
    await user.click(screen.getByRole('button', { name: '个人资料与密码' }))
    expect(await screen.findByRole('heading', { name: '个人资料页面' })).toBeInTheDocument()
    expect(screen.getByRole('status', { name: '当前地址' })).toHaveTextContent('/profile')
  })

  it('仅有 OEM 权限的个人资料页仍提供窄屏导航抽屉并可返回 OEM', async () => {
    const user = userEvent.setup()
    useAuth.setState({ permissions: ['oem:audit_view'] })
    renderShell('/profile')
    await user.click(screen.getByRole('button', { name: '打开导航菜单' }))
    const drawer = await waitFor(() => {
      const element = document.querySelector<HTMLElement>('.mobile-nav-drawer')
      expect(element).not.toBeNull()
      return element!
    })
    expect(within(drawer).queryByRole('button', { name: 'Robot仿真协作' })).not.toBeInTheDocument()
    await user.click(within(drawer).getByRole('button', { name: 'ODM/OEM工令协作' }))
    expect(await screen.findByRole('heading', { name: 'OEM 审计页面' })).toBeInTheDocument()
  })

  it('实际项目路由在有菜单、缺少项目权限时不请求业务数据', async () => {
    useAuth.setState({ permissions: [] })
    const get = vi.spyOn(http, 'get')
    render(<MemoryRouter initialEntries={['/projects']}><App /><CurrentLocation /></MemoryRouter>)
    expect(await screen.findByText('无操作权限')).toBeInTheDocument()
    expect(screen.getByRole('status', { name: '当前地址' }).textContent).toBe('/projects')
    expect(get).not.toHaveBeenCalled()
  })

  it.each(['/profile', '/system/config'])('只有存储管理权时可从 %s 打开存储位置', async (entry) => {
    useAuth.setState({ permissions: ['storage:view', 'storage:manage'] })
    const get = vi.spyOn(http, 'get').mockImplementation(async url => ({
      data: url === '/admin/storage-locations' ? { items: [] }
        : url === '/outsource/items' ? { list: [], total: 0 }
        : url === '/outsource/fields' ? { fields: [] } : [],
    }))
    render(<MemoryRouter initialEntries={[entry]}><App /><CurrentLocation /></MemoryRouter>)
    const storageLink = await screen.findByRole('menuitem', { name: '存储位置' })
    if (entry === '/profile') await userEvent.click(storageLink)

    expect(await screen.findByRole('tab', { name: '存储位置', selected: true })).toBeVisible()
    expect(screen.getByRole('status', { name: '当前地址' })).toHaveTextContent('/system/config')
    expect(screen.queryByRole('menuitem', { name: '系统参数' })).not.toBeInTheDocument()
    expect(screen.getAllByRole('tab').map(tab => tab.textContent)).toEqual(['存储位置'])
    expect(get.mock.calls.map(([url]) => url)).toEqual(['/admin/storage-locations'])
  })

  it('系统参数权限撤销后只保留存储位置，未完成的保存不会重新请求配置', async () => {
    useAuth.setState({ permissions: ['config:manage', 'storage:view', 'storage:manage'] })
    const get = vi.spyOn(http, 'get').mockImplementation(async url => ({
      data: url === '/admin/storage-locations' ? { items: [] }
        : url === '/admin/system/configs' ? [{ key: 'security.internal_networks', value: '10.0.0.0/8' }] : [],
    }))
    let finishSave!: (result: { data: unknown }) => void
    const pendingSave = new Promise<{ data: unknown }>(resolve => { finishSave = resolve })
    const put = vi.spyOn(http, 'put').mockReturnValue(pendingSave)
    const user = userEvent.setup()
    render(<MemoryRouter initialEntries={['/system/config']}><App /></MemoryRouter>)
    expect(await screen.findByRole('tab', { name: '系统参数' })).toBeVisible()
    const networks = screen.getByRole('textbox', { name: '内网网段' })
    await user.clear(networks)
    await user.type(networks, '192.168.0.0/16')
    await user.click(screen.getByRole('button', { name: '保存' }))
    expect(put).toHaveBeenCalledWith('/admin/system/configs', expect.anything())

    get.mockClear()
    act(() => useAuth.setState({ permissions: ['storage:view', 'storage:manage'] }))
    expect(await screen.findByRole('tab', { name: '存储位置', selected: true })).toBeVisible()
    await act(async () => finishSave({ data: {} }))
    expect(screen.getAllByRole('tab').map(tab => tab.textContent)).toEqual(['存储位置'])
    expect(get.mock.calls.map(([url]) => url)).toEqual(['/admin/storage-locations'])
  })

  it('没有项目权限的账号直接访问项目页只看到无权限，不请求项目数据', async () => {
    useAuth.setState({ permissions: ['outsource:view'] })
    const get = vi.spyOn(http, 'get').mockResolvedValue({ data: [] } as never)
    render(<MemoryRouter initialEntries={['/projects']}><App /><CurrentLocation /></MemoryRouter>)
    expect(await screen.findByText('无操作权限')).toBeInTheDocument()
    expect(get.mock.calls.every(([url]) => String(url).startsWith('/outsource/'))).toBe(true)
  })
})

describe('菜单与路由守卫共用同一份规则', () => {
  it('每个页面：菜单可见当且仅当直接访问不会被拒', () => {
    for (const page of COLLABORATION_PAGES) {
      if (page.code === 'dashboard') continue
      const guard = pageGuard(page.code)
      for (const permissions of [[], [...page.anyPermission], [page.anyPermission[0]]] as string[][]) {
        const visible = collaborationPages({ permissions, user: internalUser }).some(item => item.code === page.code)
        const allowed = guard.anyPermission.some(code => permissions.includes(code))
        expect({ page: page.code, permissions, visible }).toEqual({ page: page.code, permissions, visible: allowed })
      }
    }
  })

  it('主管维护权限只认内部账号', () => {
    const leader = { permissions: ['dept:leader_manage'], user: internalUser }
    expect(canManageLeaders(leader)).toBe(true)
    expect(collaborationPages(leader).map(page => page.code)).toEqual(['depts'])
    const supplier = { ...leader, user: { ...internalUser, userType: 'SUPPLIER' } }
    expect(canManageLeaders(supplier)).toBe(false)
    expect(collaborationPages(supplier)).toEqual([])
  })
})
