import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router-dom'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({
  get: vi.fn(),
  post: vi.fn(),
  put: vi.fn(),
  delete: vi.fn(),
  permissions: [] as string[],
  user: { id: 1, employeeNo: 'admin', realName: '管理员', userType: 'INTERNAL', isSystemAdmin: false },
  departments: [] as Array<Record<string, unknown>>,
  roles: [] as Array<Record<string, unknown>>,
  permissionCatalog: [] as Array<Record<string, unknown>>,
  users: [] as Array<Record<string, unknown>>,
  suppliers: [] as Array<Record<string, unknown>>,
}))

vi.mock('../../../api/client', () => ({
  default: { get: mocks.get, post: mocks.post, put: mocks.put, delete: mocks.delete },
  bootAuth: vi.fn(),
}))

vi.mock('../../../store/auth', () => ({
  useAuth: (selector?: (state: unknown) => unknown) => {
    const state = {
      token: 'test-token', mustChangePassword: false, 
      permissions: mocks.permissions,
      user: mocks.user,
      hasPerm: (code: string) => mocks.permissions.includes(code),
      logout: vi.fn(),
      setUser: vi.fn(),
    }
    return selector ? selector(state) : state
  },
}))

import { Guard } from '../../../App'
import DeptManage from '../../../pages/org/DeptManage'
import UserList from '../../../pages/org/UserList'
import RoleList from '../../../pages/rbac/RoleList'
import SupplierList from '../../../pages/supplier/SupplierList'

function page(list: unknown[] = [], pageSize = 10) {
  return { list, total: list.length, page: 1, pageSize }
}

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (reason?: unknown) => void
  const promise = new Promise<T>((res, rej) => {
    resolve = res
    reject = rej
  })
  return { promise, resolve, reject }
}

function box(label: string) {
  return screen.getByRole<HTMLInputElement>('checkbox', { name: label })
}

function openPage(name: string) {
  fireEvent.click(within(screen.getByRole('navigation', { name: '权限页面' })).getByRole('button', { name: new RegExp(`^${name}`) }))
}

function moreTrigger() {
  return document.querySelector<HTMLButtonElement>('.org-view-more-trigger')!
}

function installDefaultGet() {
  mocks.get.mockImplementation(async (url: string) => {
    if (url === '/departments') return { data: mocks.departments }
    if (url === '/admin/department-leader-options') return { data: [] }
    if (url === '/permissions') return { data: mocks.permissionCatalog }
    if (url === '/admin/roles') return { data: page(mocks.roles.map((role) => ({ canManage: true, ...role })), 20) }
    if (url === '/admin/user-role-options') return { data: mocks.roles.filter((role) => role.status === 'ACTIVE').map((role) => ({ id: role.id, name: role.name })) }
    if (url === '/admin/users') return { data: page(mocks.users) }
    if (url === '/admin/suppliers') return { data: page(mocks.suppliers) }
    if (url === '/supplier-options' || url === '/project-dictionaries') return { data: [] }
    if (url.endsWith('/access')) return { data: { isSystemAdmin: false, roleNames: [], permissions: [] } }
    if (url.endsWith('/accounts') || url.endsWith('/contacts') || url.endsWith('/data-scopes')) return { data: [] }
    return { data: page() }
  })
}

async function openRolePermissions(user: ReturnType<typeof userEvent.setup>, roleName = '测试') {
  const row = (await screen.findByText(roleName)).closest('tr')!
  await user.click(within(row).getByRole('button', { name: /分配权限|查看权限/ }))
  await screen.findByText(new RegExp(`(?:分配权限|查看权限) · ${roleName}`))
}

describe('组织、角色与权限行为', () => {
  beforeEach(() => {
    mocks.permissions = []
    mocks.user = { id: 1, employeeNo: 'admin', realName: '管理员', userType: 'INTERNAL', isSystemAdmin: false }
    mocks.departments = []
    mocks.roles = []
    mocks.permissionCatalog = []
    mocks.users = []
    mocks.suppliers = []
    installDefaultGet()
    mocks.post.mockResolvedValue({ data: {} })
    mocks.put.mockResolvedValue({ data: {} })
    mocks.delete.mockResolvedValue({ data: {} })
  })

  it('organization structure uses division, department and section levels', async () => {
    mocks.permissions = ['dept:manage', 'dept:delete']
    mocks.departments = [{
      id: 1, name: '事业一部', kind: 'DIVISION', sortNo: 1, status: 'ACTIVE',
      children: [{
        id: 2, name: '研发部', kind: 'DEPARTMENT', parentId: 1, sortNo: 3, status: 'DISABLED',
        children: [{ id: 3, name: '开发课', kind: 'SECTION', parentId: 2, sortNo: 1, status: 'ACTIVE', children: [] }],
      }],
    }]
    const user = userEvent.setup()
    render(<DeptManage />)

    expect(await screen.findByRole('heading', { name: '组织架构' })).toBeVisible()
    expect(screen.getByLabelText('组织统计')).toHaveTextContent('1 个事业部')
    expect(screen.getByLabelText('组织统计')).toHaveTextContent('1 个部门')
    expect(screen.getByLabelText('组织统计')).toHaveTextContent('1 个课别')
    await user.click(screen.getByText('研发部'))
    expect(screen.getByRole('navigation', { name: '层级路径' })).toHaveTextContent('事业一部')
    expect(screen.getByRole('navigation', { name: '层级路径' })).toHaveTextContent('研发部')
    expect(screen.getByRole('button', { name: '新增课别' })).toBeVisible()
    expect(screen.getByRole('button', { name: '编辑部门' })).toBeVisible()

    const search = screen.getByPlaceholderText('搜索组织名称')
    await user.type(search, '开发课')
    expect(screen.getAllByText('事业一部')[0]).toBeVisible()
    expect(screen.getAllByText('研发部')[0]).toBeVisible()
    expect(screen.getAllByText('开发课')[0]).toBeVisible()
    await user.clear(search)
    await user.type(search, '不存在的组织')
    expect(screen.getByText('未找到匹配的组织')).toBeVisible()
  })

  it('leader candidates form one tab stop and arrow keys move the selection', async () => {
    mocks.permissions = ['dept:leader_manage']
    mocks.departments = [{ id: 1, name: '事业一部', kind: 'DIVISION', sortNo: 1, status: 'ACTIVE', leader: null, children: [] }]
    mocks.get.mockImplementation(async (url: string) => {
      if (url === '/departments') return { data: mocks.departments }
      if (url === '/admin/department-leader-options') return { data: [
        { id: 31, employeeNo: 'E031', realName: '甲', departmentName: '一部' },
        { id: 32, employeeNo: 'E032', realName: '乙', departmentName: '二部' },
      ] }
      return { data: page() }
    })
    const user = userEvent.setup()
    render(<DeptManage />)
    await user.click((await screen.findAllByText('事业一部'))[0])
    await user.click(screen.getByRole('button', { name: '设置主管' }))
    const first = await screen.findByRole('radio', { name: /甲.*E031/ })
    const second = screen.getByRole('radio', { name: /乙.*E032/ })
    expect(first).toHaveAttribute('tabindex', '0')
    expect(second).toHaveAttribute('tabindex', '-1')
    first.focus()
    fireEvent.keyDown(first, { key: 'ArrowDown' })
    expect(second).toHaveAttribute('aria-checked', 'true')
    expect(second).toHaveFocus()
    expect(second).toHaveAttribute('tabindex', '0')
    fireEvent.keyDown(second, { key: 'ArrowDown' })
    expect(first).toHaveAttribute('aria-checked', 'true')
  })

  it('sets a department leader from the latest candidate query and updates the current tree data once', async () => {
    mocks.permissions = ['dept:leader_manage']
    mocks.departments = [{ id: 1, name: '事业一部', kind: 'DIVISION', sortNo: 1, status: 'ACTIVE', leader: null, children: [] }]
    const stale = deferred<{ data: Array<Record<string, unknown>> }>()
    const latest = deferred<{ data: Array<Record<string, unknown>> }>()
    const update = deferred<{ data: Record<string, unknown> }>()
    mocks.get.mockImplementation(async (url: string, config?: { params?: { keyword?: string } }) => {
      if (url === '/departments') return { data: mocks.departments }
      if (url === '/admin/department-leader-options') {
        if (config?.params?.keyword === '旧') return stale.promise
        if (config?.params?.keyword === '新') return latest.promise
        return { data: [] }
      }
      return { data: page() }
    })
    mocks.put.mockReturnValueOnce(update.promise)
    const user = userEvent.setup()
    render(<DeptManage />)

    await user.click((await screen.findAllByText('事业一部'))[0])
    expect(screen.queryByRole('button', { name: '新增事业部' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '编辑事业部' })).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: '设置主管' }))

    const search = screen.getByRole('textbox', { name: '搜索主管候选' })
    const leaderCalls = () => mocks.get.mock.calls.filter(([url]) => url === '/admin/department-leader-options')
    await waitFor(() => expect(leaderCalls().some((call) => !call[1]?.params?.keyword)).toBe(true))
    const opened = leaderCalls().length
    vi.useFakeTimers()
    try {
      fireEvent.change(search, { target: { value: '旧' } })
      await act(async () => { await vi.advanceTimersByTimeAsync(300) })
      expect(leaderCalls()).toHaveLength(opened + 1)
      expect(leaderCalls().at(-1)?.[1]).toMatchObject({ params: { keyword: '旧' } })
      fireEvent.change(search, { target: { value: '新' } })
      await act(async () => { await vi.advanceTimersByTimeAsync(299) })
      expect(leaderCalls()).toHaveLength(opened + 1)
      await act(async () => { await vi.advanceTimersByTimeAsync(1) })
      expect(leaderCalls()).toHaveLength(opened + 2)
      expect(leaderCalls().at(-1)?.[1]).toMatchObject({ params: { keyword: '新' } })
    } finally {
      vi.useRealTimers()
    }
    latest.resolve({ data: [{ id: 22, employeeNo: 'E022', realName: '新主管', departmentName: '制造部' }] })
    expect(await screen.findByRole('radio', { name: /新主管.*E022.*制造部/ })).toBeVisible()
    stale.resolve({ data: [{ id: 21, employeeNo: 'E021', realName: '旧主管', departmentName: '旧部门' }] })
    await waitFor(() => expect(screen.queryByText('旧主管')).not.toBeInTheDocument())

    await user.click(screen.getByRole('radio', { name: /新主管.*E022.*制造部/ }))
    expect(screen.getByText('当前选择').parentElement).toHaveTextContent('新主管E022')
    const save = screen.getByRole('button', { name: '保存主管' })
    fireEvent.click(save)
    fireEvent.click(save)
    await waitFor(() => expect(mocks.put).toHaveBeenCalledTimes(1))
    expect(mocks.put).toHaveBeenCalledWith('/admin/departments/1/leader', { leaderUserId: 22 })
    update.resolve({ data: { id: 1, name: '事业一部', kind: 'DIVISION', leader: { id: 22, employeeNo: 'E022', realName: '新主管', active: true } } })

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.getByLabelText('事业一部主管配置')).toHaveTextContent('新主管')
    await user.click(screen.getByRole('button', { name: '全部组织' }))
    expect(screen.getByText('主管：新主管（E022）')).toBeVisible()
  })

  it('clears the configured leader and keeps the detail and child summary in sync', async () => {
    mocks.permissions = ['dept:leader_manage']
    mocks.departments = [{
      id: 1, name: '事业一部', kind: 'DIVISION', sortNo: 1, status: 'ACTIVE',
      leader: { id: 20, employeeNo: 'E020', realName: '原主管', active: true }, children: [],
    }]
    mocks.put.mockResolvedValueOnce({ data: { id: 1, name: '事业一部', kind: 'DIVISION', leader: null } })
    const user = userEvent.setup()
    render(<DeptManage />)

    await user.click((await screen.findAllByText('事业一部'))[0])
    await user.click(screen.getByRole('button', { name: '清空主管' }))
    await user.click(await screen.findByRole('button', { name: '确认清空' }))

    await waitFor(() => expect(mocks.put).toHaveBeenCalledWith('/admin/departments/1/leader', { leaderUserId: null }))
    expect(screen.getByLabelText('事业一部主管配置')).toHaveTextContent('暂未配置主管')
    await user.click(screen.getByRole('button', { name: '全部组织' }))
    expect(screen.queryByText('主管：原主管（E020）')).not.toBeInTheDocument()
  })

  it('becomes read-only when leader permission is removed and discards the pending candidate response', async () => {
    mocks.permissions = ['dept:leader_manage']
    mocks.departments = [{
      id: 1, name: '事业一部', kind: 'DIVISION', sortNo: 1, status: 'ACTIVE',
      leader: { id: 20, employeeNo: 'E020', realName: '现任主管', active: true }, children: [],
    }]
    const pending = deferred<{ data: Array<Record<string, unknown>> }>()
    mocks.get.mockImplementation(async (url: string) => {
      if (url === '/departments') return { data: mocks.departments }
      if (url === '/admin/department-leader-options') return pending.promise
      return { data: page() }
    })
    const user = userEvent.setup()
    const view = render(<DeptManage />)

    await user.click((await screen.findAllByText('事业一部'))[0])
    await user.click(screen.getByRole('button', { name: '更换主管' }))
    expect(screen.getByRole('dialog', { name: /设置主管/ })).toBeVisible()
    expect(screen.getByText('当前选择').parentElement).toHaveTextContent('现任主管E020')
    expect(screen.getByRole('button', { name: '保存主管' })).toBeDisabled()
    mocks.permissions = []
    view.rerender(<DeptManage />)
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /设置主管/ })).not.toBeInTheDocument())
    pending.resolve({ data: [{ id: 25, employeeNo: 'E025', realName: '迟到候选', departmentName: null }] })

    await waitFor(() => expect(screen.queryByText('迟到候选')).not.toBeInTheDocument())
    expect(screen.getByLabelText('事业一部主管配置')).toHaveTextContent('现任主管')
    expect(screen.queryByRole('button', { name: '更换主管' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '清空主管' })).not.toBeInTheDocument()
  })

  it('keeps the selected leader after a save error and allows a retry', async () => {
    mocks.permissions = ['dept:leader_manage']
    mocks.departments = [{ id: 1, name: '事业一部', kind: 'DIVISION', sortNo: 1, status: 'ACTIVE', leader: null, children: [] }]
    mocks.get.mockImplementation(async (url: string) => {
      if (url === '/departments') return { data: mocks.departments }
      if (url === '/admin/department-leader-options') {
        return { data: [{ id: 22, employeeNo: 'E022', realName: '候选主管', departmentName: '制造部' }] }
      }
      return { data: page() }
    })
    mocks.put
      .mockRejectedValueOnce(new Error('save failed'))
      .mockResolvedValueOnce({ data: { id: 1, name: '事业一部', kind: 'DIVISION', leader: { id: 22, employeeNo: 'E022', realName: '候选主管', active: true } } })
    const user = userEvent.setup()
    render(<DeptManage />)

    await user.click((await screen.findAllByText('事业一部'))[0])
    await user.click(screen.getByRole('button', { name: '设置主管' }))
    const option = await screen.findByRole('radio', { name: /候选主管.*E022.*制造部/ })
    await user.click(option)
    await user.click(screen.getByRole('button', { name: '保存主管' }))

    expect(await screen.findByText('主管配置保存失败，请重试')).toBeVisible()
    expect(screen.getByRole('dialog', { name: /设置主管/ })).toBeVisible()
    expect(option).toHaveAttribute('aria-checked', 'true')
    await user.click(screen.getByRole('button', { name: '保存主管' }))
    await waitFor(() => expect(mocks.put).toHaveBeenCalledTimes(2))
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /设置主管/ })).not.toBeInTheDocument())
  })

  it('有用户查看权和删除权但没有管理权时，只能查看用户', async () => {
    mocks.permissions = ['user:view', 'user:delete']
    mocks.users = [{ id: 2, employeeNo: 'staff', realName: '普通员工', status: 'ACTIVE' }]
    render(<MemoryRouter><UserList /></MemoryRouter>)

    const row = (await screen.findByText('普通员工')).closest('tr')!
    expect(within(row).queryByRole('button', { name: '删除' })).not.toBeInTheDocument()
  })

  it('hard delete actions require their dedicated delete permission', async () => {
    const cases = [
      {
        render: () => render(<MemoryRouter><SupplierList /></MemoryRouter>),
        pagePermission: 'supplier:manage', deletePermission: 'supplier:delete', rowText: '可删供应商',
        setup: () => { mocks.suppliers = [{ id: 8, name: '可删供应商', status: 'ACTIVE', createdAt: '' }] },
        findContainer: async () => {
          const summary = await screen.findByRole('region', { name: '供应商信息' })
          expect(within(summary).getByRole('heading', { name: '可删供应商' })).toBeVisible()
          return summary
        },
      },
      {
        render: () => render(<MemoryRouter><UserList /></MemoryRouter>),
        pagePermission: 'user:manage', deletePermission: 'user:delete', rowText: '可删用户',
        setup: () => { mocks.users = [{ id: 2, employeeNo: 'staff', realName: '可删用户', email: 'staff@example.invalid', status: 'ACTIVE', createdAt: '' }] },
        findContainer: async () => (await screen.findByText('可删用户')).closest('tr')!,
      },
      {
        render: () => render(<MemoryRouter><RoleList /></MemoryRouter>),
        pagePermission: 'role:manage', deletePermission: 'role:delete', rowText: '可删角色',
        setup: () => { mocks.roles = [{ id: 9, name: '可删角色', isBuiltIn: false, permissionIds: [], assignedUserCount: 0, status: 'ACTIVE' }] },
        findContainer: async () => (await screen.findByText('可删角色')).closest('tr')!,
      },
    ]

    for (const item of cases) {
      installDefaultGet()
      item.setup()
      mocks.permissions = [item.pagePermission]
      let view = item.render()
      let container = await item.findContainer()
      expect(within(container).queryByRole('button', { name: '删除' })).not.toBeInTheDocument()
      view.unmount()

      installDefaultGet()
      item.setup()
      mocks.permissions = [item.pagePermission, item.deletePermission]
      view = item.render()
      container = await item.findContainer()
      expect(within(container).getByRole('button', { name: '删除' })).toBeVisible()
      view.unmount()
    }
  })

  it('department hard delete requires the dedicated delete permission', async () => {
    mocks.departments = [{ id: 3, name: '开发课', kind: 'SECTION', parentId: 2, sortNo: 1, status: 'ACTIVE', children: [] }]
    const user = userEvent.setup()

    mocks.permissions = ['dept:manage']
    let view = render(<DeptManage />)
    await user.click(await screen.findByText('开发课'))
    fireEvent.click(moreTrigger())
    expect(screen.queryByText('删除课别')).not.toBeInTheDocument()
    view.unmount()

    mocks.permissions = ['dept:manage', 'dept:delete']
    view = render(<DeptManage />)
    await user.click(await screen.findByText('开发课'))
    fireEvent.click(moreTrigger())
    expect(await screen.findByText('删除课别')).toBeVisible()
  })

  it('撤销组织删除权限会关闭已打开的删除确认框', async () => {
    mocks.permissions = ['dept:manage', 'dept:delete']
    mocks.departments = [{ id: 1, name: '事业一部', kind: 'DIVISION', sortNo: 1, status: 'ACTIVE', children: [] }]
    const view = render(<DeptManage />)
    await userEvent.click((await screen.findAllByText('事业一部'))[0])
    fireEvent.click(moreTrigger())
    const item = (await screen.findAllByText('删除事业部'))[0]
    fireEvent.click(item.closest('.arco-dropdown-menu-item') ?? item)
    expect(await screen.findByRole('button', { name: '确认删除' })).toBeVisible()
    mocks.permissions = ['dept:manage']
    view.rerender(<DeptManage />)
    await waitFor(() => expect(screen.queryByRole('button', { name: '确认删除' })).toBeNull())
    expect(mocks.delete).not.toHaveBeenCalled()
  })

  it('organization more actions require confirmation and retain the selected target', async () => {
    mocks.permissions = ['dept:manage', 'dept:delete']
    mocks.departments = [
      { id: 1, name: '事业一部', kind: 'DIVISION', sortNo: 1, status: 'ACTIVE', children: [] },
      { id: 2, name: '事业二部', kind: 'DIVISION', sortNo: 2, status: 'ACTIVE', children: [] },
    ]
    const user = userEvent.setup()
    render(<DeptManage />)
    await user.click((await screen.findAllByText('事业一部'))[0])
    fireEvent.click(moreTrigger())
    const deleteItems = await screen.findAllByText('删除事业部')
    fireEvent.click(deleteItems[0].closest('.arco-dropdown-menu-item') ?? deleteItems[0])
    expect(await screen.findByText('删除事业部')).toBeVisible()
    expect(screen.getByText(/有下级或关联用户时无法删除/)).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: '确认删除' }))
    await waitFor(() => expect(mocks.delete).toHaveBeenCalledWith('/admin/departments/1'))
  })

  it('组织维护可独立授权，不随目录父项自动勾选或移除', async () => {
    mocks.permissions = ['role:manage', 'role:grant']
    mocks.roles = [{ id: 7, name: '测试', isBuiltIn: false, permissionIds: [], assignedUserCount: 0, status: 'ACTIVE' }]
    mocks.permissionCatalog = [
      { id: 5, code: 'dept:view', name: '部门', type: 'ACTION', parentId: null, grantable: true, supplierAssignable: true },
      { id: 24, code: 'dept:manage', name: '管理部门', type: 'ACTION', parentId: 5, grantable: true, supplierAssignable: true },
    ]
    const user = userEvent.setup()
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openRolePermissions(user)
    openPage('组织架构')
    await user.click(box('维护组织'))
    expect(box('查看组织').checked).toBe(false)
    expect(screen.getByText('可进入')).toBeVisible()
    await user.click(box('查看组织'))
    await user.click(box('查看组织'))
    expect(box('维护组织').checked).toBe(true)
  })

  it('supplier route accepts either supplier capability while account-only UI keeps supplier writes hidden', async () => {
    mocks.permissions = ['supplier:account']
    mocks.suppliers = [{ id: 8, name: '供应商', status: 'ACTIVE', createdAt: '' }]
    const allowed = render(<MemoryRouter><Guard anyPermission={['supplier:manage', 'supplier:account']}><div>已允许进入</div></Guard></MemoryRouter>)
    expect(screen.getByText('已允许进入')).toBeVisible()
    allowed.unmount()

    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    const summary = await screen.findByRole('region', { name: '供应商信息' })
    expect(within(summary).getByRole('heading', { name: '供应商' })).toBeVisible()
    expect(await screen.findByRole('region', { name: '账号管理' })).toBeVisible()
    expect(screen.queryByRole('region', { name: '联络人' })).not.toBeInTheDocument()
    expect(within(summary).queryByRole('button', { name: '编辑' })).not.toBeInTheDocument()
    expect(within(summary).queryByRole('button', { name: '停用' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '新增供应商' })).not.toBeInTheDocument()
  })

  it('role capabilities make protected roles read-only and exclude unsafe supplier permissions from cascades', async () => {
    mocks.permissions = ['role:manage', 'role:grant']
    mocks.roles = [
      { id: 7, name: '供应商人员', isBuiltIn: true, permissionIds: [2], assignedUserCount: 0, status: 'ACTIVE', canManage: true, supplierRestricted: true },
      { id: 1, name: '系统管理员', isBuiltIn: true, permissionIds: [6, 32], assignedUserCount: 1, status: 'ACTIVE', canManage: false, supplierRestricted: false },
    ]
    mocks.permissionCatalog = [
      { id: 2, code: 'project:view', name: '查看项目', type: 'ACTION', parentId: null, grantable: true, supplierAssignable: true },
      { id: 9, code: 'file:upload', name: '上传文件', type: 'ACTION', parentId: 2, grantable: true, supplierAssignable: true },
      { id: 11, code: 'project:delete', name: '删除项目', type: 'ACTION', parentId: 2, grantable: true, supplierAssignable: false },
    ]
    const user = userEvent.setup()
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    const protectedRow = (await screen.findByText('系统管理员')).closest('tr')!
    expect(within(protectedRow).getByRole('button', { name: '查看权限' })).toBeVisible()
    expect(within(protectedRow).getByRole('button', { name: '编辑' })).toBeDisabled()

    await openRolePermissions(user, '供应商人员')
    openPage('Robot 项目')
    expect(box('删除项目')).toBeDisabled()
    await user.click(screen.getByRole('button', { name: '全选本页' }))
    expect(box('上传文件').checked).toBe(true)
    expect(box('删除项目').checked).toBe(false)
  })

  it('组织删除要求维护组织，查看组织不能代替维护，撤销维护确认后联动移除删除', async () => {
    mocks.permissions = ['role:manage', 'role:grant']
    mocks.roles = [{ id: 7, name: '测试', isBuiltIn: false, permissionIds: [5], assignedUserCount: 0, status: 'ACTIVE' }]
    mocks.permissionCatalog = [
      { id: 1, code: 'dashboard', name: '工作台', type: 'MENU', parentId: null, grantable: true },
      { id: 5, code: 'dept:view', name: '部门', type: 'ACTION', parentId: null, grantable: true },
      { id: 24, code: 'dept:manage', name: '管理部门', type: 'ACTION', parentId: 5, grantable: true },
      { id: 25, code: 'dept:delete', name: '删除部门', type: 'ACTION', parentId: 5, grantable: true },
    ]
    const user = userEvent.setup()
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openRolePermissions(user)
    openPage('组织架构')
    expect(box('查看组织').checked).toBe(true)
    // 模块标题不是权限，不出现在页面里。
    expect(screen.queryByText('工作台')).not.toBeInTheDocument()

    await user.click(box('删除组织'))
    expect(screen.getByText('还需要：组织架构 · 维护组织')).toBeVisible()
    expect(box('维护组织').checked).toBe(false)
    await user.click(box('维护组织'))
    expect(screen.queryByText(/还需要/)).not.toBeInTheDocument()
    await user.click(box('维护组织'))
    await user.click(await screen.findByRole('button', { name: '确认移除' }))
    expect(box('删除组织').checked).toBe(false)

    await user.click(box('维护组织'))
    await user.click(screen.getByRole('button', { name: '保存权限' }))
    await waitFor(() => expect(mocks.put).toHaveBeenCalledWith('/admin/roles/7/authorization', {
      permissionIds: [5, 24],
      scopes: null,
    }))
  })

  it('shows the system administrator role read-only because it always holds everything', async () => {
    mocks.permissions = ['role:manage', 'role:grant']
    mocks.roles = [{ id: 1, name: '系统管理员', isBuiltIn: true, permissionIds: [24], assignedUserCount: 1, status: 'ACTIVE', canManage: true, permissionsFixed: true }]
    mocks.permissionCatalog = [{ id: 24, code: 'dept:manage', name: '管理部门', type: 'ACTION', parentId: null, grantable: true }]
    const user = userEvent.setup()
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    const row = (await screen.findByText('系统管理员')).closest('tr')!
    expect(within(row).getByRole('button', { name: '查看权限' })).toBeVisible()
    // 名称和说明仍可编辑，只有权限固定。
    expect(within(row).getByRole('button', { name: '编辑' })).toBeEnabled()
    await openRolePermissions(user, '系统管理员')
    expect(screen.getByText('系统管理员固定拥有全部权限')).toBeVisible()
    openPage('组织架构')
    expect(box('维护组织').checked).toBe(true)
    expect(screen.queryByRole('button', { name: '保存权限' })).not.toBeInTheDocument()
  })

  it('offers import, role change and data range only with the permission the server asks for', async () => {
    mocks.permissions = ['user:manage']
    mocks.departments = [{ id: 4, name: '研发部', kind: 'DEPARTMENT', status: 'ACTIVE', sortNo: 1, children: [] }]
    mocks.roles = [{ id: 7, name: '内部成员', status: 'ACTIVE' }]
    mocks.users = [{
      id: 9, employeeNo: 'member', realName: '成员甲', email: '', departmentId: 4, departmentName: '研发部',
      roleId: 7, roleName: '内部成员', status: 'ACTIVE', createdAt: '',
    }]
    const comboOf = (name: string) => screen.getByRole('combobox', { name })
    const roleCombo = () => screen.getAllByText('角色').find((element) => element.tagName === 'LABEL')!
      .closest('.arco-form-item')!.querySelector('.arco-select')!
    const user = userEvent.setup()
    const view = render(<MemoryRouter><UserList /></MemoryRouter>)
    const row = (await screen.findByText('成员甲')).closest('tr')!
    expect(screen.queryByRole('button', { name: '导入 Excel' })).not.toBeInTheDocument()
    await user.click(within(row).getByRole('checkbox'))
    expect(screen.queryByRole('button', { name: '更换角色' })).not.toBeInTheDocument()
    await user.click(within(row).getByRole('button', { name: '编辑' }))
    await waitFor(() => expect(roleCombo()).toHaveClass('arco-select-disabled'))
    expect(screen.queryByRole('combobox', { name: '可查看的项目' })).not.toBeInTheDocument()
    expect(mocks.get).not.toHaveBeenCalledWith('/admin/users/9/data-scopes', expect.anything())
    view.unmount()

    mocks.permissions = ['user:manage', 'user:create', 'user:import', 'user:grant']
    render(<MemoryRouter><UserList /></MemoryRouter>)
    const granted = (await screen.findByText('成员甲')).closest('tr')!
    expect(screen.getByRole('button', { name: '导入 Excel' })).toBeInTheDocument()
    await user.click(within(granted).getByRole('checkbox'))
    expect(screen.getByRole('button', { name: '更换角色' })).toBeInTheDocument()
    await user.click(within(granted).getByRole('button', { name: '编辑' }))
    expect(roleCombo()).not.toHaveClass('arco-select-disabled')
    await user.click(screen.getByRole('tab', { name: '权限' }))
    await waitFor(() => expect(comboOf('可查看的项目').closest('.arco-select')).not.toHaveClass('arco-select-disabled'))
  })

  it('disabled users can keep their unavailable role while editing profile, but cannot choose another unavailable role', async () => {
    mocks.permissions = ['user:manage', 'user:grant']
    mocks.departments = [{ id: 4, name: '研发部', kind: 'DEPARTMENT', status: 'ACTIVE', sortNo: 1, children: [] }]
    mocks.roles = [{ id: 7, name: '内部成员', status: 'ACTIVE' }]
    mocks.users = [{
      id: 9, employeeNo: 'disabled-user', realName: '停用用户', email: 'disabled@example.invalid',
      departmentId: 4, departmentName: '研发部', roleId: 41, roleName: '历史角色', status: 'DISABLED', createdAt: '',
    }]
    const user = userEvent.setup()
    render(<MemoryRouter><UserList /></MemoryRouter>)
    const row = (await screen.findByText('停用用户')).closest('tr')!
    await user.click(within(row).getByRole('button', { name: '编辑' }))

    const roleLabel = screen.getAllByText('角色').find((element) => element.tagName === 'LABEL')!
    const roleSelect = roleLabel.closest('.arco-form-item')!.querySelector('[role="combobox"]')!
    fireEvent.click(roleSelect)
    const retired = (await screen.findAllByText(/历史角色（已停用）/)).find((element) => element.closest('li'))!
    expect(retired.closest('li')).toHaveClass('arco-select-option-disabled')
    expect(screen.queryByText(/另一个已停用角色/)).not.toBeInTheDocument()

    await user.type(screen.getByPlaceholderText('姓名'), '乙')
    await user.click(screen.getByRole('button', { name: '保存用户' }))
    await waitFor(() => expect(mocks.put).toHaveBeenCalledWith('/admin/users/9', expect.objectContaining({ realName: '停用用户乙' })))
    expect(mocks.put.mock.calls[0][1]).not.toHaveProperty('roleId')
  })

  it('user status toggle confirms success and a failed background refresh keeps the loaded table', async () => {
    mocks.permissions = ['user:status']
    mocks.users = [{
      id: 9, employeeNo: 'e9', realName: '在职用户', email: 'e9@example.invalid',
      departmentId: 4, departmentName: '研发部', roleId: 7, roleName: '内部成员', status: 'ACTIVE', createdAt: '',
    }]
    render(<MemoryRouter><UserList /></MemoryRouter>)
    const row = (await screen.findByText('在职用户')).closest('tr')!
    let userListCalls = 0
    mocks.get.mockImplementation(async (url: string) => {
      if (url === '/admin/users') {
        userListCalls += 1
        throw new Error('refresh failed')
      }
      if (url === '/departments' || url === '/admin/user-role-options') return { data: [] }
      return { data: page() }
    })
    fireEvent.click(within(row).getByRole('button', { name: '停用' }))
    fireEvent.click(await screen.findByRole('button', { name: '确定' }))

    await waitFor(() => expect(mocks.put).toHaveBeenCalledWith('/admin/users/9/status', { status: 'DISABLED' }))
    expect(await screen.findByText('用户已停用')).toBeInTheDocument()
    await waitFor(() => expect(userListCalls).toBeGreaterThan(0))
    expect(await screen.findByText('当前显示上次加载的数据')).toBeVisible()
    expect(screen.getByText('在职用户')).toBeInTheDocument()
  })

  it('built-in roles never expose hard delete while custom roles still can', async () => {
    mocks.permissions = ['role:manage', 'role:delete']
    mocks.roles = [
      { id: 1, name: '供应商人员', isBuiltIn: true, status: 'ACTIVE', permissionIds: [], assignedUserCount: 0 },
      { id: 2, name: '自定义角色', isBuiltIn: false, status: 'ACTIVE', permissionIds: [], assignedUserCount: 0 },
    ]
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    const builtIn = (await screen.findByText('供应商人员')).closest('tr')!
    const custom = screen.getByText('自定义角色').closest('tr')!
    expect(within(builtIn).getByRole('button', { name: '删除' })).toBeDisabled()
    expect(within(custom).getByRole('button', { name: '删除' })).toBeVisible()
  })

  it('disables the current user status action and still offers it for another account', async () => {
    mocks.permissions = ['user:status', 'user:reset_password']
    mocks.user = { id: 9, employeeNo: 'e9', realName: '在职用户', userType: 'INTERNAL', isSystemAdmin: false }
    mocks.users = [
      {
        id: 9, employeeNo: 'e9', realName: '在职用户', email: 'e9@example.invalid',
        departmentId: 4, departmentName: '研发部', roleId: 7, roleName: '内部成员', status: 'ACTIVE', createdAt: '',
      },
      {
        id: 10, employeeNo: 'e10', realName: '其他用户', email: 'e10@example.invalid',
        departmentId: 4, departmentName: '研发部', roleId: 7, roleName: '内部成员', status: 'ACTIVE', createdAt: '',
      },
    ]
    render(<MemoryRouter><UserList /></MemoryRouter>)
    const self = (await screen.findByText('在职用户')).closest('tr')!
    const other = screen.getByText('其他用户').closest('tr')!
    expect(within(self).getByRole('button', { name: '停用' })).toBeDisabled()
    expect(within(self).getByRole('button', { name: '重置密码' })).toBeDisabled()
    expect(within(other).getByRole('button', { name: '停用' })).toBeVisible()
    expect(within(other).getByRole('button', { name: '重置密码' })).toBeEnabled()
  })

  it.each([
    ['user:create', '新增用户'],
    ['user:manage', '编辑'],
    ['user:export', '导出 Excel'],
    ['user:status', '停用'],
    ['user:reset_password', '重置密码'],
  ])('授权 %s 时仅提供其对应的账号操作', async (permission, action) => {
    mocks.permissions = [permission]
    mocks.users = [{ id: 9, employeeNo: 'e9', realName: '普通员工', status: 'ACTIVE' }]
    mocks.roles = [{ id: 7, name: '内部成员', status: 'ACTIVE' }]
    render(<MemoryRouter><UserList /></MemoryRouter>)
    const row = (await screen.findByText('普通员工')).closest('tr')!
    await waitFor(() => expect(screen.getByRole('button', { name: action })).toBeEnabled())
    for (const name of ['新增用户', '编辑', '导出 Excel', '停用', '重置密码', '导入 Excel', '删除']) {
      if (name !== action) expect(screen.queryByRole('button', { name })).not.toBeInTheDocument()
    }
    if (permission === 'user:status' || permission === 'user:manage') {
      fireEvent.click(within(row).getByRole('checkbox'))
      const toolbar = within((await screen.findByText('已选 1 项')).closest('.page-toolbar')!)
      expect(Boolean(toolbar.queryByRole('button', { name: '停用' }))).toBe(permission === 'user:status')
      expect(Boolean(toolbar.queryByRole('button', { name: '调整组织' }))).toBe(permission === 'user:manage')
      expect(toolbar.queryByRole('button', { name: '更换角色' })).not.toBeInTheDocument()
    } else expect(within(row).queryByRole('checkbox')).not.toBeInTheDocument()
  })

  it('confirms disabling a division and reports which kind changed', async () => {
    mocks.permissions = ['dept:manage']
    mocks.departments = [{ id: 1, name: '事业一部', kind: 'DIVISION', sortNo: 1, status: 'ACTIVE', children: [] }]
    const user = userEvent.setup()
    render(<DeptManage />)
    await user.click((await screen.findAllByText('事业一部'))[0])
    fireEvent.click(moreTrigger())
    const disableItem = await screen.findByText('停用事业部')
    fireEvent.click(disableItem.closest('.arco-dropdown-menu-item') ?? disableItem)
    fireEvent.click(await screen.findByRole('button', { name: '确认停用' }))
    await waitFor(() => expect(mocks.put).toHaveBeenCalledWith('/admin/departments/1/status', { status: 'DISABLED' }))
    expect(await screen.findByText('事业部已停用')).toBeInTheDocument()
  })

  it('blocks disabling a role that still has users and confirms one that does not', async () => {
    mocks.permissions = ['role:manage']
    mocks.roles = [{ id: 3, name: '在用角色', isBuiltIn: false, status: 'ACTIVE', permissionIds: [], assignedUserCount: 2, canManage: true }]
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    const blocked = (await screen.findByText('在用角色')).closest('tr')!
    const blockedButton = within(blocked).getByRole('button', { name: '停用' })
    expect(blockedButton).toBeDisabled()
    fireEvent.mouseEnter(blockedButton.parentElement!)
    expect(await screen.findByText('该角色绑定 2 个用户；启用用户未更换角色前不能停用。')).toBeInTheDocument()
    expect(mocks.put).not.toHaveBeenCalled()

    mocks.roles = [{ id: 4, name: '空角色', isBuiltIn: false, status: 'ACTIVE', permissionIds: [], assignedUserCount: 0, canManage: true }]
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    const empty = (await screen.findByText('空角色')).closest('tr')!
    fireEvent.click(within(empty).getByRole('button', { name: '停用' }))
    fireEvent.click(await screen.findByRole('button', { name: '确定' }))
    await waitFor(() => expect(mocks.put).toHaveBeenCalledWith('/admin/roles/4/status', { status: 'DISABLED' }))
    expect(await screen.findByText('角色已停用')).toBeInTheDocument()
  })

  it('read-only user:view hides the organization filter TreeSelect while keeping search, status and reset working', async () => {
    mocks.permissions = ['user:view']
    mocks.users = [{
      id: 12, employeeNo: 'viewer01', realName: '只读查看对象', email: 'viewer@example.invalid',
      departmentId: 4, departmentName: '研发部', roleId: 7, roleName: '内部成员', status: 'ACTIVE', createdAt: '',
    }]
    const user = userEvent.setup()
    const view = render(<MemoryRouter><UserList /></MemoryRouter>)
    expect(await screen.findByText('只读查看对象')).toBeInTheDocument()

    expect(screen.queryByPlaceholderText('全部组织')).not.toBeInTheDocument()
    expect(screen.queryByText('全部组织')).not.toBeInTheDocument()
    expect(mocks.get.mock.calls.some(([url]) => url === '/departments' || url === '/admin/user-role-options')).toBe(false)

    // Keyword filter and reset still work cleanly without organization filter.
    const search = screen.getByPlaceholderText('账号 / 姓名 / 邮箱')
    await user.type(search, 'viewer')
    fireEvent.keyDown(search, { key: 'Enter', keyCode: 13 })
    expect(await screen.findByRole('button', { name: '重置筛选' })).toBeVisible()
    await user.click(screen.getByRole('button', { name: '重置筛选' }))
    await waitFor(() => expect(screen.queryByRole('button', { name: '重置筛选' })).not.toBeInTheDocument())
    expect(search).toHaveValue('')

    // Status filter also triggers and clears via reset for read-only users.
    const statusCombobox = screen.getByPlaceholderText('全部状态').closest<HTMLElement>('[role="combobox"]')!
    fireEvent.click(statusCombobox)
    const activeOption = (await screen.findAllByText('启用')).find((element) => element.closest('li'))!
    fireEvent.click(activeOption.closest('li')!)
    expect(await screen.findByRole('button', { name: '重置筛选' })).toBeVisible()
    await user.click(screen.getByRole('button', { name: '重置筛选' }))
    await waitFor(() => expect(screen.queryByRole('button', { name: '重置筛选' })).not.toBeInTheDocument())
    view.unmount()

    // With user:manage, the organization TreeSelect is rendered.
    mocks.permissions = ['user:view', 'user:manage']
    mocks.departments = [{ id: 4, name: '研发部', kind: 'DEPARTMENT', status: 'ACTIVE', sortNo: 1, children: [] }]
    render(<MemoryRouter><UserList /></MemoryRouter>)
    expect(await screen.findByText('只读查看对象')).toBeInTheDocument()
    expect(screen.getByPlaceholderText('全部组织')).toBeInTheDocument()
  })
})
