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
const outsourceTypes = {
  options: [
    { id: 5, code: 'OEMA', name: '进料+制造', status: 'ACTIVE' },
    { id: 6, code: 'ODM', name: '含设计', status: 'ACTIVE' },
  ],
  importTypeIds: [5], sendTypeIds: [] as number[],
}

function mockGet() {
  return vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
    data: url.endsWith('/outsource-types') ? outsourceTypes : url.endsWith('/data-scopes') ? [] : {},
  } as never))
}

function renderDialog(permissions: string[]) {
  useAuth.setState({ permissions })
  return render(<UserFormDialog editing={editing} roles={[{ id: 2, name: '生管' }]} departments={[]} optionsLoading={false}
    optionsError={false} canManage onClose={() => {}} onSaved={() => {}} />)
}

describe('账号编辑：负责的外发类型', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    useAuth.setState({ permissions: [] })
  })

  it('有「管理外发类型负责人」权限时显示导入与发送两份清单，只提交改过的一份', async () => {
    const user = userEvent.setup()
    mockGet()
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} } as never)
    renderDialog(['user:manage', 'outsource:type_owner_manage'])

    const send = await screen.findByRole('combobox', { name: '负责发送的外发类型' })
    expect(screen.getByRole('combobox', { name: '负责导入的外发类型' })).toBeInTheDocument()
    await user.click(send)
    fireEvent.click((await screen.findAllByRole('option')).at(-1)!.querySelector('.arco-select-option')!)
    await user.click(screen.getByRole('button', { name: '保存用户' }))

    await waitFor(() => expect(put).toHaveBeenCalled())
    const [url, body] = put.mock.calls[0] as [string, Record<string, unknown>]
    expect(url).toBe('/admin/users/31')
    expect(body.outsourceSendTypeIds).toEqual([6])
    expect(body).not.toHaveProperty('outsourceImportTypeIds')
  })

  it('只有外发设定权限、没有「管理外发类型负责人」时不显示也不读取', async () => {
    const get = mockGet()
    renderDialog(['user:manage', 'outsource:settings'])

    expect(await screen.findByRole('dialog', { name: '编辑用户' })).toBeInTheDocument()
    expect(screen.queryByRole('combobox', { name: '负责导入的外发类型' })).not.toBeInTheDocument()
    expect(get.mock.calls.some(([url]) => String(url).endsWith('/outsource-types'))).toBe(false)
  })
})
