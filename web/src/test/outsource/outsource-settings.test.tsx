import { Message } from '@arco-design/web-react'
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import http from '../../api/client'
import AppRail from '../../layouts/AppRail'
import OutsourceLayout from '../../outsource/OutsourceLayout'
import OutsourceCustomersTab from '../../outsource/pages/OutsourceCustomersTab'
import OutsourceSettingsPage, { SyncDetailsPage } from '../../outsource/pages/OutsourceSettingsPage'
import OutsourceTypesTab from '../../outsource/pages/OutsourceTypesTab'
import { useAuth } from '../../store/auth'

function CurrentLocation() {
  const location = useLocation()
  return <output aria-label="当前地址">{location.pathname}</output>
}

function setInternalSession(permissions: string[]) {
  useAuth.setState({
    token: 'internal-token',
    user: { id: 7, employeeNo: 'buyer', realName: '采购', email: 'buyer@example.test', userType: 'INTERNAL', supplierId: null, isSystemAdmin: false },
    permissions,
    
    mustChangePassword: false,
    booted: true,
    generation: 3,
  })
}

const vendors = [{
  id: 1, name: '鼎亚', status: 'ACTIVE',
}]
const types = [{ id: 5, version: 'type-v1', code: 'OEMA', name: '进料+制造', status: 'ACTIVE', sortNo: 10, vendorIds: [1], vendorSpecVisible: true, vendorSpecDownloadable: true,
  importOwners: [] as { userId: number, realName: string, status: string }[],
  sendOwners: [{ userId: 9, realName: '采购甲', status: 'ACTIVE' }, { userId: 10, realName: '采购乙', status: 'DISABLED' }] }]
const aliases = [
  { id: 31, fullName: '庆鼎精密电子(淮安)有限公司', shortName: '庆鼎', manual: false, updatedAt: '2026-11-17T06:00:00.000Z' },
  { id: 32, fullName: '超颖电子电路股份有限公司', shortName: '超穎', manual: true, updatedAt: '2026-11-17T06:00:00.000Z' },
]
const cc = [{ userId: 21, employeeNo: 'pm', realName: '生管甲', email: 'pm@example.test', status: 'ACTIVE', modules: ['OUTSOURCE_NOTICE'] }]

function mockSettings() {
  return vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
    data: url.endsWith('/vendors') ? vendors : url.endsWith('/types') ? types : url.endsWith('/default-cc') ? cc
      : url.endsWith('/customers') ? aliases : [],
  } as never))
}

describe('外发类型负责人提示', () => {
  afterEach(() => { vi.restoreAllMocks() })

  it('某个动作已有类型指定了负责人时，没指定的启用类型用黄色标出；全都没指定时不提示', async () => {
    const owner = [{ userId: 9, realName: '生管甲', status: 'ACTIVE' }]
    const rows = [
      { ...types[0], id: 5, code: 'OEMA', name: '进料', importOwners: owner, sendOwners: [] },
      { ...types[0], id: 6, code: 'ODM', name: '设计', importOwners: [], sendOwners: [] },
      { ...types[0], id: 7, code: 'OLD', name: '停用', status: 'DISABLED', importOwners: [], sendOwners: [] },
    ]
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/types') ? rows : url.endsWith('/vendors') ? vendors : [],
    } as never))
    render(<OutsourceTypesTab />)

    const odm = within((await screen.findByText('ODM【设计】')).closest('tr')!)
    // 导入列：别的类型已有负责人，这个启用的类型没指定 → 黄色提示；发送列：谁都没指定 → 仍是“不限”。
    expect(odm.getAllByText('未指定负责人')).toHaveLength(1)
    expect(odm.getByText('不限')).toBeInTheDocument()
    expect(within(screen.getByText('OEMA【进料】').closest('tr')!).queryByText('未指定负责人')).not.toBeInTheDocument()
    expect(within(screen.getByText('OLD【停用】').closest('tr')!).queryByText('未指定负责人')).not.toBeInTheDocument()
  })
})

describe('工令协作入口与外发工令设定', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    useAuth.setState({ token: null, user: null, permissions: [], })
  })

  it('有查看权的内部员工可从业务切换栏进入外发工令', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:view'])
    render(
      <MemoryRouter initialEntries={['/']}>
        <Routes><Route path="*" element={<><AppRail active="collaboration" /><CurrentLocation /></>} /></Routes>
      </MemoryRouter>,
    )
    await user.click(screen.getByRole('button', { name: 'ODM/OEM工令协作' }))
    expect(screen.getByRole('status', { name: '当前地址' })).toHaveTextContent('/outsource/items')
  })

  it('厂商账号没有工令协作的内部入口', () => {
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings'])
    useAuth.setState({ user: { ...useAuth.getState().user!, userType: 'SUPPLIER', supplierId: 3 } })
    render(<MemoryRouter><AppRail active="collaboration" /></MemoryRouter>)
    expect(screen.queryByRole('button', { name: 'ODM/OEM工令协作' })).not.toBeInTheDocument()
  })

  it('外发工令设定默认显示客户简称，加载默认抄送，外发类型在外协管理设定', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings'])
    const get = mockSettings()
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)

    expect(screen.getByRole('heading', { name: '外发工令设定' })).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: '外发类型' })).not.toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: '外协邮箱' })).not.toBeInTheDocument()
    expect(screen.getByRole('tab', { name: '客户简称' })).toHaveAttribute('aria-selected', 'true')
    expect(await screen.findByText(aliases[0].fullName)).toBeInTheDocument()

    await user.click(screen.getByRole('tab', { name: '默认抄送' }))
    expect(await screen.findByText('生管甲')).toBeInTheDocument()
    expect(get).not.toHaveBeenCalledWith('/outsource/settings/types')
    expect(get).not.toHaveBeenCalledWith('/outsource/settings/vendors')
  })

  it('新增外发类型时只列启用厂商，创建时只提交类型资料及所选厂商', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings'])
    let savedTypes = [...types]
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/types') ? savedTypes : [...vendors, { id: 2, name: '旧厂商', status: 'DISABLED' }],
    } as never))
    const post = vi.spyOn(http, 'post').mockImplementation(async () => {
      const created = { ...types[0], id: 6, code: 'ENG', name: '工程', sortNo: 20 }
      savedTypes = [...savedTypes, created]
      return { data: created } as never
    })
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} } as never)
    render(<OutsourceTypesTab />)

    const original = within((await screen.findByText('OEMA【进料+制造】')).closest('tr')!)
    expect(screen.queryByRole('columnheader', { name: /转迅得电控/ })).not.toBeInTheDocument()
    expect(original.getByText('鼎亚')).toBeInTheDocument()
    // 负责人只读展示：没人负责显示“不限”，停用账号会标出。
    expect(original.getByText('不限')).toBeInTheDocument()
    expect(original.getByText('采购甲、采购乙（已停用）')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: '新增外发类型' }))
    const create = within(await screen.findByRole('dialog', { name: '新增外发类型' }))
    expect(create.queryByRole('switch', { name: '允许转迅得电控' })).not.toBeInTheDocument()
    expect(create.queryByRole('switch', { name: '状态' })).not.toBeInTheDocument()
    expect(create.queryByRole('checkbox', { name: /旧厂商/ })).not.toBeInTheDocument()
    await user.type(create.getByRole('textbox', { name: '类型代码' }), 'ENG')
    await user.type(create.getByRole('textbox', { name: '中文名称' }), '工程')
    await user.click(create.getByRole('checkbox', { name: '鼎亚' }))
    await user.click(create.getByRole('button', { name: '创建' }))
    expect(post).toHaveBeenCalledWith('/outsource/settings/types', { code: 'ENG', name: '工程', sortNo: 20, vendorIds: [1], vendorSpecVisible: true, vendorSpecDownloadable: true })
    const createdRow = within((await screen.findByText('ENG【工程】')).closest('tr')!)
    expect(createdRow.getByText('启用')).toBeInTheDocument()
    expect(createdRow.getByText('鼎亚')).toBeInTheDocument()
    expect(post).toHaveBeenCalledTimes(1)
    expect(put).not.toHaveBeenCalled()
  })

  it('编辑外发类型保留已选停用厂商，停用确认后将厂商与状态一次保存', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings'])
    const vendorOptions = [
      ...vendors, { id: 2, name: '原厂商', status: 'DISABLED' }, { id: 3, name: '其他停用厂商', status: 'DISABLED' },
    ]
    let saved = { ...types[0], vendorIds: [2] }
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/types') ? [saved] : vendorOptions,
    } as never))
    const put = vi.spyOn(http, 'put').mockImplementation(async () => {
      saved = { ...saved, vendorIds: [1], status: 'DISABLED' }
      return { data: saved } as never
    })
    render(<OutsourceTypesTab />)

    const row = within((await screen.findByText('OEMA【进料+制造】')).closest('tr')!)
    expect(screen.getByRole('columnheader', { name: /^可用厂商/ })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /^状态/ })).toBeInTheDocument()
    expect(row.getAllByRole('button').map((button) => button.textContent)).toEqual(['编辑'])
    expect(row.getByText('原厂商')).toBeInTheDocument()
    expect(row.getByText('启用')).toBeInTheDocument()
    await user.click(row.getByRole('button', { name: '编辑' }))

    const edit = within(await screen.findByRole('dialog', { name: '编辑外发类型' }))
    const former = edit.getByRole('checkbox', { name: '原厂商（已停用）' })
    expect(former).toBeChecked()
    expect(edit.queryByRole('checkbox', { name: /其他停用厂商/ })).not.toBeInTheDocument()
    await user.click(former)
    await user.click(edit.getByRole('checkbox', { name: '鼎亚' }))
    expect(edit.queryByRole('switch', { name: '允许转迅得电控' })).not.toBeInTheDocument()
    await user.click(edit.getByRole('switch', { name: '状态' }))
    await user.click(edit.getByRole('button', { name: '保存' }))
    const confirmationTitle = '确认停用外发类型“OEMA【进料+制造】”？'
    const confirmation = within(await screen.findByRole('dialog', { name: confirmationTitle }))
    expect(put).not.toHaveBeenCalled()
    await user.click(confirmation.getByRole('button', { name: '取消' }))
    await waitFor(() => expect(screen.queryByRole('dialog', { name: confirmationTitle })).not.toBeInTheDocument())
    expect(put).not.toHaveBeenCalled()
    expect(edit.getByRole('checkbox', { name: '鼎亚' })).toBeChecked()

    await user.click(edit.getByRole('button', { name: '保存' }))
    const confirmed = within(await screen.findByRole('dialog', { name: confirmationTitle }))
    await user.click(confirmed.getByRole('button', { name: '停用' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/settings/types/5', {
      code: 'OEMA', name: '进料+制造', sortNo: 10, vendorIds: [1], status: 'DISABLED', vendorSpecVisible: null, vendorSpecDownloadable: null,
      expectedVersion: 'type-v1',
    }))
    expect(await row.findByText('停用')).toBeInTheDocument()
    expect(row.getByText('鼎亚')).toBeInTheDocument()
    expect(row.getAllByRole('button').map((button) => button.textContent)).toEqual(['编辑'])
    expect(put).toHaveBeenCalledTimes(1)
    await user.click(row.getByRole('button', { name: '编辑' }))
    const reopened = within(await screen.findByRole('dialog', { name: '编辑外发类型' }))
    expect(reopened.getByRole('switch', { name: '状态' })).not.toBeChecked()
  })

  it('外发类型可独立设置厂商预览和下载，支持仅下载和仅预览', async () => {
    const user = userEvent.setup()
    let savedTypes = [...types]
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/types') ? savedTypes : vendors,
    } as never))
    const post = vi.spyOn(http, 'post').mockImplementation(async () => {
      const created = { ...types[0], id: 6, code: 'ODM', name: '设计', sortNo: 20, vendorIds: [], vendorSpecVisible: false }
      savedTypes = [...savedTypes, created]
      return { data: created } as never
    })
    const put = vi.spyOn(http, 'put').mockImplementation(async () => {
      savedTypes = savedTypes.map((type) => type.id === 6 ? { ...type, vendorSpecVisible: true, vendorSpecDownloadable: false } : type)
      return { data: savedTypes[1] } as never
    })
    render(<OutsourceTypesTab />)

    expect(await screen.findByRole('columnheader', { name: /^厂商预览规范书/ })).toBeInTheDocument()
    expect(within((await screen.findByText('OEMA【进料+制造】')).closest('tr')!).getByText('可预览')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: '新增外发类型' }))
    const create = within(await screen.findByRole('dialog', { name: '新增外发类型' }))
    const spec = create.getByRole('switch', { name: '厂商预览功能规范书' })
    expect(spec).toBeChecked()
    expect(create.getByRole('switch', { name: '厂商下载功能规范书' })).toBeChecked()
    expect(create.getByText(/厂商预览和下载分别设置/)).toBeInTheDocument()
    await user.type(create.getByRole('textbox', { name: '类型代码' }), 'ODM')
    await user.type(create.getByRole('textbox', { name: '中文名称' }), '设计')
    await user.click(spec)
    expect(create.getByRole('switch', { name: '厂商下载功能规范书' })).toBeChecked()
    await user.click(create.getByRole('button', { name: '创建' }))
    expect(post).toHaveBeenCalledWith('/outsource/settings/types', { code: 'ODM', name: '设计', sortNo: 20, vendorIds: [], vendorSpecVisible: false, vendorSpecDownloadable: true })
    const odm = within((await screen.findByText('ODM【设计】')).closest('tr')!)
    expect(odm.getByText('不可预览')).toBeInTheDocument()
    expect(odm.getByText('可下载')).toBeInTheDocument()

    await user.click(odm.getByRole('button', { name: '编辑' }))
    const edit = within(await screen.findByRole('dialog', { name: '编辑外发类型' }))
    expect(edit.getByRole('switch', { name: '厂商预览功能规范书' })).not.toBeChecked()
    await user.click(edit.getByRole('switch', { name: '厂商预览功能规范书' }))
    await user.click(edit.getByRole('switch', { name: '厂商下载功能规范书' }))
    await user.click(edit.getByRole('button', { name: '保存' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/settings/types/6', {
      code: 'ODM', name: '设计', sortNo: 20, vendorIds: null, status: null, vendorSpecVisible: true, vendorSpecDownloadable: false,
      expectedVersion: 'type-v1',
    }))
    expect(await odm.findByText('可预览')).toBeInTheDocument()
    expect(odm.getByText('不可下载')).toBeInTheDocument()
  })

  it('别人先改过外发类型时保留对话框和输入，并刷新列表', async () => {
    const user = userEvent.setup()
    let current = types[0]
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => ({ data: url.endsWith('/types') ? [current] : vendors }) as never)
    vi.spyOn(http, 'put').mockImplementation(async () => {
      current = { ...current, name: '他人改名', version: 'type-v2' }
      throw { isAxiosError: true, response: { status: 409, data: { code: 40903, message: '资料已被其他人修改' } } }
    })
    render(<OutsourceTypesTab />)
    await user.click(within((await screen.findByText('OEMA【进料+制造】')).closest('tr')!).getByRole('button', { name: '编辑' }))
    const edit = within(await screen.findByRole('dialog', { name: '编辑外发类型' }))
    const name = edit.getByRole('textbox', { name: '中文名称' })
    await user.clear(name)
    await user.type(name, '我的改名')
    await user.click(edit.getByRole('button', { name: '保存' }))
    expect(await screen.findByText('OEMA【他人改名】')).toBeInTheDocument()
    expect(name).toHaveValue('我的改名')
  })

  it('没有厂商可选时新增外发类型显示空状态', async () => {
    const user = userEvent.setup()
    vi.spyOn(http, 'get').mockResolvedValue({ data: [] } as never)
    render(<OutsourceTypesTab />)
    await screen.findByText('暂无外发类型')
    await user.click(screen.getByRole('button', { name: '新增外发类型' }))
    const create = within(await screen.findByRole('dialog', { name: '新增外发类型' }))
    expect(create.getByText('请先新增外协厂商')).toBeInTheDocument()
    expect(create.queryByRole('checkbox')).not.toBeInTheDocument()
  })

  it('重新启用外发类型时直接保存状态，保留服务器上的厂商映射', async () => {
    const user = userEvent.setup()
    const type = { ...types[0], status: 'DISABLED' }
    vi.spyOn(http, 'get').mockImplementation(async (url) => ({ data: url.endsWith('/types') ? [type] : vendors }))
    const put = vi.spyOn(http, 'put').mockImplementation(async () => {
      type.status = 'ACTIVE'
      return { data: type }
    })
    render(<OutsourceTypesTab />)
    const row = within((await screen.findByText('OEMA【进料+制造】')).closest('tr')!)
    await user.click(row.getByRole('button', { name: '编辑' }))
    const edit = within(await screen.findByRole('dialog', { name: '编辑外发类型' }))
    await user.click(edit.getByRole('switch', { name: '状态' }))
    await user.click(edit.getByRole('button', { name: '保存' }))
    expect(await row.findByText('启用')).toBeInTheDocument()
    expect(put).toHaveBeenCalledExactlyOnceWith('/outsource/settings/types/5', {
      code: 'OEMA', name: '进料+制造', sortNo: 10, vendorIds: null, status: 'ACTIVE', vendorSpecVisible: null, vendorSpecDownloadable: null,
      expectedVersion: 'type-v1',
    })
  })

  it('默认抄送的人员选项列出全部内部账号，可本地搜索，未填邮箱的不可选', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings'])
    const people = Array.from({ length: 30 }, (_, i) => ({
      userId: 100 + i, employeeNo: `e${String(i).padStart(2, '0')}`, realName: `员工${i}`, email: `e${i}@example.test`, status: 'ACTIVE',
    }))
    const options = [...people, { userId: 200, employeeNo: 'nomail', realName: '无邮箱', email: '', status: 'ACTIVE' }]
    const get = vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/cc-user-options') ? options : url.endsWith('/default-cc') ? cc : url.endsWith('/vendors') ? vendors : [],
    } as never))
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)
    await user.click(await screen.findByRole('tab', { name: '默认抄送' }))
    await screen.findByText('生管甲')

    const picker = screen.getByRole('combobox', { name: '选择抄送人员' })
    await user.click(picker)
    await user.keyboard('员工29')
    expect(await screen.findByRole('option', { name: /员工29/ })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /员工28/ })).not.toBeInTheDocument()
    await user.clear(picker.querySelector('input') ?? picker)
    await user.keyboard('无邮箱')
    expect(await screen.findByRole('option', { name: /未填写邮箱/ })).toHaveClass('arco-select-option-disabled')
    expect(get.mock.calls.filter(([url]) => url === '/outsource/settings/cc-user-options')).toHaveLength(1)
    expect(get).toHaveBeenCalledWith('/outsource/settings/cc-user-options')
  })

  it('默认抄送新增和修改时按人员保存多个模块，每人至少一个', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings'])
    const option = { userId: 22, employeeNo: 'ee', realName: '电控甲', email: 'ee@example.test', status: 'ACTIVE' }
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/cc-user-options') ? [option] : url.endsWith('/default-cc') ? cc : [],
    } as never))
    const both = ['OUTSOURCE_NOTICE', 'ELECTRICAL_HANDOFF']
    const put = vi.spyOn(http, 'put').mockResolvedValueOnce({ data: [...cc, { ...option, modules: both }] } as never)
      .mockResolvedValueOnce({ data: [...cc, { ...option, modules: ['ELECTRICAL_HANDOFF'] }] } as never)
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)
    await user.click(await screen.findByRole('tab', { name: '默认抄送' }))
    await screen.findByText('生管甲')

    const modules = within(screen.getByRole('group', { name: '新增人员的适用模块' }))
    const notice = modules.getByRole('checkbox', { name: '外发邮件' })
    await user.click(notice)
    await user.click(screen.getByRole('combobox', { name: '选择抄送人员' }))
    fireEvent.click(await screen.findByRole('option', { name: /电控甲/ }))
    const add = screen.getByRole('button', { name: '加入' })
    expect(add).toBeDisabled()
    expect(put).not.toHaveBeenCalled()
    await user.click(notice)
    await user.click(modules.getByRole('checkbox', { name: '转迅得电控' }))
    await user.click(add)
    const existing = { userId: 21, modules: ['OUTSOURCE_NOTICE'] }
    expect(put).toHaveBeenLastCalledWith('/outsource/settings/default-cc', { entries: [existing, { userId: 22, modules: both }] })

    const added = within(await screen.findByRole('group', { name: '电控甲的适用模块' }))
    const addedNotice = added.getByRole('checkbox', { name: '外发邮件' })
    const addedHandoff = added.getByRole('checkbox', { name: '转迅得电控' })
    expect(addedNotice).toBeChecked()
    expect(addedHandoff).toBeChecked()
    await user.click(addedNotice)
    expect(put).toHaveBeenLastCalledWith('/outsource/settings/default-cc', {
      entries: [existing, { userId: 22, modules: ['ELECTRICAL_HANDOFF'] }],
    })
    await waitFor(() => expect(addedHandoff).toBeDisabled())
    expect(addedHandoff).toBeChecked()
    await user.click(addedHandoff)
    expect(put).toHaveBeenCalledTimes(2)
  })

  it('仅明细权限可独立阅读，不加载工令、连接或其他配置', async () => {
    setInternalSession(['outsource:sync_view'])
    const get = vi.spyOn(http, 'get').mockResolvedValue({ data: {
      running: false, ipmsConfigured: true, lastError: '测试批次失败', runId: 'readonly', retryable: 1,
    } })
    render(<MemoryRouter><SyncDetailsPage /></MemoryRouter>)
    expect(await screen.findByText('测试批次失败')).toBeVisible()
    expect(get.mock.calls.map(([url]) => url)).toEqual(['/outsource/sync-status'])
    expect(screen.queryByRole('button', { name: /同步全部|重试失败工令/ })).toBeNull()
    expect(screen.queryByRole('switch')).toBeNull()
  })

  it('更新外发工令的定时同步可以停止和开启', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings'])
    const syncStatus = {
      syncTime: '03:30', scheduleEnabled: true, ipmsConfigured: true, running: false, lastStartedAt: null, lastFinishedAt: null,
      lastSuccessAt: null, lastError: null, lastTrigger: null, lastProcessed: 0, lastChanged: 0, lastClosed: 0, lastMissing: 0,
    }
    const mirrorSettings = {
      baseUrl: 'http://203.0.113.10:6001', configBaseUrl: null, saved: true, account: 'reader', passwordSet: true,
      accountConfigured: true, syncTime: '03:00', scheduleEnabled: true,
    }
    const mirrorStatus = {
      phase: 'IDLE', runMode: null, page: null, pageSize: 100, fetched: 0, pages: 0, total: null, pendingReason: null, startedAt: null,
      lastFinishedAt: null, lastSuccessAt: null, lastError: null, lastTrigger: null, lastCount: 0, mirrorCount: 0, preview: [],
    }
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/sync-control') ? { ...syncStatus, lastError: '不应显示此报告' } : url.endsWith('/mes-mirror/settings') ? mirrorSettings
        : url.endsWith('/mes-mirror/status') ? mirrorStatus : url.endsWith('/vendors') ? vendors : [],
    } as never))
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: { ...syncStatus, scheduleEnabled: false } } as never)
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)

    await user.click(await screen.findByRole('tab', { name: 'IPMS 同步' }))
    const toggle = await screen.findByRole('switch', { name: '定时同步' })
    expect(toggle).toBeChecked()
    expect(screen.queryByText('不应显示此报告')).toBeNull()
    expect(vi.mocked(http.get).mock.calls.some(([url]) => url === '/outsource/sync-status')).toBe(false)
    await user.click(toggle)
    expect(put).toHaveBeenCalledWith('/outsource/settings/sync-schedule', { enabled: false })
    await waitFor(() => expect(toggle).not.toBeChecked())
    // Without outsource:manage there is no manual sync here (the server would refuse it).
    expect(screen.queryByRole('button', { name: /同步全部/ })).not.toBeInTheDocument()
  })

  it('有管理权限时，更新外发工令可以立即同步全部未完成项目', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings', 'outsource:fill', 'outsource:sync_view', 'outsource:sync', 'outsource:sync_all'])
    const syncStatus = {
      syncTime: '03:30', scheduleEnabled: true, ipmsConfigured: true, running: false, lastStartedAt: null, lastFinishedAt: null,
      lastSuccessAt: null, lastError: null, lastTrigger: null, lastProcessed: 0, lastChanged: 0, lastClosed: 0, lastMissing: 0,
    }
    const mirrorStatus = {
      phase: 'IDLE', runMode: null, page: null, pageSize: 100, fetched: 0, pages: 0, total: null, pendingReason: null, startedAt: null,
      lastFinishedAt: null, lastSuccessAt: null, lastError: null, lastTrigger: null, lastCount: 0, mirrorCount: 0, preview: [],
    }
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/sync-status') ? syncStatus : url.endsWith('/mes-mirror/status') ? mirrorStatus
        : url.endsWith('/mes-mirror/settings') ? { baseUrl: '', configBaseUrl: null, saved: false, account: '', passwordSet: false, accountConfigured: false, syncTime: '03:00', scheduleEnabled: false }
          : url.endsWith('/vendors') ? vendors : [],
    } as never))
    const post = vi.spyOn(http, 'post').mockResolvedValue({
      data: { ...syncStatus, lastTrigger: 'MANUAL', lastFinishedAt: '2026-11-19T12:00:00Z', lastSuccessAt: '2026-11-19T12:00:00Z', lastProcessed: 12, lastChanged: 3 },
    } as never)
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)

    await user.click(await screen.findByRole('tab', { name: 'IPMS 同步' }))
    await user.click(await screen.findByRole('button', { name: /同步全部/ }))
    fireEvent.click(await screen.findByRole('button', { name: '确定' }))
    expect(post).toHaveBeenCalledWith('/outsource/items/sync', { itemIds: null })
    expect(await screen.findByText(/处理 12，变更 3/)).toBeInTheDocument()
  })


  it('客户简称：从 IPMS 同步、搜索、编辑，以及为缺少简称的客户新增', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings'])
    let current = aliases
    let missing = [{ fullName: '深圳市泰雪科技有限公司', mesWorkOrders: 3, outsourceItems: 0 }]
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/customers/missing') ? missing : url.endsWith('/customers') ? current
        : url.endsWith('/vendors') ? vendors : url.endsWith('/types') ? types : url.endsWith('/default-cc') ? cc : [],
    } as never))
    const synced = [...aliases, { id: 33, fullName: '广州广合科技股份有限公司', shortName: '廣合', manual: false, updatedAt: '2026-11-17T07:00:00.000Z' }]
    const post = vi.spyOn(http, 'post').mockImplementation((url: string) => {
      if (url.endsWith('/sync')) { current = synced; return Promise.resolve({ data: { rows: 9, customers: 3, added: 1, updated: 0, keptManual: 0, aliases: synced } } as never) }
      const added = { id: 34, fullName: '深圳市泰雪科技有限公司', shortName: '泰雪', manual: true, updatedAt: '2026-11-17T08:00:00.000Z' }
      current = [...current, added]; missing = []
      return Promise.resolve({ data: added } as never)
    })
    const put = vi.spyOn(http, 'put').mockImplementation(() => {
      current = current.map((row) => row.id === 31 ? { ...row, shortName: '庆鼎淮安', manual: true } : row)
      return Promise.resolve({ data: current[0] } as never)
    })
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)

    await user.click(await screen.findByRole('tab', { name: '客户简称' }))
    const row = (await screen.findByText('庆鼎精密电子(淮安)有限公司')).closest('tr')!
    expect(within(row).getByText('庆鼎')).toBeInTheDocument()
    expect(within(row).getByText('IPMS')).toBeInTheDocument()
    expect(within(row).getByRole('button', { name: '删除' })).toBeDisabled()
    expect(within(screen.getByText('超颖电子电路股份有限公司').closest('tr')!).getByText('手动')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /从 IPMS 同步/ }))
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/settings/customers/sync'))
    expect(await screen.findByText('广州广合科技股份有限公司')).toBeInTheDocument()

    await user.type(screen.getByPlaceholderText('客户全称或简称'), '廣合')
    expect(screen.queryByText('庆鼎精密电子(淮安)有限公司')).not.toBeInTheDocument()
    await user.clear(screen.getByPlaceholderText('客户全称或简称'))

    const qingding = (await screen.findByText('庆鼎精密电子(淮安)有限公司')).closest('tr')!
    await user.click(within(qingding).getByRole('button', { name: '编辑' }))
    const input = await screen.findByLabelText('客户简称')
    await user.clear(input)
    await user.type(input, ' 庆鼎淮安 ')
    await user.click(screen.getByRole('button', { name: '保存' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/settings/customers/31', { shortName: '庆鼎淮安' }))
    expect(await screen.findByText('庆鼎淮安')).toBeInTheDocument()

    // 新增 starts in the full name; for a missing customer the full name is filled in and the short name has the focus.
    await user.click(screen.getByRole('button', { name: /新增/ }))
    await waitFor(() => expect(screen.getByLabelText('客户全称')).toHaveFocus())
    await user.click(screen.getByRole('button', { name: '取消' }))

    // Customers without a short name are listed; setting one adds a manual pair.
    await user.click(screen.getByText(/缺少简称 1/))
    const missingRow = (await screen.findByText('深圳市泰雪科技有限公司')).closest('tr')!
    await user.click(within(missingRow).getByRole('button', { name: '设置简称' }))
    expect(await screen.findByLabelText('客户全称')).toHaveValue('深圳市泰雪科技有限公司')
    await waitFor(() => expect(screen.getByLabelText('客户简称')).toHaveFocus())
    await user.type(screen.getByLabelText('客户简称'), '泰雪')
    await user.click(screen.getByRole('button', { name: '保存' }))
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/settings/customers', { fullName: '深圳市泰雪科技有限公司', shortName: '泰雪' }))
    expect(await screen.findByText(/缺少简称 0/)).toBeInTheDocument()
  })

  it('栏位设定：不能新增栏位，厂商可见可切换，固定显示的栏位不能关闭，内部填写可指定角色', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource', 'outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:field_access', 'outsource:ipms_settings'])
    const field = (id: number, key: string, label: string, extra: Record<string, unknown> = {}) => ({
      id, key, builtIn: true, label, dataType: 'TEXT', options: [], category: 'MANUAL', sortNo: id * 10, status: 'ACTIVE', pinned: false,
      vendorVisible: true, vendorVisibleLocked: false, vendorEditable: false, vendorEditableAllowed: true, editorScope: 'ALL',
      editorScopeAllowed: true, editorRoleIds: [], inUse: false, updatedAt: '2026-11-19T00:00:00.000Z',
      notifyOnChange: false, notifyOnChangeAllowed: true, ...extra,
    })
    const settings = {
      fields: [
        field(19, 'electricalHandoff', '转迅得研发电控设计', { category: 'FIXED', dataType: 'BOOLEAN', pinned: true, vendorVisibleLocked: true,
          editorScope: 'NONE', editorScopeAllowed: false, notifyOnChangeAllowed: false }),
        field(3, 'workOrderNo', '工令', { category: 'FIXED', pinned: true, vendorVisibleLocked: true, editorScope: 'NONE', editorScopeAllowed: false }),
        field(6, 'hasRobotV', '是否有RobotV', { builtIn: false, dataType: 'BOOLEAN', category: 'CUSTOM', vendorVisible: false }),
        field(18, 'remark', '备注'),
      ],
      roles: [{ id: 71, name: '采购', canFill: true }, { id: 72, name: '机构', canFill: false }],
    }
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url === '/outsource/settings/fields' ? settings : [],
    } as never))
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: settings } as never)
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)

    await user.click(await screen.findByRole('tab', { name: '栏位设定' }))
    expect(await screen.findByRole('switch', { name: '工令 厂商可见' })).toBeDisabled()
    const handoff = within(screen.getByText('转迅得研发电控设计').closest('tr')!)
    expect(handoff.getByRole('button', { name: '编辑' })).toBeDisabled()
    expect(handoff.getByRole('switch', { name: /厂商可见/ })).toBeDisabled()
    expect(handoff.getByRole('switch', { name: /厂商可见/ })).toBeChecked()
    expect(handoff.getByRole('switch', { name: /变更时通知/ })).toBeDisabled()
    expect(screen.queryByRole('button', { name: /新增栏位/ })).not.toBeInTheDocument()

    await user.click(screen.getByRole('switch', { name: '是否有RobotV 厂商可见' }))
    await user.click(await screen.findByRole('button', { name: '确定' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/settings/fields/6', { vendorVisible: true }))

    await user.click(screen.getByRole('switch', { name: '备注 变更时通知' }))
    await user.click(await screen.findByRole('button', { name: '确定' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/settings/fields/18', { notifyOnChange: true }))

    const remark = screen.getByText('备注').closest('tr')!
    await user.click(within(remark).getByRole('button', { name: '编辑' }))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('radio', { name: '指定角色' }))
    await user.click(within(dialog).getByRole('combobox', { name: /可填写的角色/ }))
    // In multiple mode role=option is a wrapper; the inner option element takes the click.
    const option = (await screen.findAllByRole('option', { name: '机构（无填写权限）' })).at(-1)!
    expect(within(dialog).queryByRole('alert')).not.toBeInTheDocument()
    fireEvent.click(option.querySelector('.arco-select-option') ?? option)
    expect(await within(dialog).findByText(/^机构没有「查看外发工令」或「填写栏位」权限/)).toBeVisible()
    await user.click(within(dialog).getByRole('button', { name: '保存' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/settings/fields/18', { editorScope: 'ROLES', editorRoleIds: [72], editorUserIds: [] }))
  })

  it('有查看和发送权限时，业务切换栏的工令协作入口显示待发送数量，点击进入外发工令', async () => {
    const user = userEvent.setup()
    setInternalSession(['dashboard', 'project:view', 'outsource:view', 'outsource:send'])
    useAuth.setState({ })
    const get = vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url === '/outsource/send-queue' ? { count: 3 } : [],
    } as never))
    render(<MemoryRouter initialEntries={['/']}><AppRail active="collaboration" /><CurrentLocation /></MemoryRouter>)

    const entry = await screen.findByRole('button', { name: 'ODM/OEM工令协作' })
    expect(await within(entry).findByText('3')).toBeInTheDocument()
    expect(get).toHaveBeenCalledWith('/outsource/send-queue', expect.anything())
    await user.click(entry)
    expect(screen.getByRole('status', { name: '当前地址' })).toHaveTextContent('/outsource/items')
  })

  it('栏位设定停用前需二次确认，启用按钮带绿色语义', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:field_access', 'outsource:ipms_settings'])
    const fieldsSettings = {
      fields: [{
        id: 6, key: 'hasRobotV', builtIn: false, label: '是否有RobotV', dataType: 'BOOLEAN', options: [], category: 'CUSTOM',
        sortNo: 60, status: 'ACTIVE', pinned: false, vendorVisible: false, vendorVisibleLocked: false, vendorEditable: false,
        vendorEditableAllowed: true, editorScope: 'ALL', editorScopeAllowed: true, editorRoleIds: [], inUse: false, updatedAt: '2026-11-19T00:00:00.000Z',
      }],
      roles: [],
    }
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url === '/outsource/settings/fields' ? fieldsSettings : url.endsWith('/vendors') ? vendors : [],
    } as never))
    const put = vi.spyOn(http, 'put').mockResolvedValue({
      data: { ...fieldsSettings, fields: [{ ...fieldsSettings.fields[0], status: 'DISABLED' }] },
    } as never)
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)

    await user.click(screen.getByRole('tab', { name: '栏位设定' }))
    const fieldRow = within((await screen.findByText('是否有RobotV')).closest('tr')!)
    await user.click(fieldRow.getByRole('button', { name: '停用' }))
    expect(put).not.toHaveBeenCalled()
    fireEvent.click(await screen.findByRole('button', { name: '确定' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/settings/fields/6/status', { status: 'DISABLED' }))
    expect(await within(screen.getByText('是否有RobotV').closest('tr')!).findByRole('button', { name: '启用' })).toHaveClass('arco-btn-status-success')
  })
})

describe('外协设定与入口回归保护', () => {
  const originalHidden = Object.getOwnPropertyDescriptor(document, 'hidden')
  const originalVisibility = Object.getOwnPropertyDescriptor(document, 'visibilityState')

  const baseSyncStatus = {
    syncTime: '03:30', scheduleEnabled: true, ipmsConfigured: true, running: false, lastStartedAt: null, lastFinishedAt: null,
    lastSuccessAt: null, lastError: null, lastTrigger: null, lastProcessed: 0, lastChanged: 0, lastClosed: 0, lastMissing: 0,
  }
  const baseMirrorSettings = {
    baseUrl: 'http://203.0.113.10:6001', configBaseUrl: null, saved: true, account: 'reader', passwordSet: true,
    accountConfigured: true, syncTime: '03:00', scheduleEnabled: true,
  }
  const baseMirrorStatus = {
    phase: 'IDLE', runMode: null, page: null, pageSize: 100, fetched: 0, pages: 0, total: null, pendingReason: null, startedAt: null,
    lastFinishedAt: null, lastSuccessAt: null, lastError: null, lastTrigger: null, lastCount: 0, mirrorCount: 0, preview: [],
  }

  afterEach(() => {
    vi.useRealTimers()
    vi.restoreAllMocks()
    if (originalHidden) Object.defineProperty(document, 'hidden', originalHidden)
    else delete (document as unknown as Record<string, unknown>).hidden
    if (originalVisibility) Object.defineProperty(document, 'visibilityState', originalVisibility)
    else delete (document as unknown as Record<string, unknown>).visibilityState
    useAuth.setState({ token: null, user: null, permissions: [], })
  })

  it('非内部员工访问外发工令 403 页面提供返回首页按钮并可跳回首页', async () => {
    const user = userEvent.setup()
    setInternalSession([])
    useAuth.setState({ user: { ...useAuth.getState().user!, userType: 'SUPPLIER', supplierId: 3 } })
    render(
      <MemoryRouter initialEntries={['/outsource/items']}>
        <Routes>
          <Route path="/outsource/*" element={<OutsourceLayout />} />
          <Route path="/" element={<CurrentLocation />} />
        </Routes>
      </MemoryRouter>,
    )

    expect(screen.getByText('没有 ODM/OEM工令协作 的可用功能')).toBeInTheDocument()
    const homeBtn = screen.getByRole('button', { name: '返回首页' })
    await user.click(homeBtn)
    expect(screen.getByRole('status', { name: '当前地址' })).toHaveTextContent('/')
  })

  it('父级设定加载失败仅阻断依赖页签，客户简称与 IPMS 同步等独立页签仍可正常加载', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings', 'outsource:fill', 'outsource:sync_view', 'outsource:sync', 'outsource:sync_all'])
    vi.spyOn(http, 'get').mockImplementation((url: string) => {
      if (url.endsWith('/default-cc')) {
        return Promise.reject(new Error('parent failed'))
      }
      if (url.endsWith('/customers')) return Promise.resolve({ data: aliases } as never)
      if (url.endsWith('/customers/missing')) return Promise.resolve({ data: [] } as never)
      if (url.endsWith('/sync-status')) return Promise.resolve({ data: baseSyncStatus } as never)
      if (url.endsWith('/mes-mirror/settings')) return Promise.resolve({ data: baseMirrorSettings } as never)
      if (url.endsWith('/mes-mirror/status')) return Promise.resolve({ data: baseMirrorStatus } as never)
      return Promise.resolve({ data: [] } as never)
    })

    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)
    expect(await screen.findByText('庆鼎精密电子(淮安)有限公司')).toBeInTheDocument()
    expect(screen.queryByText('设定加载失败')).not.toBeInTheDocument()

    await user.click(screen.getByRole('tab', { name: '默认抄送' }))
    expect(screen.getByText('设定加载失败')).toBeInTheDocument()

    await user.click(screen.getByRole('tab', { name: '客户简称' }))
    expect(screen.queryByText('设定加载失败')).not.toBeInTheDocument()
    expect(await screen.findByText('庆鼎精密电子(淮安)有限公司')).toBeInTheDocument()

    await user.click(screen.getByRole('tab', { name: 'IPMS 同步' }))
    expect(screen.queryByText('设定加载失败')).not.toBeInTheDocument()
    expect(await screen.findByRole('switch', { name: '定时同步' })).toBeInTheDocument()
  })

  it('后台任务入队不提前报成功，轮询进度，完成后可按批次重试失败工令', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:ipms_settings', 'outsource:sync_view', 'outsource:sync', 'outsource:sync_all'])
    const success = vi.spyOn(Message, 'success')
    const warning = vi.spyOn(Message, 'warning')
    const queued = {
      ...baseSyncStatus, workerEnabled: false, runId: 'queued-1', running: true, lastTrigger: 'MANUAL',
      live: { stage: '排队中', workOrderNo: null, processed: 0, total: 3, succeeded: 0, failed: 0, missing: 0 },
    }
    const progress = { ...queued, live: { ...queued.live, stage: '功能规范书', workOrderNo: 'W003', processed: 2, succeeded: 1, failed: 1 } }
    const finished = {
      ...queued, running: false, live: null, retryable: 1, lastFinishedAt: '2026-11-09T18:00:05Z',
      lastReport: { total: 3, succeeded: 2, failed: 1, unprocessed: 0, taskCount: 5, specsAdded: 0, specsUpdated: 1,
        specsUnchanged: 0, specsCached: 0, specsAbsent: 1, specsRemoved: 0, issues: [] },
    }
    const statuses = [baseSyncStatus, progress, finished]
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => ({
      data: url.endsWith('/sync-status') ? statuses.shift() : url.endsWith('/mes-mirror/status') ? baseMirrorStatus
        : url.endsWith('/mes-mirror/settings') ? baseMirrorSettings : [],
    } as never))
    const post = vi.spyOn(http, 'post').mockResolvedValueOnce({ data: queued } as never)
      .mockResolvedValueOnce({ data: { ...queued, runId: 'queued-2' } } as never)
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)
    await user.click(await screen.findByRole('tab', { name: 'IPMS 同步' }))
    await user.click(await screen.findByRole('button', { name: '同步全部' }))
    fireEvent.click(await screen.findByRole('button', { name: '确定' }))
    expect(await screen.findByText('排队中')).toBeVisible()
    expect(success).not.toHaveBeenCalled()
    await act(async () => { fireEvent(document, new Event('visibilitychange')) })
    expect(screen.getByText('当前工令 W003')).toBeVisible()
    expect(screen.getByText('已处理 2 / 3')).toBeVisible()
    await act(async () => { fireEvent(document, new Event('visibilitychange')) })
    expect(warning).toHaveBeenCalledWith('成功 2，失败 1，IPMS 查无 0，未处理 0')
    await user.click(await screen.findByRole('button', { name: '重试失败工令 (1)' }))
    expect(post).toHaveBeenLastCalledWith('/outsource/items/sync', { itemIds: null, retryRunId: 'queued-1' })
    expect(post).toHaveBeenCalledTimes(2)
    expect(screen.queryByText('重试失败工令 (1)')).toBeNull()
  })

  it('手动同步部分失败时重新读取最近一次明细，区分工令与任务并展示原因及建议', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:ipms_settings', 'outsource:sync_view', 'outsource:sync', 'outsource:sync_all'])
    let failed = false
    const partial = {
      ...baseSyncStatus, lastTrigger: 'MANUAL', lastFinishedAt: '2026-11-09T18:00:05Z', pendingImports: 1, workerEnabled: false,
      lastError: '功能规范书抓取失败 1 条', lastProcessed: 2, lastChanged: 1,
      lastReport: { total: 2, succeeded: 1, failed: 1, unprocessed: 0, taskCount: 5,
        specsAdded: 0, specsUpdated: 1, specsUnchanged: 0, specsCached: 0, specsAbsent: 0, specsRemoved: 0,
        issues: [{ workOrderNo: 'WO199', stage: '规范书', reason: 'IPMS 请求超时', suggestion: '网络恢复后同步所选工令' }] },
    }
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => ({
      data: url.endsWith('/sync-status') ? (failed ? partial : baseSyncStatus) : url.endsWith('/mes-mirror/status') ? baseMirrorStatus
        : url.endsWith('/mes-mirror/settings') ? baseMirrorSettings : [],
    } as never))
    vi.spyOn(http, 'post').mockImplementation(async () => { failed = true; throw new Error('503') })
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)
    await user.click(await screen.findByRole('tab', { name: 'IPMS 同步' }))
    await user.click(await screen.findByRole('button', { name: '同步全部' }))
    fireEvent.click(await screen.findByRole('button', { name: '确定' }))
    expect(await screen.findByText('部分失败')).toBeVisible()
    for (const value of [/共 2，成功 1，失败 1/, /手动完成于/, /后台服务未启用/, '导入待同步 1 条', '抓取 5 条',
      /更新 1，未变 0/, 'WO199', 'IPMS 请求超时', '网络恢复后同步所选工令']) {
      expect(screen.getByText(value)).toBeVisible()
    }
  })

  it('IPMS 未配置时立即同步按钮不可点击且不发起同步请求', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings', 'outsource:fill', 'outsource:sync_view', 'outsource:sync', 'outsource:sync_all'])
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/sync-status') ? { ...baseSyncStatus, ipmsConfigured: false, running: false }
        : url.endsWith('/mes-mirror/settings') ? baseMirrorSettings
          : url.endsWith('/mes-mirror/status') ? baseMirrorStatus
            : url.endsWith('/vendors') ? vendors : [],
    } as never))
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: baseSyncStatus } as never)
    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)

    await user.click(await screen.findByRole('tab', { name: 'IPMS 同步' }))
    const syncButton = await screen.findByRole('button', { name: /同步全部/ })
    expect(syncButton).toBeDisabled()
    expect(post).not.toHaveBeenCalled()
  })

  it('同步运行中定时轮询状态，切后台暂停、恢复刷新并在结束后停止轮询', async () => {
    vi.useFakeTimers()
    Object.defineProperty(document, 'hidden', { configurable: true, value: false })
    Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'visible' })
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings', 'outsource:fill', 'outsource:sync_view', 'outsource:sync', 'outsource:sync_all'])
    let syncStatusCalls = 0
    const get = vi.spyOn(http, 'get').mockImplementation((url: string) => {
      if (url === '/outsource/sync-status') {
        syncStatusCalls += 1
        if (syncStatusCalls === 1) return Promise.resolve({ data: { ...baseSyncStatus, running: true } } as never)
        if (syncStatusCalls === 2) return Promise.resolve({ data: { ...baseSyncStatus, running: true, lastProcessed: 5 } } as never)
        return Promise.resolve({ data: { ...baseSyncStatus, running: false, lastProcessed: 12, lastChanged: 3 } } as never)
      }
      if (url.endsWith('/mes-mirror/settings')) return Promise.resolve({ data: baseMirrorSettings } as never)
      if (url.endsWith('/mes-mirror/status')) return Promise.resolve({ data: baseMirrorStatus } as never)
      return Promise.resolve({ data: [] } as never)
    })

    render(<MemoryRouter><OutsourceSettingsPage /></MemoryRouter>)
    fireEvent.click(screen.getByRole('tab', { name: 'IPMS 同步' }))
    await act(async () => { await vi.advanceTimersByTimeAsync(10) })
    expect(syncStatusCalls).toBe(1)
    expect(screen.getByRole('button', { name: /同步全部/ })).toHaveClass('arco-btn-loading')

    await act(async () => { await vi.advanceTimersByTimeAsync(3000) })
    expect(syncStatusCalls).toBe(2)
    expect(get).toHaveBeenCalledWith('/outsource/sync-status', expect.objectContaining({ quietNetworkError: true }))

    Object.defineProperty(document, 'hidden', { configurable: true, value: true })
    Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'hidden' })
    fireEvent(document, new Event('visibilitychange'))
    await act(async () => { await vi.advanceTimersByTimeAsync(9000) })
    expect(syncStatusCalls).toBe(2)

    Object.defineProperty(document, 'hidden', { configurable: true, value: false })
    Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'visible' })
    fireEvent(document, new Event('visibilitychange'))
    await act(async () => { await vi.advanceTimersByTimeAsync(10) })
    expect(syncStatusCalls).toBe(3)
    expect(screen.getByText(/处理 12，变更 3/)).toBeInTheDocument()

    await act(async () => { await vi.advanceTimersByTimeAsync(9000) })
    expect(syncStatusCalls).toBe(3)
  })

  it('客户简称搜索关键字时将分页重置回第 1 页', async () => {
    const user = userEvent.setup()
    setInternalSession(['outsource:settings', 'outsource:recipient_settings', 'outsource:field_settings', 'outsource:ipms_settings'])
    const manyAliases = Array.from({ length: 105 }, (_, index) => ({
      id: index + 1,
      fullName: `测试客户全称${String(index + 1).padStart(2, '0')}`,
      shortName: `简${String(index + 1).padStart(2, '0')}`,
      manual: false,
      updatedAt: '2026-11-17T06:00:00.000Z',
    }))
    vi.spyOn(http, 'get').mockImplementation((url: string) => Promise.resolve({
      data: url.endsWith('/customers') ? manyAliases : [],
    } as never))

    const { container } = render(<MemoryRouter><OutsourceCustomersTab /></MemoryRouter>)
    expect(await screen.findByText('测试客户全称01')).toBeInTheDocument()
    expect(screen.queryByText('测试客户全称101')).not.toBeInTheDocument()

    const page2 = container.querySelector('.arco-pagination-item[aria-label="2"]') ?? within(container.querySelector('.arco-pagination') as HTMLElement).getByText('2')
    await user.click(page2)
    expect(await screen.findByText('测试客户全称101')).toBeInTheDocument()
    expect(screen.queryByText('测试客户全称01')).not.toBeInTheDocument()
    expect(container.querySelector('.arco-pagination-item-active')).toHaveTextContent('2')

    await user.type(screen.getByPlaceholderText('客户全称或简称'), '测试客户全称01')
    expect(await screen.findByText('测试客户全称01')).toBeInTheDocument()
    expect(container.querySelector('.arco-pagination-item-active')).toHaveTextContent('1')
  })
})
