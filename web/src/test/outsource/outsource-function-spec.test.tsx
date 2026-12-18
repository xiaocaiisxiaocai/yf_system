import { render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import * as downloads from '../../utils/saveBlob'
import http from '../../api/client'
import type { OutsourceFunctionSpecResponse, OutsourceItemResponse } from '../../api/generated/api-types'
import OutsourceListPage from '../../outsource/pages/OutsourceListPage'
import { useAuth } from '../../store/auth'

function item(id: number, functionSpec: string | null): OutsourceItemResponse {
  return {
    id, serialNo: id, workOrderNo: `工令${id}`, outsourceDate: '2026-12-15', vendorId: 2, vendorName: '厂商',
    customer: null, machineModel: null, supervisor: '区建锋', mechanicalOwner: '田野', electricalOwner: '黄玉兰',
    workOrderIssuedOn: null, bomOn: null, drawingReleasedOn: null, typeCode: 'OEMA', typeId: 5, typeLabel: 'OEMA',
    quantity: 1, originalDueDate: null, latestDueDate: null, remark: null, status: 'NORMAL', sendStatus: 'UNSENT',
    matchState: 'OK', closed: false, ipmsSyncedAt: '2026-12-15T00:00:00Z', updatedAt: '2026-12-15T00:00:00Z', electricalHandoff: false,
    handoffNotOpened: false, electricalHandoffAt: null, electricalHandoffSigner: null, changedFields: null, importedBy: null, importedAt: null,
    modifiedBy: null, modifiedAt: null, customerFullName: null, customValues: null, fileCount: 0, purgedFileCount: 0, functionSpec,
  }
}

const spec: OutsourceFunctionSpecResponse = {
  name: 'Test-2026-1', canPreview: true, canDownload: true,
  files: [
    { id: 0, name: 'Test-2026-1.pdf', kind: 'EXPORT', sizeBytes: null },
    { id: 41, name: '资料包.rar', kind: 'ATTACHMENT', sizeBytes: 2048 },
    { id: 42, name: '载具图.dwg', kind: 'ATTACHMENT', sizeBytes: 4096 },
    { id: 43, name: '技术协议.doc', kind: 'ATTACHMENT', sizeBytes: 8192 },
  ],
}

function renderList(items: OutsourceItemResponse[]) {
  useAuth.setState({
    token: 'token', user: { id: 7, employeeNo: 'buyer', realName: '采购', email: '', userType: 'INTERNAL', supplierId: null, isSystemAdmin: false },
    permissions: ['outsource:view', 'outsource:spec_view'], generation: 1, mustChangePassword: false, booted: true,
  })
  const fields = [{ key: 'workOrderNo', label: '工令', pinned: true }, { key: 'functionSpec', label: '功能规范书', pinned: false }]
    .map((field) => ({ ...field, category: 'FIXED', dataType: 'TEXT', options: [], vendorVisible: true, vendorEditable: false, canEdit: false }))
  return vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
    if (url === '/outsource/items/1/function-spec/files/41/archive') return { headers: {}, data: {
      version: 'a'.repeat(64), entries: [{ id: 1, path: 'A/板.pdf', directory: false, encrypted: false, sizeBytes: 50 }],
    } }
    if (url.endsWith('/download')) return { data: new Blob(['original']), headers: {} }
    if (url === '/oem/audit-logs') return { data: { list: [], total: 0 } }
    if (url === '/outsource/items/1/function-spec') return { data: spec }
        const data = url === '/outsource/items' ? { list: items, total: items.length, page: 1, pageSize: 20 }
      : url === '/outsource/fields' ? { fields } : url === '/outsource/sync-status' ? null : []
    return { data }
  })
}

describe('外发工令功能规范书', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    useAuth.setState({ token: null, user: null, permissions: [] })
  })

  it('shows the name, lists the export and attachments for preview only, never for download', async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    const get = renderList([item(1, 'Test-2026-1'), item(2, null)])
    render(<MemoryRouter><OutsourceListPage /></MemoryRouter>)

    const trigger = await screen.findByRole('button', { name: '功能规范书：Test-2026-1' })
    expect(get).not.toHaveBeenCalledWith('/outsource/items/1/function-spec', expect.anything())
    await user.click(trigger)
    const exported = (await screen.findByText('Test-2026-1.pdf')).closest('li')!
    const rows = within(exported.closest('ul')!).getAllByRole('listitem')
    expect(rows[0]).toHaveTextContent('Test-2026-1.pdf')
    expect(rows[0]).toHaveTextContent('规范书')
    expect(within(rows[0]).getByRole('button', { name: '预览 Test-2026-1.pdf' })).toBeEnabled()
    expect(within(rows[1]).getByRole('button', { name: '预览 资料包.rar' })).toBeEnabled()
    // The server converts drawings to DXF and legacy Word to DOCX, so both preview in the page.
    expect(within(rows[2]).getByRole('button', { name: '预览 载具图.dwg' })).toBeEnabled()
    expect(within(rows[3]).getByRole('button', { name: '预览 技术协议.doc' })).toBeEnabled()

    expect(screen.queryByRole('button', { name: /^下载/ })).toBeNull()
    expect(screen.queryByRole('button', { name: /批量下载/ })).toBeNull()
    expect(screen.queryByText('访问记录')).toBeNull()
  })

  it('同一工令可勾选正文与附件并下载一个 ZIP', async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    const archive = new Blob(['zip'], { type: 'application/zip' })
    const save = vi.spyOn(downloads, 'saveBlob').mockImplementation(() => undefined)
    const post = vi.spyOn(http, 'post').mockResolvedValue({
      data: archive, headers: { 'content-disposition': "attachment; filename*=UTF-8''spec%20files.zip" },
    })
    renderList([item(1, 'Test-2026-1')])
    useAuth.setState({ permissions: ['outsource:view', 'outsource:spec_download'] })
    render(<MemoryRouter><OutsourceListPage /></MemoryRouter>)
    await user.click(await screen.findByRole('button', { name: '功能规范书：Test-2026-1' }))
    expect(await screen.findByRole('button', { name: '批量下载' })).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: '全选文件' }))
    expect(screen.getByRole('button', { name: '批量下载（4）' })).toBeEnabled()
    await user.click(screen.getByRole('checkbox', { name: '选择 资料包.rar' }))
    await user.click(screen.getByRole('checkbox', { name: '选择 技术协议.doc' }))
    await user.click(screen.getByRole('button', { name: '批量下载（2）' }))
    expect(post).toHaveBeenCalledWith('/outsource/items/1/function-spec/batch-download', { fileIds: [0, 42] },
      expect.objectContaining({ responseType: 'blob', timeout: 0 }))
    expect(save).toHaveBeenCalledWith(archive, 'spec files.zip')
  })

  it('通用审计不再有规范书记录权限，下载权限可下载原件', async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    const save = vi.spyOn(downloads, 'saveBlob').mockImplementation(() => undefined)
    const get = renderList([item(1, 'Test-2026-1')])
    useAuth.setState({ permissions: ['outsource:view', 'oem:audit_view', 'outsource:spec_download'] })
    render(<MemoryRouter><OutsourceListPage /></MemoryRouter>)
    await user.click(await screen.findByRole('button', { name: '功能规范书：Test-2026-1' }))
    await user.click(await screen.findByRole('button', { name: '下载 载具图.dwg' }))
    expect(get).toHaveBeenCalledWith('/outsource/items/1/function-spec/files/42/download', expect.objectContaining({ responseType: 'blob' }))
    expect(save).toHaveBeenCalledWith(expect.any(Blob), '载具图.dwg')
    expect(screen.queryByRole('button', { name: '预览 载具图.dwg' })).toBeNull()
    expect(screen.queryByText('访问记录')).toBeNull()
  })

  it('仅授权下载日志可查看记录，但不能下载或查询阅读记录', async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    const get = renderList([item(1, 'Test-2026-1')])
    useAuth.setState({ permissions: ['outsource:view', 'outsource:spec_view', 'outsource:spec_download_log'] })
    render(<MemoryRouter><OutsourceListPage /></MemoryRouter>)
    await user.click(await screen.findByRole('button', { name: '功能规范书：Test-2026-1' }))
    const row = (await screen.findByText('Test-2026-1.pdf')).closest('li')!
    expect(within(row).queryByText('下载')).toBeNull()
    await user.click(within(row).getByText('访问记录'))
    expect(await screen.findByText('暂无下载记录')).toBeInTheDocument()
    expect(screen.queryByText('阅读记录')).toBeNull()
    expect(get).toHaveBeenCalledWith('/oem/audit-logs', expect.objectContaining({
      params: expect.objectContaining({ action: 'OEM_SPEC_DOWNLOAD', itemId: 1, fileId: 0 }),
    }))
  })

  it('标题显示工令号，打开并关闭压缩包目录后列表仍在，才知道刚才看的是哪个', async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    renderList([item(1, 'Test-2026-1')])
    render(<MemoryRouter><OutsourceListPage /></MemoryRouter>)

    await user.click(await screen.findByRole('button', { name: '功能规范书：Test-2026-1' }))
    expect(await screen.findByText('功能规范书 · 工令 工令1')).toBeInTheDocument()
    await user.click(await screen.findByRole('button', { name: '预览 资料包.rar' }))
    expect(await screen.findByText(/压缩包目录/)).toBeInTheDocument()
    await user.keyboard('{Escape}')
    await vi.waitFor(() => expect(screen.queryByText(/压缩包目录/)).toBeNull())
    expect(screen.getByText('功能规范书 · 工令 工令1')).toBeVisible()
    expect(screen.getByRole('button', { name: '预览 资料包.rar' })).toBeVisible()
  })

  it('包内文件访问记录按工令、压缩包版本及成员编号查询', async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    const get = renderList([item(1, 'Test-2026-1')])
    useAuth.setState({ permissions: ['outsource:view', 'outsource:spec_view', 'outsource:spec_read_log', 'outsource:spec_download_log'] })
    render(<MemoryRouter><OutsourceListPage /></MemoryRouter>)
    await user.click(await screen.findByRole('button', { name: '功能规范书：Test-2026-1' }))
    await user.click(await screen.findByRole('button', { name: '预览 资料包.rar' }))
    const row = (await screen.findByText('板.pdf')).closest('tr')!
    await user.click(within(row).getByText('访问记录'))
    expect(await screen.findByText('暂无阅读记录')).toBeInTheDocument()
    expect(get).toHaveBeenCalledWith('/oem/audit-logs', expect.objectContaining({
      params: expect.objectContaining({ action: 'OEM_SPEC', itemId: 1, fileId: 41, archiveVersion: 'a'.repeat(64), entryId: 1 }),
    }))
    await user.click(screen.getByText('下载记录'))
    expect(await screen.findByText('暂无下载记录')).toBeInTheDocument()
    expect(get).toHaveBeenCalledWith('/oem/audit-logs', expect.objectContaining({
      params: expect.objectContaining({ action: 'OEM_SPEC_DOWNLOAD', itemId: 1, fileId: 41, archiveVersion: 'a'.repeat(64), entryId: 1 }),
    }))
  })

  it('有阅读日志权限才能按当前工令和文件查看访问记录，正文编号 0 也要传递', async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    const get = renderList([item(1, 'Test-2026-1')])
    useAuth.setState({ permissions: ['outsource:view', 'outsource:spec_view', 'outsource:spec_read_log'] })
    render(<MemoryRouter><OutsourceListPage /></MemoryRouter>)
    await user.click(await screen.findByRole('button', { name: '功能规范书：Test-2026-1' }))
    const row = (await screen.findByText('Test-2026-1.pdf')).closest('li')!
    await user.click(within(row).getByText('访问记录'))
    expect(await screen.findByText('暂无阅读记录')).toBeInTheDocument()
    expect(get).toHaveBeenCalledWith('/oem/audit-logs', expect.objectContaining({
      params: expect.objectContaining({ action: 'OEM_SPEC', itemId: 1, fileId: 0 }),
    }))
  })
})
