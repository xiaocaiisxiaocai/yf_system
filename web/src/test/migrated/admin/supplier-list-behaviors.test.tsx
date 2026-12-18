import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { ConfigProvider } from '@arco-design/web-react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router-dom'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { TABLE_PAGINATION } from '../../../components/tablePagination'

const mocks = vi.hoisted(() => ({
  get: vi.fn(), post: vi.fn(), put: vi.fn(), delete: vi.fn(),
  downloadExcelWorkbook: vi.fn(),
  getImpl: async (_url: string, _config?: unknown): Promise<{ data: unknown }> => ({ data: [] }),
  permissions: [] as string[],
  user: { id: 1, employeeNo: 'admin', realName: '管理员', userType: 'INTERNAL', isSystemAdmin: true },
}))

vi.mock('../../../api/client', () => ({
  getApiErrorCode: (error: unknown) => (error as { response?: { data?: { code?: number } } } | undefined)?.response?.data?.code,
  default: {
    get: (...args: [string, unknown?]) => mocks.get(...args),
    post: mocks.post, put: mocks.put, delete: mocks.delete,
  },
  withAuthLock: async (operation: () => unknown) => operation(),
}))

vi.mock('../../../store/auth', () => ({
  useAuth: (selector?: (state: unknown) => unknown) => {
    const state = {
      token: 'test-token', permissions: mocks.permissions,
      user: mocks.user,
      hasPerm: (code: string) => mocks.permissions.includes(code),
      logout: vi.fn(), setUser: vi.fn(),
    }
    return selector ? selector(state) : state
  },
}))

vi.mock('../../../store/collaboration', () => ({
  useCollaboration: (selector: (state: { revision: string; status: string }) => unknown) => selector({ revision: '', status: 'ready' }),
}))

vi.mock('../../../utils/excelWorkbook', () => ({
  downloadExcelWorkbook: (...args: unknown[]) => mocks.downloadExcelWorkbook(...args),
  createExcelWorkbook: vi.fn(),
  readExcelTable: vi.fn(),
}))

import SupplierList from '../../../pages/supplier/SupplierList'
import UserList from '../../../pages/org/UserList'
import RoleList from '../../../pages/rbac/RoleList'
import ProjectList from '../../../pages/project/ProjectList'
import FileTable from '../../../components/FileTable'
import AuditLog from '../../../pages/system/AuditLog'
import { queryClient } from '../../../api/queryClient'

function page(list: unknown[] = [], pageSize = 10, current = 1, total = list.length) {
  return { list, total, page: current, pageSize }
}

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (reason?: unknown) => void
  const promise = new Promise<T>((ok, fail) => { resolve = ok; reject = fail })
  return { promise, resolve, reject }
}

function httpError(status: number) {
  return Object.assign(new Error(`HTTP ${status}`), { response: { status } })
}

function installGet(handler: typeof mocks.getImpl) {
  mocks.getImpl = handler
  mocks.get.mockImplementation((url: string, config?: unknown) => mocks.getImpl(url, config))
}

function supplierRow(overrides: Record<string, unknown> = {}) {
  return { id: 8, name: 'fixture', status: 'ACTIVE', createdAt: '', ...overrides }
}

function account(id: number, employeeNo: string) {
  return { id, employeeNo, roleName: '供应商人员', status: 'ACTIVE', createdAt: '', lastLoginAt: null }
}

function supplierListPanel() {
  return screen.getByRole('complementary', { name: '供应商列表' })
}

function supplierSummaryPanel() {
  return screen.getByRole('region', { name: '供应商信息' })
}

async function findAccountsPanel(supplierName = 'fixture') {
  const summary = await screen.findByRole('region', { name: '供应商信息' })
  await within(summary).findByRole('heading', { name: supplierName })
  return screen.findByRole('region', { name: '账号管理' })
}

async function selectSupplier(user: ReturnType<typeof userEvent.setup>, supplierName: string) {
  const list = supplierListPanel()
  const button = await within(list).findByRole('button', { name: new RegExp(supplierName) })
  await user.click(button)
  const summary = supplierSummaryPanel()
  await within(summary).findByRole('heading', { name: supplierName })
  return summary
}

describe('供应商与分页列表行为', () => {
  beforeEach(() => {
    mocks.downloadExcelWorkbook.mockReset()
    mocks.permissions = ['project:create', 'project:update', 'project:delete', 'supplier:manage', 'supplier:account', 'supplier:delete', 'supplier:account_delete', 'user:manage', 'user:delete', 'role:manage', 'role:delete', 'file:download', 'file:delete']
    mocks.permissions.push('supplier:reset_password', 'supplier:account_export', 'supplier:contact_export', 'supplier:account_import', 'supplier:contact_import')
    mocks.user = { id: 1, employeeNo: 'admin', realName: '管理员', userType: 'INTERNAL', isSystemAdmin: true }
    installGet(async (url: string) => {
      if (url === '/departments' || url === '/admin/user-role-options' || url === '/permissions' || url === '/supplier-options' || url === '/project-dictionaries' || url.endsWith('/accounts') || url.endsWith('/contacts')) return { data: [] }
      if (url === '/admin/roles' || url === '/admin/audit-logs') return { data: page([], 20) }
      return { data: page() }
    })
    mocks.post.mockResolvedValue({ data: {} })
    mocks.put.mockResolvedValue({ data: {} })
    mocks.delete.mockResolvedValue({ data: {} })
  })

  it.each([
    { grants: ['supplier:manage', 'supplier:account'] },
    { grants: ['supplier:view', 'supplier:account_import', 'supplier:contact_import'] },
  ])('导入和对应维护权限缺一时不显示导入入口 $grants', async ({ grants }) => {
    mocks.permissions = grants
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    expect(await screen.findByRole('complementary', { name: '供应商列表' })).toBeVisible()
    expect(screen.queryByRole('button', { name: '导入' })).toBeNull()
  })

  it('账号和联络人 Excel 批量入口位于供应商总表页', async () => {
    render(<MemoryRouter><SupplierList /></MemoryRouter>)

    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: '导入' }))
    expect(await screen.findByRole('menuitem', { name: '导入账号' })).toBeVisible()
    expect(screen.getByRole('menuitem', { name: '导入联络人' })).toBeVisible()
    await user.click(screen.getByRole('button', { name: '导出' }))
    expect(await screen.findByRole('menuitem', { name: '导出账号' })).toBeVisible()
    expect(screen.getByRole('menuitem', { name: '导出联络人' })).toBeVisible()
  })

  it('供应商账号导出不包含姓名、邮箱或任何密码列', async () => {
    mocks.permissions = ['supplier:account_export']
    installGet(async (url: string) => {
      if (url === '/admin/suppliers') return { data: page([supplierRow()]) }
      if (url === '/admin/suppliers/8/accounts/export') return { data: [account(15, 'sup15')] }
      throw new Error('Unexpected URL ' + url)
    })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)

    await user.click(await screen.findByRole('button', { name: '导出' }))
    const exportAccounts = await screen.findByRole('menuitem', { name: '导出账号' })
    expect(screen.queryByRole('menuitem', { name: '导出联络人' })).not.toBeInTheDocument()
    expect(screen.queryByRole('region', { name: '账号管理' })).not.toBeInTheDocument()
    // 下拉菜单展开动画期间菜单不接收指针事件，等动画结束再点击。
    await waitFor(() => expect(getComputedStyle(exportAccounts.closest('.arco-dropdown') ?? exportAccounts).pointerEvents).not.toBe('none'))
    await user.click(exportAccounts)
    await waitFor(() => expect(mocks.downloadExcelWorkbook).toHaveBeenCalledTimes(1))

    const sheets = mocks.downloadExcelWorkbook.mock.calls[0][1] as Array<{ headers: string[]; rows: string[][] }>
    expect(sheets).toHaveLength(1)
    expect(sheets[0].rows).toEqual([['fixture', 'sup15', '供应商人员', 'ACTIVE', '']])
    expect(sheets[0].headers).toEqual(['供应商名称', '账号', '角色', '状态', '最近登录'])
    expect(sheets[0].headers).not.toContain('姓名')
    expect(sheets[0].headers).not.toContain('邮箱')
    expect(sheets[0].headers).not.toContain('初始密码')
  })

  it('导出联络人单独授权，使用专属导出接口', async () => {
    mocks.permissions = ['supplier:contact_export']
    installGet(async (url: string) => {
      if (url === '/admin/suppliers') return { data: page([supplierRow()]) }
      if (url === '/admin/suppliers/8/contacts/export') return { data: [{ name: '张工', email: 'test@example.invalid', sortNo: 1, status: 'ACTIVE' }] }
      throw new Error('Unexpected URL ' + url)
    })
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    fireEvent.click(await screen.findByRole('button', { name: '导出' }))
    fireEvent.click(await screen.findByRole('menuitem', { name: '导出联络人' }))
    await waitFor(() => expect(mocks.downloadExcelWorkbook).toHaveBeenCalledTimes(1))
    expect(mocks.downloadExcelWorkbook.mock.calls[0][1][0].rows).toEqual([['fixture', '张工', 'test@example.invalid', '1', 'ACTIVE']])
    expect(screen.queryByRole('button', { name: '导入' })).not.toBeInTheDocument()
  })

  it('重置供应商密码与启停、新增、导出分开', async () => {
    installGet(async (url: string) => url.endsWith('/accounts') ? { data: [account(13, 'sup13')] } : { data: page([supplierRow()]) })
    mocks.permissions = ['supplier:reset_password']
    const view = render(<MemoryRouter><SupplierList /></MemoryRouter>)
    const panel = await findAccountsPanel()
    expect(await within(panel).findByRole('button', { name: '重置密码' })).toBeVisible()
    expect(within(panel).queryByRole('button', { name: '新增账号' })).not.toBeInTheDocument()
    expect(within(panel).queryByRole('button', { name: '停用' })).not.toBeInTheDocument()
    mocks.permissions = ['supplier:account']
    view.rerender(<MemoryRouter><SupplierList /></MemoryRouter>)
    expect(within(panel).getByRole('button', { name: '新增账号' })).toBeVisible()
    expect(within(panel).getByRole('button', { name: '停用' })).toBeVisible()
    expect(within(panel).queryByRole('button', { name: '重置密码' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '导出' })).not.toBeInTheDocument()
  })

  it.each([
    ['导入账号', '导入 Robot 供应商账号', 'Robot供应商账号导入模板.xlsx', ['供应商名称', '账号', '角色', '初始密码'], ['示例供应商', 'demo001', '供应商人员', 'T7!kmQ4n']],
    ['导入联络人', '导入 Robot 供应商联络人', 'Robot供应商联络人导入模板.xlsx', ['供应商名称', '联络人姓名', '邮箱', '排序'], ['示例供应商', '示例联络人', 'example@example.com', '1']],
  ])('Robot 供应商%s模板的数据表包含一行范例', async (menu, title, filename, headers, example) => {
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)

    await user.click(await screen.findByRole('button', { name: '导入' }))
    fireEvent.click(await screen.findByRole('menuitem', { name: menu }))
    const dialog = await screen.findByRole('dialog', { name: title })
    await user.click(within(dialog).getByRole('button', { name: '下载模板' }))
    await waitFor(() => expect(mocks.downloadExcelWorkbook).toHaveBeenCalledTimes(1))
    const [name, sheets] = mocks.downloadExcelWorkbook.mock.calls[0]
    expect(name).toBe(filename)
    expect(sheets[0]).toEqual({ name: '数据', headers, rows: [example] })
  })

  it('内部账号导出在每一页复用筛选并请求独立导出接口', async () => {
    mocks.permissions = ['user:export']
    const pages: number[] = []
    installGet(async (url, config) => {
      if (url === '/admin/users/export') {
        const params = (config as { params: { page: number; keyword: string } }).params
        expect(params.keyword).toBe('sample')
        pages.push(params.page)
        return { data: page([{ employeeNo: 'user-' + params.page }], 100, params.page, 101) }
      }
      return { data: url === '/admin/users' ? page() : [] }
    })
    render(<MemoryRouter initialEntries={['/org/users?q=sample']}><UserList /></MemoryRouter>)
    const button = await screen.findByRole('button', { name: '导出 Excel' })
    await waitFor(() => expect(button).toBeEnabled())
    fireEvent.click(button)
    await waitFor(() => expect(mocks.downloadExcelWorkbook).toHaveBeenCalledTimes(1))
    expect(pages).toEqual([1, 2])
    expect(mocks.downloadExcelWorkbook.mock.calls[0][1][0].rows.map((row: string[]) => row[0])).toEqual(['user-1', 'user-2'])
  })

  it('公司内部账号导入模板同时包含一行范例和组织角色选项', async () => {
    mocks.permissions = ['user:create', 'user:import']
    installGet(async (url: string) => {
      if (url === '/departments') return { data: [{ id: 1, name: '业务部门', kind: 'DEPARTMENT', status: 'ACTIVE', children: [] }] }
      if (url === '/admin/user-role-options') return { data: [{ id: 1, name: '业务角色' }] }
      return { data: page() }
    })
    const user = userEvent.setup()
    render(<MemoryRouter><UserList /></MemoryRouter>)

    const importButton = await screen.findByRole('button', { name: '导入 Excel' })
    await waitFor(() => expect(importButton).toBeEnabled())
    await user.click(importButton)
    const dialog = await screen.findByRole('dialog', { name: '导入公司内部账号' })
    await user.click(within(dialog).getByRole('button', { name: '下载模板' }))
    await waitFor(() => expect(mocks.downloadExcelWorkbook).toHaveBeenCalledTimes(1))
    const [filename, sheets] = mocks.downloadExcelWorkbook.mock.calls[0]
    expect(filename).toBe('公司内部账号导入模板.xlsx')
    expect(sheets.slice(0, 2)).toEqual([
      { name: '数据', headers: ['账号', '姓名', '邮箱', '所属组织', '角色', '初始密码'], rows: [['demo001', '示例员工', 'example@example.com', '示例部门', '示例角色', 'T7!kmQ4n']] },
      { name: '选项', headers: ['所属组织', '组织层级', '角色名称'], rows: [['业务部门', '部门', '业务角色']] },
    ])
  })

  it('project interaction wording and navigation match the current supplier access model', async () => {
    installGet(async (url: string) => {
      if (url === '/projects') return { data: page() }
      if (url === '/projects/9/files') return { data: page([{ id: 4, originalName: '复制件.pdf', ext: 'pdf', sizeBytes: 1, direction: 'C2S', createdAt: '', isCopiedReference: true }]) }
      return { data: [] }
    })
    const user = userEvent.setup()
    let view = render(<MemoryRouter><ProjectList /></MemoryRouter>)
    await user.click(await screen.findByRole('button', { name: '新建项目' }))
    expect(screen.getByText(/全部启用账号均可访问此项目/)).toBeVisible()
    view.unmount()

    view = render(<FileTable projectId={9} projectStatus="IN_PROGRESS" />)
    expect(await screen.findByText('复制件')).toBeVisible()
    expect(screen.queryByText(/文件当前不统计已读状态/)).not.toBeInTheDocument()
    view.unmount()
  })

  it('supplier account permission revocation removes the flat account panel', async () => {
    mocks.permissions = []
    let accountRequests = 0
    installGet(async (url: string) => {
      if (url.endsWith('/accounts')) { accountRequests += 1; return { data: [] } }
      if (url.endsWith('/contacts')) return { data: [] }
      return { data: page([supplierRow()]) }
    })
    const view = render(<MemoryRouter><SupplierList /></MemoryRouter>)
    expect(await within(supplierListPanel()).findByText('fixture')).toBeVisible()
    expect(screen.queryByRole('region', { name: '账号管理' })).not.toBeInTheDocument()

    mocks.permissions = ['supplier:account']
    view.rerender(<MemoryRouter><SupplierList /></MemoryRouter>)
    expect(await findAccountsPanel()).toBeVisible()
    await waitFor(() => expect(accountRequests).toBe(1))

    mocks.permissions = []
    view.rerender(<MemoryRouter><SupplierList /></MemoryRouter>)
    expect(screen.queryByRole('region', { name: '账号管理' })).not.toBeInTheDocument()
    expect(accountRequests).toBe(1)
  })

  it('supplier account loading failures stop spinning and can retry', async () => {
    let fail = true
    installGet(async (url: string) => {
      if (url.endsWith('/accounts')) {
        if (fail) throw new Error('simulated failure')
        return { data: [account(16, 'fixture-account')] }
      }
      if (url.endsWith('/contacts')) return { data: [] }
      return { data: page([supplierRow()]) }
    })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    const panel = await findAccountsPanel()
    expect(await within(panel).findByText('账号列表暂不可用')).toBeVisible()
    expect(panel.querySelector('.account-table')).not.toBeInTheDocument()
    fail = false
    await user.click(within(panel).getByRole('button', { name: '重试' }))
    expect(await within(panel).findByText('fixture-account')).toBeVisible()
  })

  it('confirms the fixed internal reset and discards a cancelled supplier password', async () => {
    mocks.permissions = [...mocks.permissions, 'user:reset_password']
    const rows = [
      { id: 11, employeeNo: 'user-a', realName: '甲', email: 'a@example.invalid', status: 'ACTIVE', createdAt: '' },
      { id: 12, employeeNo: 'user-b', realName: '乙', email: 'b@example.invalid', status: 'ACTIVE', createdAt: '' },
    ]
    installGet(async (url: string) => {
      if (url === '/admin/users') return { data: page(rows) }
      if (url === '/departments' || url === '/admin/user-role-options') return { data: [] }
      return { data: [] }
    })
    const user = userEvent.setup()
    let view = render(<MemoryRouter><UserList /></MemoryRouter>)
    let row = (await screen.findByText('user-a')).closest('tr')!
    await user.click(within(row).getByRole('button', { name: '重置密码' }))
    expect(within(screen.getByRole('dialog', { name: '重置密码 · user-a' })).getByText('123456')).toBeVisible()
    await user.click(screen.getByRole('button', { name: '取消' }))
    expect(mocks.put).not.toHaveBeenCalled()
    row = screen.getByText('user-b').closest('tr')!
    await user.click(within(row).getByRole('button', { name: '重置密码' }))
    const reset = screen.getByRole('dialog', { name: '重置密码 · user-b' })
    expect(within(reset).getByText('123456')).toBeVisible()
    await user.click(within(reset).getByRole('button', { name: '确认重置' }))
    await waitFor(() => expect(mocks.put).toHaveBeenCalledWith('/admin/users/12/password', { newPassword: '123456' }))
    view.unmount()

    const accounts = [account(21, 'supplier-a'), account(22, 'supplier-b')]
    installGet(async (url: string) => {
      if (url.endsWith('/accounts')) return { data: accounts }
      if (url.endsWith('/contacts')) return { data: [] }
      return { data: page([supplierRow()]) }
    })
    view = render(<MemoryRouter><SupplierList /></MemoryRouter>)
    const accountsPanel = await findAccountsPanel()
    row = (await within(accountsPanel).findByText('supplier-a')).closest('tr')!
    await user.click(within(row).getByRole('button', { name: '重置密码' }))
    await user.type(screen.getByPlaceholderText('5-20 位'), 'Secret#2026')
    expect(accountsPanel).toBeInTheDocument()
    expect(screen.getAllByText(/重置密码 · supplier-a/)[0]).toBeVisible()
    await user.click(screen.getByRole('button', { name: '取消' }))
    row = within(accountsPanel).getByText('supplier-b').closest('tr')!
    await user.click(within(row).getByRole('button', { name: '重置密码' }))
    expect(screen.getByPlaceholderText('5-20 位')).toHaveValue('')
  }, 10_000)

  it('disabled supplier account panel disables new account creation and rejects stale submit', async () => {
    const supplier = supplierRow({ name: 'FULL_PAGE_SUP00', status: 'DISABLED' })
    installGet(async (url: string) => url.endsWith('/accounts') || url.endsWith('/contacts') || url.endsWith('/supplier-role-options') ? { data: [] } : { data: page([supplier]) })
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    const panel = await findAccountsPanel('FULL_PAGE_SUP00')
    const add = within(panel).getByRole('button', { name: '新增账号' })
    expect(add).toBeDisabled()
    fireEvent.click(add)
    expect(mocks.post).not.toHaveBeenCalled()
  })

  it('paginated lists and file table expose a retry state after the main GET fails', async () => {
    const cases = [
      { api: '/projects', render: () => render(<MemoryRouter><ProjectList /></MemoryRouter>) },
      { api: '/admin/suppliers', render: () => render(<MemoryRouter><SupplierList /></MemoryRouter>) },
      { api: '/admin/users', render: () => render(<MemoryRouter><UserList /></MemoryRouter>) },
      { api: '/admin/roles', render: () => render(<MemoryRouter><RoleList /></MemoryRouter>) },
      { api: '/admin/audit-logs', render: () => render(<MemoryRouter><AuditLog /></MemoryRouter>) },
      { api: '/projects/1/files', render: () => render(<FileTable projectId={1} projectStatus="IN_PROGRESS" />) },
    ]
    const user = userEvent.setup()
    for (const item of cases) {
      let fail = true
      installGet(async (url: string) => {
        if (url === item.api) {
          if (fail) throw new Error('simulated list failure')
          return { data: page() }
        }
        if (url === '/permissions' || url === '/departments' || url === '/admin/user-role-options' || url === '/supplier-options' || url === '/project-dictionaries' || url.endsWith('/accounts') || url.endsWith('/contacts')) return { data: [] }
        return { data: page() }
      })
      const view = item.render()
      expect(await screen.findByText('加载失败')).toBeVisible()
      fail = false
      await user.click(screen.getByRole('button', { name: '重试' }))
      await waitFor(() => expect(screen.queryByText('加载失败')).not.toBeInTheDocument())
      view.unmount()
    }
  })

  it('list actions cannot let an old refresh overwrite a newer filter result', async () => {
    const requests: Array<{ keyword?: string; resolve: (value: { data: ReturnType<typeof page> }) => void }> = []
    installGet(async (url: string, config?: unknown) => {
      if (url !== '/admin/suppliers') return { data: [] }
      return new Promise((resolve) => requests.push({
        keyword: (config as { params?: { keyword?: string } })?.params?.keyword,
        resolve: resolve as (value: { data: ReturnType<typeof page> }) => void,
      }))
    })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    await waitFor(() => expect(requests).toHaveLength(1))
    requests.shift()!.resolve({ data: page([supplierRow({ id: 1, name: '旧供应商' })]) })
    const summary = await screen.findByRole('region', { name: '供应商信息' })
    expect(within(summary).getByRole('heading', { name: '旧供应商' })).toBeVisible()
    await user.click(within(summary).getByRole('button', { name: '停用' }))
    fireEvent.click((await screen.findAllByRole('button', { name: '确定' })).at(-1)!)
    await waitFor(() => expect(requests).toHaveLength(1))
    const stale = requests.shift()!

    const search = screen.getByPlaceholderText('供应商名称')
    await user.type(search, 'new-filter')
    fireEvent.click(search.closest('.arco-input-search')!.querySelector('.arco-icon-search')!)
    await waitFor(() => expect(requests.some((request) => request.keyword === 'new-filter')).toBe(true))
    const fresh = requests.find((request) => request.keyword === 'new-filter')!
    fresh.resolve({ data: page([supplierRow({ id: 2, name: '新筛选结果' })]) })
    expect(await within(supplierListPanel()).findByText('新筛选结果')).toBeVisible()
    stale.resolve({ data: page([supplierRow({ id: 1, name: '旧供应商' })]) })
    await waitFor(() => expect(within(supplierListPanel()).queryByText('旧供应商')).not.toBeInTheDocument())
  })

  it('new supplier account selects the only supplier role by default', async () => {
    installGet(async (url: string) => {
      if (url.endsWith('/accounts') || url.endsWith('/contacts')) return { data: [] }
      if (url.endsWith('/supplier-role-options')) return { data: [{ id: 3, name: '供应商权限' }] }
      return { data: page([supplierRow({ name: '川崎' })]) }
    })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    const panel = await findAccountsPanel('川崎')
    expect(within(panel).queryByText('姓名')).not.toBeInTheDocument()
    expect(within(panel).queryByText('邮箱')).not.toBeInTheDocument()
    await user.click(within(panel).getByRole('button', { name: '新增账号' }))
    const dialog = await screen.findByRole('dialog', { name: '新增供应商账号' })
    expect(within(dialog).queryByLabelText('姓名')).not.toBeInTheDocument()
    expect(within(dialog).queryByLabelText('邮箱')).not.toBeInTheDocument()
    expect(await within(dialog).findByText('供应商权限')).toBeVisible()
  })

  it('new supplier account prefers the built-in supplier role when several roles exist', async () => {
    installGet(async (url: string) => {
      if (url.endsWith('/accounts') || url.endsWith('/contacts')) return { data: [] }
      if (url.endsWith('/supplier-role-options')) {
        return { data: [{ id: 9, name: '只读供应商' }, { id: 4, name: '供应商人员' }] }
      }
      return { data: page([supplierRow({ name: '川崎' })]) }
    })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    const panel = await findAccountsPanel('川崎')
    await user.click(within(panel).getByRole('button', { name: '新增账号' }))
    const dialog = await screen.findByRole('dialog', { name: '新增供应商账号' })
    expect(await within(dialog).findByText('供应商人员')).toBeVisible()
    expect(within(dialog).queryByText('只读供应商')).not.toBeInTheDocument()
  })

  it('supplier account panel fits on desktop and keeps columns reachable on narrow screens without phone fields', async () => {
    installGet(async (url: string) => {
      if (url.endsWith('/accounts')) return { data: [account(11, 'supplier-11')] }
      if (url.endsWith('/contacts')) return { data: [] }
      return { data: page([supplierRow()]) }
    })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    const panel = await findAccountsPanel()
    expect(panel).toBeInTheDocument()
    expect(panel.querySelector('.account-table')).toBeInTheDocument()
    expect(within(panel).getByText('角色')).toBeVisible()
    expect(within(panel).queryByText('电话')).not.toBeInTheDocument()
    expect(panel.querySelector('table')).toHaveStyle({ width: '700px' })
    await user.click(within(panel).getByRole('button', { name: '新增账号' }))
    expect(screen.queryByLabelText('电话')).not.toBeInTheDocument()
  })

  it('supplier form and workspace drop contact address and email fields', async () => {
    installGet(async (url: string) => url.endsWith('/accounts') || url.endsWith('/contacts') ? { data: [] } : { data: page([supplierRow()]) })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    expect(await within(supplierListPanel()).findByText('fixture')).toBeVisible()
    for (const removed of ['联系人', '联系电话', '联系邮箱', '地址']) expect(screen.queryByText(removed)).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: '新增供应商' }))
    expect(screen.getByPlaceholderText('公司全称')).toBeVisible()
    expect(screen.getByPlaceholderText('选填')).toBeVisible()
    for (const removed of ['联系人', '联系电话', '联系邮箱', '地址']) expect(screen.queryByLabelText(removed)).not.toBeInTheDocument()
  })

  it('supplier and supplier-account status writes ignore synchronous duplicate clicks', async () => {
    const supplierPending = deferred<{ data: Record<string, never> }>()
    const accountPending = deferred<{ data: Record<string, never> }>()
    installGet(async (url: string) => {
      if (url.endsWith('/accounts')) return { data: [account(12, 'supplier-12')] }
      if (url.endsWith('/contacts')) return { data: [] }
      return { data: page([supplierRow()]) }
    })
    mocks.put.mockImplementation((url: string) => url.includes('supplier-accounts') ? accountPending.promise : supplierPending.promise)
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    const summary = await screen.findByRole('region', { name: '供应商信息' })
    const disableSupplier = within(summary).getByRole('button', { name: '停用' })
    await user.click(disableSupplier)
    const confirm = await screen.findByRole('button', { name: '确定' })
    fireEvent.click(confirm); fireEvent.click(confirm)
    await waitFor(() => expect(mocks.put).toHaveBeenCalledTimes(1))
    supplierPending.resolve({ data: {} })

    const panel = await findAccountsPanel()
    const accountRow = (await within(panel).findByText('supplier-12')).closest('tr')!
    const disableAccount = within(accountRow).getByRole('button', { name: '停用' })
    fireEvent.click(disableAccount)
    const confirmAccount = await screen.findByRole('button', { name: '确定' })
    fireEvent.click(confirmAccount)
    fireEvent.click(confirmAccount)
    await waitFor(() => expect(mocks.put).toHaveBeenCalledTimes(2))
    accountPending.resolve({ data: {} })
    expect(await screen.findByText('账号已停用')).toBeInTheDocument()
  })

  it('disabled status toggle buttons do not reopen Popconfirm or DangerPopconfirm while a write is pending', async () => {
    const activePending = deferred<{ data: Record<string, never> }>()
    const disabledPending = deferred<{ data: Record<string, never> }>()
    const accountPending = deferred<{ data: Record<string, never> }>()
    installGet(async (url: string) => {
      if (url.endsWith('/accounts')) return { data: [account(12, 'supplier-12')] }
      if (url.endsWith('/contacts')) return { data: [] }
      return { data: page([supplierRow({ id: 8, name: '启用厂商', status: 'ACTIVE' }), supplierRow({ id: 9, name: '停用厂商', status: 'DISABLED' })]) }
    })
    mocks.put.mockImplementation((url: string) => {
      if (url.includes('/supplier-accounts/')) return accountPending.promise
      if (url.includes('/suppliers/8/')) return activePending.promise
      return disabledPending.promise
    })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)

    const activeSummary = await screen.findByRole('region', { name: '供应商信息' })
    expect(within(activeSummary).getByRole('heading', { name: '启用厂商' })).toBeVisible()
    const getDisableBtn = () => within(activeSummary).getByRole('button', { name: '停用' })
    await user.click(getDisableBtn())
    let popup = await screen.findByRole('tooltip')
    fireEvent.click(within(popup).getByRole('button', { name: '确定' }))
    await waitFor(() => expect(getDisableBtn()).toBeDisabled())
    fireEvent.click(within(popup).getByRole('button', { name: '取消' }))
    await waitFor(() => expect(screen.queryByRole('tooltip')).not.toBeInTheDocument())

    const disabledDisableBtn = getDisableBtn()
    fireEvent.click(disabledDisableBtn)
    if (disabledDisableBtn.parentElement) fireEvent.click(disabledDisableBtn.parentElement)
    expect(screen.queryByRole('tooltip')).not.toBeInTheDocument()
    activePending.resolve({ data: {} })
    await waitFor(() => expect(getDisableBtn()).toBeEnabled())

    const disabledSummary = await selectSupplier(user, '停用厂商')
    const getEnableBtn = () => within(disabledSummary).getByRole('button', { name: '启用' })
    await user.click(getEnableBtn())
    popup = await screen.findByRole('tooltip')
    fireEvent.click(within(popup).getByRole('button', { name: '确定' }))
    await waitFor(() => expect(getEnableBtn()).toBeDisabled())
    fireEvent.click(within(popup).getByRole('button', { name: '取消' }))
    await waitFor(() => expect(screen.queryByRole('tooltip')).not.toBeInTheDocument())

    const disabledEnableBtn = getEnableBtn()
    fireEvent.click(disabledEnableBtn)
    if (disabledEnableBtn.parentElement) fireEvent.click(disabledEnableBtn.parentElement)
    expect(screen.queryByRole('tooltip')).not.toBeInTheDocument()
    disabledPending.resolve({ data: {} })
    await waitFor(() => expect(getEnableBtn()).toBeEnabled())

    await selectSupplier(user, '启用厂商')
    const accountsPanel = await findAccountsPanel('启用厂商')
    const accountRow = (await within(accountsPanel).findByText('supplier-12')).closest('tr')!
    const getDisableAccount = () => within(accountRow).getByRole('button', { name: '停用' })
    await user.click(getDisableAccount())
    popup = await screen.findByRole('tooltip')
    fireEvent.click(within(popup).getByRole('button', { name: '确定' }))
    await waitFor(() => expect(getDisableAccount()).toBeDisabled())
    fireEvent.click(within(popup).getByRole('button', { name: '取消' }))
    await waitFor(() => expect(screen.queryByRole('tooltip')).not.toBeInTheDocument())

    const disabledAccountBtn = getDisableAccount()
    fireEvent.click(disabledAccountBtn)
    if (disabledAccountBtn.parentElement) fireEvent.click(disabledAccountBtn.parentElement)
    expect(screen.queryByRole('tooltip')).not.toBeInTheDocument()
    accountPending.resolve({ data: {} })
    await waitFor(() => expect(getDisableAccount()).toBeEnabled())
  })

  it('switching suppliers updates flat account and contact panels together', async () => {
    installGet(async (url: string) => {
      if (url === '/admin/suppliers') {
        return {
          data: page([
            supplierRow({ id: 8, name: '汇川', remark: '华东供应商' }),
            supplierRow({ id: 9, name: '川崎', remark: '华南供应商' }),
          ]),
        }
      }
      if (url === '/admin/suppliers/8/accounts') return { data: [account(81, 'hc_001')] }
      if (url === '/admin/suppliers/9/accounts') return { data: [account(91, 'cq_001')] }
      if (url === '/admin/suppliers/8/contacts') return { data: [{ id: 101, name: '张工', email: 'zhang@hc.test', sortNo: 1, status: 'ACTIVE' }] }
      if (url === '/admin/suppliers/9/contacts') return { data: [{ id: 102, name: '李工', email: 'li@cq.test', sortNo: 2, status: 'ACTIVE' }] }
      return { data: [] }
    })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)

    const accountsPanel = await findAccountsPanel('汇川')
    const contactsPanel = await screen.findByRole('region', { name: '联络人' })
    expect(await within(accountsPanel).findByText('hc_001')).toBeVisible()
    expect(await within(contactsPanel).findByText('张工')).toBeVisible()
    expect(within(supplierSummaryPanel()).getByText('备注：华东供应商')).toBeVisible()

    await selectSupplier(user, '川崎')
    expect(await within(await findAccountsPanel('川崎')).findByText('cq_001')).toBeVisible()
    expect(await within(screen.getByRole('region', { name: '联络人' })).findByText('李工')).toBeVisible()
    expect(within(supplierSummaryPanel()).getByText('备注：华南供应商')).toBeVisible()
  })

  it('left supplier list hides pagination on a single page and keeps multi-page controls compact under global pagination config', async () => {
    installGet(async (url: string) => {
      if (url === '/admin/suppliers') return { data: page([supplierRow({ name: '单页供应商' })], 100, 1, 2) }
      return { data: [] }
    })
    const singlePage = render(
      <ConfigProvider componentConfig={{ Pagination: TABLE_PAGINATION }}>
        <MemoryRouter><SupplierList /></MemoryRouter>
      </ConfigProvider>,
    )
    await within(supplierListPanel()).findByText('单页供应商')
    expect(supplierListPanel().querySelector('.arco-pagination')).toBeNull()
    singlePage.unmount()

    installGet(async (url: string) => {
      if (url === '/admin/suppliers') return { data: page([supplierRow({ name: '多页供应商' })], 100, 1, 120) }
      return { data: [] }
    })
    render(
      <ConfigProvider componentConfig={{ Pagination: TABLE_PAGINATION }}>
        <MemoryRouter><SupplierList /></MemoryRouter>
      </ConfigProvider>,
    )
    await within(supplierListPanel()).findByText('多页供应商')
    expect(supplierListPanel().querySelector('.arco-pagination')).not.toBeNull()
    expect(within(supplierListPanel()).queryByText(/共 \d+ 条/)).not.toBeInTheDocument()
    expect(supplierListPanel().querySelector('.arco-pagination-option')).toBeNull()
  })

  it('deleting the only row on a controlled last page reloads the last page allowed by the response total', async () => {
    let deleted = false
    installGet(async (url: string, config?: unknown) => {
      if (url !== '/admin/suppliers') return { data: [] }
      const requested = Number((config as { params?: { page?: number } })?.params?.page || 1)
      return { data: page(requested === 2 && !deleted ? [supplierRow({ id: 91, name: '末页供应商' })] : [supplierRow({ id: 1, name: '首页供应商' })], 100, requested, deleted ? 100 : 101) }
    })
    mocks.delete.mockImplementation(async () => { deleted = true; return { data: {} } })
    const user = userEvent.setup()
    render(<MemoryRouter><SupplierList /></MemoryRouter>)
    fireEvent.click((await within(supplierListPanel()).findByText('2')).closest('.arco-pagination-item')!)
    await within(supplierListPanel()).findByText('末页供应商')
    const summary = supplierSummaryPanel()
    await user.click(within(summary).getByRole('button', { name: '删除' }))
    fireEvent.click((await screen.findAllByRole('button', { name: '确定' })).at(-1)!)
    expect(await within(supplierListPanel()).findByText('首页供应商')).toBeVisible()
    expect(supplierListPanel().querySelector('.arco-pagination')).toBeNull()
  })
})

describe('重复搜索运行时注册用例', () => {
  beforeEach(() => {
    mocks.permissions = ['project:update', 'supplier:account', 'user:manage', 'file:download']
    mocks.user = { id: 1, employeeNo: 'admin', realName: '管理员', userType: 'INTERNAL', isSystemAdmin: true }
  })

  const cases = [
    { title: 'pages/project/ProjectList.tsx: repeated identical searches finish and reload', api: '/projects', placeholder: '项目名称 / 工令号 / 机型 / 料号', render: () => render(<MemoryRouter><ProjectList /></MemoryRouter>) },
    { title: 'pages/supplier/SupplierList.tsx: repeated identical searches finish and reload', api: '/admin/suppliers', placeholder: '供应商名称', render: () => render(<MemoryRouter><SupplierList /></MemoryRouter>) },
    { title: 'pages/org/UserList.tsx: repeated identical searches finish and reload', api: '/admin/users', placeholder: '账号 / 姓名 / 邮箱', render: () => render(<MemoryRouter><UserList /></MemoryRouter>) },
    { title: 'components/FileTable.tsx: repeated identical searches finish and reload', api: '/projects/1/files', placeholder: '文件名', render: () => render(<FileTable projectId={1} projectStatus="IN_PROGRESS" />) },
  ]

  for (const item of cases) {
    it(item.title, async () => {
      let requests = 0
      const requestConfigs: unknown[] = []
      installGet(async (url: string, config?: unknown) => {
        if (url === item.api) {
          requests += 1
          requestConfigs.push(config)
          return { data: page() }
        }
        return { data: [] }
      })
      const user = userEvent.setup()
      item.render()
      await waitFor(() => expect(requests).toBe(1))
      const search = screen.getByPlaceholderText(item.placeholder)
      await user.type(search, 'steel')
      const searchAction = search.closest('.arco-input-search')!.querySelector<HTMLElement>('.arco-icon-search')!
      fireEvent.click(searchAction)
      await waitFor(() => expect(requests).toBe(2))
      fireEvent.click(searchAction)
      await waitFor(() => expect(requests).toBe(3))
      expect(document.querySelector('.arco-spin-loading')).not.toBeInTheDocument()
      if (item.api === '/admin/users') {
        expect(requestConfigs).toHaveLength(3)
        for (const config of requestConfigs) expect(config).toMatchObject({ signal: expect.any(AbortSignal) })
      }
    })
  }

  it('UserList cancels an obsolete page request and keeps the newer filtered result', async () => {
    const oldPage = deferred<{ data: ReturnType<typeof page> }>()
    const filtered = deferred<{ data: ReturnType<typeof page> }>()
    let oldSignal: AbortSignal | undefined
    installGet((url: string, config?: unknown) => {
      if (url === '/departments' || url === '/admin/user-role-options') return Promise.resolve({ data: [] })
      if (url !== '/admin/users') return Promise.resolve({ data: [] })
      const request = config as { params: { page: number; keyword?: string }; signal: AbortSignal }
      if (request.params.keyword === 'steel') return filtered.promise
      if (request.params.page === 2) {
        oldSignal = request.signal
        return oldPage.promise
      }
      return Promise.resolve({ data: page([{ id: 1, employeeNo: 'first-page', realName: '首页', email: 'first@example.invalid', status: 'ACTIVE', createdAt: '' }], 100, 1, 120) })
    })

    const user = userEvent.setup()
    render(<MemoryRouter><UserList /></MemoryRouter>)
    await screen.findByText('first-page')
    fireEvent.click(screen.getByLabelText('第 2 页'))
    await waitFor(() => expect(oldSignal).toBeInstanceOf(AbortSignal))

    const search = screen.getByPlaceholderText('账号 / 姓名 / 邮箱')
    await user.type(search, 'steel')
    fireEvent.click(search.closest('.arco-input-search')!.querySelector<HTMLElement>('.arco-icon-search')!)
    await waitFor(() => expect(oldSignal?.aborted).toBe(true))
    await act(async () => filtered.resolve({ data: page([{ id: 2, employeeNo: 'filtered-user', realName: '筛选结果', email: 'filtered@example.invalid', status: 'ACTIVE', createdAt: '' }]) }))
    expect(await screen.findByText('filtered-user')).toBeVisible()

    await act(async () => oldPage.resolve({ data: page([{ id: 3, employeeNo: 'stale-page', realName: '过期结果', email: 'stale@example.invalid', status: 'ACTIVE', createdAt: '' }], 10, 2, 20) }))
    expect(screen.getByText('filtered-user')).toBeVisible()
    expect(screen.queryByText('stale-page')).not.toBeInTheDocument()
  })

  it.each([401, 403])('UserList hides protected data and clears list and option caches after HTTP %s', async (status) => {
    let denied = false
    installGet(async (url: string) => {
      if (url === '/admin/users') {
        if (denied) throw httpError(status)
        return { data: page([{ id: 19, employeeNo: 'protected-user', realName: '受保护用户', email: 'protected@example.invalid', status: 'ACTIVE', createdAt: '' }]) }
      }
      if (url === '/departments') return { data: [{ id: 4, name: '研发部', kind: 'DEPARTMENT', status: 'ACTIVE', sortNo: 1, children: [] }] }
      if (url === '/admin/user-role-options') return { data: [{ id: 7, name: '内部成员' }] }
      return { data: [] }
    })

    render(<MemoryRouter><UserList /></MemoryRouter>)
    expect(await screen.findByText('protected-user')).toBeVisible()
    expect(queryClient.getQueriesData({ queryKey: ['admin-users'] }).some(([, data]) => data !== undefined)).toBe(true)
    expect(queryClient.getQueriesData({ queryKey: ['admin-user-options'] }).some(([, data]) => data !== undefined)).toBe(true)

    denied = true
    const search = screen.getByPlaceholderText('账号 / 姓名 / 邮箱')
    fireEvent.click(search.closest('.arco-input-search')!.querySelector<HTMLElement>('.arco-icon-search')!)

    expect(await screen.findByText('当前会话无权读取用户管理数据，请重新登录或联系管理员确认权限。')).toBeVisible()
    expect(screen.queryByText('protected-user')).not.toBeInTheDocument()
    await waitFor(() => {
      expect(queryClient.getQueriesData({ queryKey: ['admin-users'] })).toHaveLength(0)
      expect(queryClient.getQueriesData({ queryKey: ['admin-user-options'] })).toHaveLength(0)
    })
  })

  it('UserList retains its cached snapshot after a retryable server failure', async () => {
    let fail = false
    installGet(async (url: string) => {
      if (url === '/admin/users') {
        if (fail) throw httpError(500)
        return { data: page([{ id: 20, employeeNo: 'cached-user', realName: '缓存用户', email: 'cached@example.invalid', status: 'ACTIVE', createdAt: '' }]) }
      }
      return { data: [] }
    })

    render(<MemoryRouter><UserList /></MemoryRouter>)
    expect(await screen.findByText('cached-user')).toBeVisible()
    fail = true
    const search = screen.getByPlaceholderText('账号 / 姓名 / 邮箱')
    fireEvent.click(search.closest('.arco-input-search')!.querySelector<HTMLElement>('.arco-icon-search')!)
    expect(await screen.findByText('加载失败')).toBeVisible()
    // 刷新失败只在表格上方提示，上次加载的行仍然可见。
    expect(screen.getByText('cached-user')).toBeVisible()
    expect(queryClient.getQueriesData({ queryKey: ['admin-users'] }).some(([, data]) => data !== undefined)).toBe(true)
  })
})
