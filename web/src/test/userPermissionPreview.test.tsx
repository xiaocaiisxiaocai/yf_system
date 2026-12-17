import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import http from '../api/client'
import UserFormDialog from '../pages/org/users/UserFormDialog'
import type { UserRow } from '../pages/org/users/shared'
import { useAuth } from '../store/auth'

const editing: UserRow = {
  id: 31, employeeNo: 'plan_a', realName: '生管甲', email: '', departmentId: 3, departmentName: '外协课',
  roleId: 2, roleName: '生管', status: 'ACTIVE', networkScope: 'ANY', createdAt: '2026-12-01T00:00:00Z', authorizationVersion: 'v1',
}
const access = (roleName: string, fromRole: boolean) => ({
  isSystemAdmin: false,
  roleNames: [roleName],
  permissions: [
    { id: 7, code: 'log:view', name: '日志查看', type: 'ACTION', parentId: null, fromRole, override: null, effective: fromRole },
    { id: 8, code: 'dict:manage', name: '字典管理', type: 'ACTION', parentId: null, fromRole, override: null, effective: fromRole },
  ],
})
const scopes = [{
  domain: 'project', domainLabel: '可查看的项目', localScope: null, effectiveScope: 'ALL', effectiveScopeLabel: '全部', localOrgIds: [], source: '角色默认',
}]
const preview = ['project', 'oem_transfer', 'announcement'].map(domain => ({
  domain, scopeVersion: 'scope-A', effectiveScope: 'ORG', effectiveScopeLabel: '指定组织', source: '角色默认', organizationNames: ['采购一部', '采购二部'],
}))

const openPage = (name: string) => fireEvent.click(within(screen.getByRole('navigation', { name: '权限页面' }))
  .getByRole('button', { name: new RegExp(`^${name}`) }))
const adjust = (name: string) => screen.getByRole('combobox', { name: `${name}的个人调整` })
const dialog = (onClose = () => {}) => render(<UserFormDialog editing={editing}
  roles={[{ id: 2, name: '生管' }, { id: 3, name: '采购' }]} departments={[]}
  optionsLoading={false} optionsError={false} canManage onClose={onClose} onSaved={() => {}} />)

async function pick(user: ReturnType<typeof userEvent.setup>, combobox: Element, option: string) {
  await user.click(combobox)
  const item = (await screen.findAllByText(option)).find((element) => element.closest('li'))!
  fireEvent.click(item.closest('li')!)
}

describe('账号编辑：换角色时的权限预览', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    useAuth.setState({ permissions: [], user: null })
  })

  it('按尚未保存的角色预览，保留已做的个人调整，并不再沿用旧角色的数据范围', async () => {
    useAuth.setState({ permissions: ['user:manage', 'user:grant', 'log:view'] })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: preview } as never)
    const get = vi.spyOn(http, 'get').mockImplementation((url: string, config?: { params?: unknown }) => Promise.resolve({
      data: url.endsWith('/access') ? ((config?.params as { roleId?: number } | undefined)?.roleId === 3 ? access('采购', true) : access('生管', false))
        : url.endsWith('/data-scopes') ? scopes : {},
    } as never))
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} } as never)
    const user = userEvent.setup()
    dialog()

    // 有授权权限时，数据范围在“权限”页签里所属页面下面。
    expect(screen.queryByRole('combobox', { name: '可查看的项目' })).not.toBeInTheDocument()
    await user.click(screen.getByRole('tab', { name: '权限' }))
    await screen.findByRole('navigation', { name: '权限页面' })
    openPage('Robot 项目')
    expect(await screen.findByText('当前 · 全部 · 角色默认')).toBeInTheDocument()
    openPage('操作日志')
    expect(adjust('日志查看')).toHaveTextContent('跟随角色（无）')
    await pick(user, adjust('日志查看'), '扣减')

    await user.click(screen.getByRole('tab', { name: '基本资料' }))
    const role = screen.getAllByText('角色').find((element) => element.tagName === 'LABEL')!
    await pick(user, role.closest('.arco-form-item')!.querySelector('[role="combobox"]')!, '采购')

    await user.click(screen.getByRole('tab', { name: '权限' }))
    expect(await screen.findByText('角色：采购（尚未保存）')).toBeInTheDocument()
    openPage('操作日志')
    expect(adjust('日志查看')).toHaveTextContent('扣减')
    openPage('数据字典')
    expect(adjust('字典管理')).toHaveTextContent('跟随角色（有）')
    openPage('Robot 项目')
    expect(await screen.findByText('采购一部、采购二部')).toBeInTheDocument()
    expect(post).toHaveBeenLastCalledWith('/admin/users/scope-preview', {
      userId: 31, roleId: 3, departmentId: 3, permissionOverrides: [{ permissionId: 7, effect: 'DENY' }],
    }, expect.anything())
    expect(get).toHaveBeenCalledWith('/admin/users/31/access', expect.objectContaining({ params: { roleId: 3 } }))

    await user.click(screen.getByRole('button', { name: '保存用户' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/admin/users/31', {
      roleId: 3, expectedAuthorizationVersion: 'v1', expectedScopeVersion: 'scope-A', permissionOverrides: [{ permissionId: 7, effect: 'DENY' }],
    }))
  })

  it('只改个人权限也确认放弃，换角色预览失败时不可提交隐藏的草稿', async () => {
    useAuth.setState({ permissions: ['user:manage', 'user:grant', 'log:view'] })
    vi.spyOn(http, 'get').mockImplementation(async (url: string, config?: { params?: unknown }) => {
      if (config?.params) throw new Error('preview failed')
      return { data: url.endsWith('/access') ? access('生管', false) : scopes } as never
    })
    vi.spyOn(http, 'post').mockResolvedValue({ data: preview } as never)
    const put = vi.spyOn(http, 'put')
    const user = userEvent.setup()
    const close = vi.fn()
    dialog(close)
    await user.click(screen.getByRole('tab', { name: '权限' }))
    await screen.findByRole('navigation', { name: '权限页面' })
    openPage('数据字典')
    expect(adjust('字典管理')).toHaveAttribute('aria-disabled', 'true')
    openPage('操作日志')
    await pick(user, adjust('日志查看'), '额外授予')
    await user.click(screen.getByRole('button', { name: '取消' }))
    await user.click(await screen.findByRole('button', { name: '继续编辑' }))
    expect(close).not.toHaveBeenCalled()
    await user.click(screen.getByRole('tab', { name: '基本资料' }))
    const role = screen.getAllByText('角色').find((element) => element.tagName === 'LABEL')!
    await pick(user, role.closest('.arco-form-item')!.querySelector('[role="combobox"]')!, '采购')
    expect(await screen.findByText(/权限预览失败，修改已保留/)).toBeVisible()
    expect(screen.getByRole('button', { name: '保存用户' })).toBeDisabled()
    expect(put).not.toHaveBeenCalled()
  })

  it('范围加载失败可以重试，系统管理员传递单固定全部', async () => {
    useAuth.setState({ permissions: ['user:manage', 'user:grant'] })
    let failed = false
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/data-scopes') && !failed) { failed = true; throw new Error('offline') }
      return { data: url.endsWith('/access') ? { ...access('系统管理员', true), isSystemAdmin: true } : scopes } as never
    })
    const user = userEvent.setup()
    dialog()
    await user.click(await screen.findByRole('button', { name: '重试' }))
    await user.click(screen.getByRole('tab', { name: '权限' }))
    expect(await screen.findByText('全部 · 系统管理员固定')).toBeVisible()
    expect(screen.queryByRole('combobox', { name: '可查看的传递单' })).not.toBeInTheDocument()
    expect(screen.queryByText(/数据范围加载失败/)).not.toBeInTheDocument()
  })

  it('版本冲突后立即让列表重读，关闭重开才拿得到新版本', async () => {
    useAuth.setState({ permissions: ['user:manage'] })
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/data-scopes') ? scopes : {},
    } as never))
    vi.spyOn(http, 'put').mockRejectedValue(Object.assign(new Error('conflict'), {
      isAxiosError: true, response: { status: 409, data: { code: 40903 } },
    }))
    const onSaved = vi.fn()
    const onClose = vi.fn()
    const user = userEvent.setup()
    render(<UserFormDialog editing={editing} roles={[{ id: 2, name: '生管' }]} departments={[]}
      optionsLoading={false} optionsError={false} canManage onClose={onClose} onSaved={onSaved} />)
    await user.type(screen.getByPlaceholderText('姓名'), '改')
    await user.click(screen.getByRole('button', { name: '保存用户' }))
    expect(await screen.findByText(/账号授权已变更/)).toBeInTheDocument()
    expect(onSaved).toHaveBeenCalled()
    expect(onClose).not.toHaveBeenCalled()
    expect(screen.getByRole('button', { name: '保存用户' })).toBeDisabled()
  })
})
