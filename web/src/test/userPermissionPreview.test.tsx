import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import http from '../api/client'
import UserFormDialog from '../pages/org/users/UserFormDialog'
import type { UserRow } from '../pages/org/users/shared'
import { useAuth } from '../store/auth'

const editing: UserRow = {
  id: 31, employeeNo: 'plan_a', realName: '生管甲', email: '', departmentId: 3, departmentName: '外协课',
  roleId: 2, roleName: '生管', status: 'ACTIVE', networkScope: 'ANY', createdAt: '2026-12-01T00:00:00Z',
}
const access = (roleName: string, fromRole: boolean) => ({
  isSystemAdmin: false,
  roleNames: [roleName],
  permissions: [{
    id: 7, code: 'log:view', name: '日志查看', type: 'ACTION', parentId: null, fromRole, override: null, effective: fromRole,
  }],
})
const scopes = [{
  domain: 'project', domainLabel: '项目范围', localScope: null, effectiveScope: 'ALL', effectiveScopeLabel: '全部', localOrgIds: [], source: '角色默认',
}]

async function pick(user: ReturnType<typeof userEvent.setup>, combobox: Element, option: string) {
  await user.click(combobox)
  const item = (await screen.findAllByText(option)).find((element) => element.closest('li'))!
  fireEvent.click(item.closest('li')!)
}

describe('账号编辑：换角色时的权限预览', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    useAuth.setState({ permissions: [] })
  })

  it('按尚未保存的角色预览，保留已做的个人调整，并不再沿用旧角色的数据范围', async () => {
    useAuth.setState({ permissions: ['user:manage', 'user:grant'] })
    const get = vi.spyOn(http, 'get').mockImplementation((url: string, config?: { params?: unknown }) => Promise.resolve({
      data: url.endsWith('/access') ? ((config?.params as { roleId?: number } | undefined)?.roleId === 3 ? access('采购', true) : access('生管', false))
        : url.endsWith('/data-scopes') ? scopes : {},
    } as never))
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} } as never)
    const user = userEvent.setup()
    render(<UserFormDialog editing={editing} roles={[{ id: 2, name: '生管' }, { id: 3, name: '采购' }]} departments={[]}
      optionsLoading={false} optionsError={false} canManage onClose={() => {}} onSaved={() => {}} />)

    await waitFor(() => expect(screen.getByRole('combobox', { name: '项目范围' })).toHaveTextContent('当前：全部'))
    await user.click(screen.getByRole('tab', { name: '权限' }))
    expect(await screen.findByText('角色未给')).toBeInTheDocument()
    await pick(user, screen.getByRole('combobox', { name: '日志查看的个人调整' }), '扣减')

    await user.click(screen.getByRole('tab', { name: '基本资料' }))
    const role = screen.getAllByText('角色').find((element) => element.tagName === 'LABEL')!
    await pick(user, role.closest('.arco-form-item')!.querySelector('[role="combobox"]')!, '采购')
    expect(screen.getByRole('combobox', { name: '项目范围' })).toHaveTextContent('保存后按新角色计算')

    await user.click(screen.getByRole('tab', { name: '权限' }))
    expect(await screen.findByText('角色已给')).toBeInTheDocument()
    expect(screen.getByText('角色：采购（尚未保存）')).toBeInTheDocument()
    expect(screen.getByRole('combobox', { name: '日志查看的个人调整' })).toHaveTextContent('扣减')
    expect(get).toHaveBeenCalledWith('/admin/users/31/access', expect.objectContaining({ params: { roleId: 3 } }))

    await user.click(screen.getByRole('button', { name: '保存用户' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/admin/users/31', expect.objectContaining({
      roleId: 3, permissionOverrides: [{ permissionId: 7, effect: 'DENY' }],
    })))
  })
})
