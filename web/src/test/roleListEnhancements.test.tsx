import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({
  get: vi.fn(),
  put: vi.fn(),
  post: vi.fn(),
  delete: vi.fn(),
  auth: {
    user: { id: 1, realName: '管理员', userType: 'INTERNAL' },
    permissions: ['role:manage', 'role:grant', 'role:delete'],
    hasPerm: (code: string): boolean => mocks.auth.permissions.includes(code),
  },
}))

vi.mock('../api/client', () => ({
  default: {
    get: mocks.get,
    put: mocks.put,
    post: mocks.post,
    delete: mocks.delete,
  },
}))

vi.mock('../store/auth', () => ({
  useAuth: (selector?: (state: typeof mocks.auth) => unknown) =>
    selector ? selector(mocks.auth) : mocks.auth,
}))

import RoleList from '../pages/rbac/RoleList'

let viewGrantable = true
let initialPermissions: number[]
const box = (name: string) => screen.getByRole('checkbox', { name })
const openPage = (name: string) => fireEvent.click(within(screen.getByRole('navigation', { name: '权限页面' }))
  .getByRole('button', { name: new RegExp(`^${name}`) }))
async function openDrawer(button: string | RegExp = '分配权限') {
  fireEvent.click(await screen.findByRole('button', { name: button }))
  await screen.findByRole('navigation', { name: '权限页面' })
}

describe('角色权限按页面配置', () => {
  beforeEach(() => {
    viewGrantable = true
    initialPermissions = [2]
    mocks.put.mockReset()
    mocks.put.mockResolvedValue({ data: {} })
    mocks.auth.permissions = ['role:manage', 'role:grant', 'role:delete']
    mocks.get.mockImplementation(async (url: string) => {
      if (url === '/admin/roles') {
        return {
          data: {
            list: [
              {
                id: 10,
                name: '工程主管',
                description: '负责工程技术把关',
                isBuiltIn: false,
                status: 'ACTIVE',
                permissionIds: initialPermissions,
                authorizationVersion: 'snapshot-A',
                assignedUserCount: 8,
                memberOverrides: [{ permissionId: 235, grants: 2, denials: 1 }],
                canManage: true,
              },
            ],
            total: 1,
            page: 1,
            pageSize: 20,
          },
        }
      }
      if (url === '/permissions') {
        const row = (id: number, code: string, name: string, grantable = true) => ({ id, code, name, type: 'ACTION', parentId: null, grantable })
        return {
          data: [
            row(2, 'project:view', '查看项目'),
            row(3, 'project:delete', '删除项目'),
            row(4, 'project:update', '编辑项目'),
            row(201, 'oem:transfer_view', '查看传递单'),
            row(220, 'outsource:fill', '编辑外发工令'),
            row(221, 'outsource:settings', '外发工令设定'),
            row(232, 'outsource:send', '发送外发工令邮件'),
            row(235, 'outsource:view', '查看外发工令', viewGrantable),
            row(236, 'outsource:export', '导出外发工令'),
            row(237, 'outsource:import', '导入外发工令'),
            row(238, 'outsource:sync', '同步 IPMS'),
            row(239, 'outsource:ipms_settings', 'IPMS 连接设置'),
            row(240, 'outsource:delete', '删除外发工令'),
            row(241, 'role:manage', '维护角色'),
            row(242, 'role:grant', '分配角色权限'),
          ],
        }
      }
      return { data: [] }
    })
  })

  it('只能维护角色时仍允许编辑资料，不能修改权限及范围', async () => {
    mocks.auth.permissions = ['role:manage']
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer('查看权限')
    expect(screen.getByText('缺少「分配角色权限」，仅可查看。')).toBeVisible()
    expect(box('查看项目')).toBeDisabled()
    expect(screen.queryByRole('button', { name: '保存权限' })).not.toBeInTheDocument()
  })

  it('查看与删除授权不能代替管理权，即使目标角色在委派范围内', async () => {
    mocks.auth.permissions = ['role:view', 'role:delete']
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    const row = within((await screen.findByText('工程主管')).closest('tr')!)
    expect(row.queryByRole('button', { name: '编辑' })).not.toBeInTheDocument()
    expect(row.queryByRole('button', { name: '停用' })).not.toBeInTheDocument()
    expect(row.queryByRole('button', { name: '删除' })).not.toBeInTheDocument()
    await openDrawer('查看权限')
    expect(screen.getByText('查看权限 · 工程主管')).toBeVisible()
    expect(box('查看项目')).toBeChecked()
    expect(box('查看项目')).toBeDisabled()
    // 数据范围放在所属页面里。
    expect(screen.getByRole('combobox', { name: '可查看的项目' })).toHaveClass('arco-select-disabled')
    openPage('文件传递单')
    expect(screen.getByRole('combobox', { name: '可查看的传递单' })).toHaveClass('arco-select-disabled')
    expect(screen.queryByRole('button', { name: '保存权限' })).not.toBeInTheDocument()
  })

  it('已打开的授权抽屉在撤销管理权后丢弃未保存的勾选', async () => {
    const view = render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    fireEvent.click(box('删除项目'))
    expect(box('删除项目')).toBeChecked()
    mocks.auth.permissions = ['role:view']
    view.rerender(<MemoryRouter><RoleList /></MemoryRouter>)
    expect(screen.queryByRole('button', { name: '保存权限' })).not.toBeInTheDocument()
    await openDrawer('查看权限')
    expect(box('删除项目')).not.toBeChecked()
    expect(box('删除项目')).toBeDisabled()
    expect(mocks.put).not.toHaveBeenCalled()
  })

  it('左侧按页面列出已开数量，底部写明影响人数和这次改了什么', async () => {
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    expect(screen.getByText('8 位用户')).toBeVisible()
    const nav = screen.getByRole('navigation', { name: '权限页面' })
    expect(within(nav).getByRole('button', { name: /^Robot 项目/ })).toHaveTextContent('1/3')
    expect(screen.getByText('没有改动')).toBeVisible()
    fireEvent.click(box('删除项目'))
    fireEvent.click(box('查看项目'))
    fireEvent.click(await screen.findByRole('button', { name: '确认移除' }))
    const summary = screen.getByRole('status', { name: '本次改动' })
    expect(summary).toHaveTextContent('移除 Robot 项目 · 查看项目')
    fireEvent.click(box('编辑项目'))
    expect(summary).toHaveTextContent('新增 Robot 项目 · 编辑项目')
    expect(box('查看项目')).not.toBeChecked()
    expect(within(nav).getByRole('button', { name: /^Robot 项目/ })).toHaveTextContent('1/3')
  })

  it('解释收在问号里，不再直接铺在页面上', async () => {
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    expect(screen.queryByText(/项目负责人可确认/)).not.toBeInTheDocument()
    fireEvent.focus(screen.getByRole('button', { name: '查看项目的说明' }))
    expect(await screen.findByText(/项目负责人可确认/)).toBeInTheDocument()
  })

  it('筛选按页面、名称或标识找到权限', async () => {
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    fireEvent.change(screen.getByPlaceholderText('筛选权限名称或标识'), { target: { value: 'outsource:fill' } })
    const nav = screen.getByRole('navigation', { name: '权限页面' })
    expect(within(nav).getAllByRole('button')).toHaveLength(1)
    expect(box('填写栏位')).toBeVisible()
    expect(screen.queryByRole('checkbox', { name: '查看工令' })).not.toBeInTheDocument()
  })

  it('勾选操作时显式选择前提，取消前提时一并取消依赖项，别的权限不受牵连', async () => {
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    openPage('外发工令设定')
    fireEvent.click(box('业务设定'))
    openPage('外发工令 ')
    expect(box('查看工令')).not.toBeChecked()
    fireEvent.click(box('导出工令'))
    expect(box('查看工令')).not.toBeChecked()
    expect(screen.getByText('还需要：外发工令 · 查看工令')).toBeVisible()
    fireEvent.click(box('查看工令'))
    expect(screen.getByText(/1 人已个人扣减/)).toBeVisible()
    expect(box('查看工令')).toBeChecked()
    fireEvent.click(box('查看工令'))
    fireEvent.click(await screen.findByRole('button', { name: '确认移除' }))
    expect(box('导出工令')).not.toBeChecked()
    fireEvent.click(box('查看工令'))
    fireEvent.click(box('发送邮件'))
    fireEvent.click(screen.getByRole('button', { name: '保存权限' }))
    await vi.waitFor(() => expect(mocks.put).toHaveBeenCalled())
    const [, body] = mocks.put.mock.calls[0] as [string, { permissionIds: number[] }]
    expect([...body.permissionIds].sort((a, b) => a - b)).toEqual([2, 221, 232, 235])
    expect(body).toMatchObject({ expectedAuthorizationVersion: 'snapshot-A' })
  })

  it('补不了前提时直接提示，保留管理员选择的范围', async () => {
    viewGrantable = false
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    openPage('外发工令 ')
    expect(screen.queryByText(/还需要/)).not.toBeInTheDocument()
    fireEvent.click(box('导出工令'))
    expect(box('查看工令')).not.toBeChecked()
    expect(screen.getByText('还需要：外发工令 · 查看工令')).toBeVisible()
  })

  it('全选本页只作用于当前看得见的权限', async () => {
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    fireEvent.change(screen.getByPlaceholderText('筛选权限名称或标识'), { target: { value: '删除项目' } })
    fireEvent.click(screen.getByRole('button', { name: '全选筛选结果' }))
    fireEvent.click(screen.getByRole('button', { name: '保存权限' }))
    await vi.waitFor(() => expect(mocks.put).toHaveBeenCalled())
    const [, body] = mocks.put.mock.calls[0] as [string, { permissionIds: number[] }]
    // 删除项目及其前提，隐藏中的编辑项目不动。
    expect([...body.permissionIds].sort((a, b) => a - b)).toEqual([2, 3])
  })

  it('同步保留设置页入口，既不自动获得列表也不随列表查看一起撤销', async () => {
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    openPage('外发工令 ')
    fireEvent.click(box('同步 IPMS'))
    expect(box('查看工令')).not.toBeChecked()
    expect(screen.getByText(/同步 IPMS 还需要/)).toBeVisible()
    openPage('IPMS 资料')
    fireEvent.click(box('IPMS 连接设置'))
    expect(screen.queryByText(/同步 IPMS 还需要/)).not.toBeInTheDocument()
    openPage('外发工令 ')
    fireEvent.click(box('查看工令'))
    fireEvent.click(box('查看工令'))
    expect(box('同步 IPMS')).toBeChecked()
  })

  it('搜索时仅提示缺少的前提，不补选隐藏权限', async () => {
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    const filter = screen.getByPlaceholderText('筛选权限名称或标识')
    fireEvent.change(filter, { target: { value: 'outsource:export' } })
    fireEvent.click(box('导出工令'))
    expect(screen.getByText('还需要：外发工令 · 查看工令')).toBeVisible()
    expect(screen.queryByRole('button', { name: '确认新增' })).not.toBeInTheDocument()
    fireEvent.click(box('导出工令'))
    fireEvent.change(filter, { target: { value: '外发工令' } })
    expect(box('查看工令')).not.toBeChecked()
    fireEvent.click(box('查看工令'))
    fireEvent.click(box('导出工令'))
    expect(box('导出工令')).toBeChecked()
    fireEvent.change(filter, { target: { value: '角色与权限' } })
    fireEvent.click(box('分配角色权限'))
    expect(box('维护角色')).not.toBeChecked()
    expect(screen.getByText('还需要：角色与权限 · 维护角色')).toBeVisible()
  })

  it('按查看码筛选后清空列出所有隐藏影响，取消不修改，确认后摘要可展开全部变更', async () => {
    initialPermissions = [2, 220, 232, 235, 236, 237, 238, 240]
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    fireEvent.change(screen.getByPlaceholderText('筛选权限名称或标识'), { target: { value: 'outsource:view' } })
    expect(screen.getByRole('button', { name: '外发工令 7/7' })).toBeVisible()
    const clear = screen.getByRole('button', { name: '清空筛选结果' })
    fireEvent.click(clear)
    expect(await screen.findByText('确认移除以下 6 项权限？')).toBeVisible()
    expect(screen.getByText('其中 5 项未在当前筛选结果中显示。')).toBeVisible()
    const list = screen.getByRole('list', { name: '受影响的权限' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(6)
    expect(list).toHaveTextContent('删除工令（未显示）')
    expect(list).not.toHaveTextContent('同步 IPMS')
    fireEvent.click(within(list.closest<HTMLElement>('.arco-modal')!).getByRole('button', { name: '取消' }))
    await vi.waitFor(() => expect(screen.queryByText('确认移除以下 6 项权限？')).not.toBeInTheDocument())
    expect(box('查看工令')).toBeChecked()
    fireEvent.click(clear)
    fireEvent.click(await screen.findByRole('button', { name: '确认移除' }))
    expect(box('查看工令')).not.toBeChecked()
    const summary = screen.getByRole('status', { name: '本次改动' })
    fireEvent.click(within(summary).getByText(/查看全部/))
    expect(summary).toHaveTextContent('外发工令 · 删除工令')
    expect(summary).not.toHaveTextContent('同步 IPMS')
    expect(summary).toHaveTextContent('2 人保留个人授予')
  })

  it('未保存关闭要确认，授权冲突后不能用旧草稿再提交', async () => {
    mocks.put.mockRejectedValueOnce({ isAxiosError: true, response: { data: { code: 40903 } } })
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    fireEvent.click(box('编辑项目'))
    const save = screen.getByRole('button', { name: '保存权限' })
    fireEvent.click(save)
    expect(await screen.findByText(/授权已被他人修改/)).toBeVisible()
    expect(save).toBeDisabled()
    fireEvent.click(screen.getByRole('button', { name: '取消' }))
    fireEvent.click(await screen.findByRole('button', { name: '继续编辑' }))
    expect(box('编辑项目')).toBeChecked()
    expect(mocks.put).toHaveBeenCalledTimes(1)
  })

  it('重开抽屉后丢弃上次的迟到范围，读取失败不显示旧值且可重试', async () => {
    const get = mocks.get.getMockImplementation()!
    let done!: (result: unknown) => void
    const first = new Promise((resolve) => { done = resolve })
    let reads = 0
    mocks.get.mockImplementation(async (url: string) => {
      if (!url.endsWith('/data-scopes')) return get(url)
      if (++reads === 1) return first
      if (reads === 3) throw new Error('scopes unavailable')
      return { data: [{ domain: 'project', localScope: 'SELF' }] }
    })
    render(<MemoryRouter><RoleList /></MemoryRouter>)
    await openDrawer()
    const close = async () => {
      fireEvent.click(screen.getByRole('button', { name: '取消' }))
      await vi.waitFor(() => expect(screen.queryByRole('navigation', { name: '权限页面' })).not.toBeInTheDocument())
    }
    await close()
    await openDrawer()
    expect(await screen.findByText('仅与我相关')).toBeVisible()
    await act(async () => { done({ data: [{ domain: 'project', localScope: 'ALL' }] }) })
    expect(screen.getByText('仅与我相关')).toBeVisible()
    await close()
    await openDrawer()
    expect(await screen.findByText(/数据范围加载失败/)).toBeVisible()
    expect(screen.queryByRole('combobox', { name: '可查看的项目' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: '重试' }))
    expect(await screen.findByText('仅与我相关')).toBeVisible()
  })
})
