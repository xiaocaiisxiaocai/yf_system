import { render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createAppQueryClient } from '../../api/queryClient'
import type { OemApi } from '../../oem/api/OemApi'
import type { TransferDetail, TransferFile, TransferSummary } from '../../oem/api/types'
import { OemProvider } from '../../oem/OemContext'
import TransferListPage from '../../oem/pages/TransferListPage'

vi.mock('../../oem/components/OemFilePreview', () => ({
  default: ({ file }: { file: TransferFile | null }) => file ? <div role="region" aria-label="文件预览">{file.originalName}</div> : null,
}))

// previewableCount 默认等于可下载数（夹具里的文件默认都是可预览格式）；不可预览的行显式传 0。
function summary(id: number, title: string, downloadableCount: number, previewableCount = downloadableCount): TransferSummary {
  return {
    id, direction: 'INTERNAL_TO_OEM', companyId: 9, companyName: '公司', title,
    sender: { realm: 'internal', id: 7, employeeNo: '', realName: '发送人' }, signerName: null, recipientNames: [],
    lifecycleStatus: 'RELEASED', approvalStatus: 'APPROVED', approvalBlockedReason: null, validationSummary: 'VALID',
    fileCount: 2, totalBytes: 2048, availableCount: 2, purgePendingCount: 0, purgedCount: 0, missingCount: 0,
    downloadableCount, previewableCount, createdAt: '2026-11-10T00:00:00Z', sentAt: '2026-11-10T00:01:00Z', releasedAt: '2026-11-10T00:02:00Z', purgeDueAt: null, version: 2,
  }
}

function file(id: number, originalName: string, downloadable = true): TransferFile {
  return {
    id, originalName, ext: originalName.split('.').pop()!, sizeBytes: 1024, sha256: 'a'.repeat(64),
    validationStatus: 'VALID', payloadStatus: 'AVAILABLE', validationAttempts: 0, validationMessage: null,
    createdAt: '2026-11-10T00:00:00Z', firstRecipientDownloadAt: null, purgeDueAt: null, purgedAt: null,
    downloadable, previewable: downloadable && !originalName.endsWith('.step'),
  } as TransferFile
}

function detail(row: TransferSummary, files: TransferFile[]) {
  return { summary: row, files } as unknown as TransferDetail
}

function LocationProbe() {
  return <span data-testid="location">{useLocation().pathname}</span>
}

function renderList(rows: TransferSummary[], details: Record<number, TransferDetail>) {
  const startDownload = vi.fn((id: number) => Promise.resolve({
    url: `/api/v1/oem/files/${id}/download`, downloadSessionId: 's', expiresAt: '', purpose: 'DOWNLOAD',
  }))
  const api = {
    listTransfers: vi.fn().mockResolvedValue({ list: rows, total: rows.length, page: 1, pageSize: 20 }),
    transfer: vi.fn((id: number) => Promise.resolve(details[id])),
    startDownload,
  } as unknown as OemApi
  render(
    <QueryClientProvider client={createAppQueryClient()}>
      <MemoryRouter initialEntries={['/oem-portal/transfers']}>
        <OemProvider value={{ api, realm: 'oem', base: '/oem-portal', permissions: new Set(), userId: 3, queryScope: ['list-download'] }}>
          <Routes>
            <Route path="/oem-portal/transfers" element={<><TransferListPage /><LocationProbe /></>} />
            <Route path="/oem-portal/transfers/:id" element={<LocationProbe />} />
          </Routes>
        </OemProvider>
      </MemoryRouter>
    </QueryClientProvider>,
  )
  return { api, startDownload }
}

const frames = () => Array.from(document.querySelectorAll<HTMLIFrameElement>('iframe.native-download-frame'))

describe('ODM/OEMA 传递单列表直接下载', () => {
  afterEach(() => {
    for (const frame of frames()) frame.remove()
  })

  it('不可下载的行下载按钮置灰；单个文件直接下载且不进入详情', async () => {
    const user = userEvent.setup()
    const single = summary(41, '测试文件.xlsx', 1)
    const locked = summary(42, '未发布.xlsx', 0)
    const { api, startDownload } = renderList([single, locked], { 41: detail(single, [file(301, '测试文件.xlsx'), file(302, '已清理.xlsx', false)]) })

    const button = await screen.findByRole('button', { name: '下载 测试文件.xlsx' })
    expect(screen.getByRole('button', { name: '下载 未发布.xlsx' })).toBeDisabled()
    expect(screen.getByRole('columnheader', { name: /操作/ })).toBeVisible()

    await user.click(button)

    await vi.waitFor(() => expect(frames()).toHaveLength(1))
    expect(api.transfer).toHaveBeenCalledWith(41)
    expect(startDownload).toHaveBeenCalledExactlyOnceWith(301)
    expect(new URL(frames()[0].src).pathname).toBe('/api/v1/oem/files/301/download')
    expect(screen.getByTestId('location')).toHaveTextContent('/oem-portal/transfers')
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('最后一列有预览：单个可预览文件直接打开预览，不进入详情', async () => {
    const user = userEvent.setup()
    const row = summary(45, '图纸.pdf', 1)
    const { startDownload } = renderList([row], { 45: detail(row, [file(331, '图纸.pdf')]) })

    await user.click(await screen.findByRole('button', { name: '预览 图纸.pdf' }))

    expect(await screen.findByRole('region', { name: '文件预览' })).toHaveTextContent('图纸.pdf')
    expect(startDownload).not.toHaveBeenCalled()
    expect(screen.getByTestId('location')).toHaveTextContent('/oem-portal/transfers')
  })

  it('不支持在线预览的格式预览按钮置灰，只能下载', async () => {
    const row = summary(46, '底座.step', 1, 0)
    renderList([row], { 46: detail(row, [file(341, '底座.step')]) })

    expect(await screen.findByRole('button', { name: '下载 底座.step' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '预览 底座.step' })).toBeDisabled()
  })

  it('仅可预览时仍能打开多文件选择器，不提供单个或批量下载', async () => {
    const user = userEvent.setup()
    const row = summary(49, '只读图纸', 0, 2)
    const { startDownload } = renderList([row], { 49: detail(row, [
      { ...file(401, '一.pdf'), downloadable: false }, { ...file(402, '二.pdf'), downloadable: false },
    ]) })
    expect(await screen.findByRole('button', { name: '下载 只读图纸' })).toBeDisabled()
    expect(within(screen.getByRole('link', { name: '只读图纸' }).closest('tr')!).getByRole('checkbox')).toBeDisabled()
    await user.click(screen.getByRole('button', { name: '预览 只读图纸' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).queryByRole('button', { name: /下载/ })).not.toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: '预览 一.pdf' }))
    expect(await screen.findByRole('region', { name: '文件预览' })).toHaveTextContent('一.pdf')
    expect(startDownload).not.toHaveBeenCalled()
  })

  it('点击下载后若最新详情仅可预览，不再发起下载', async () => {
    const user = userEvent.setup()
    const row = summary(50, '状态变化', 1, 1)
    const { startDownload } = renderList([row], { 50: detail(row, [
      { ...file(405, '一.pdf'), downloadable: false },
    ]) })
    await user.click(await screen.findByRole('button', { name: '下载 状态变化' }))
    expect(await screen.findByText('文件已不可下载')).toBeVisible()
    expect(startDownload).not.toHaveBeenCalled()
  })

  it('多个文件时弹窗逐个预览或下载', async () => {
    const user = userEvent.setup()
    const multi = summary(47, '图纸 等2个文件', 2)
    renderList([multi], { 47: detail(multi, [file(351, '底座.step'), file(352, '控制柜.pdf')]) })

    await user.click(await screen.findByRole('button', { name: '预览 图纸 等2个文件' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).queryByRole('button', { name: '预览 底座.step' })).not.toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: '预览 控制柜.pdf' }))
    expect(await screen.findByRole('region', { name: '文件预览' })).toHaveTextContent('控制柜.pdf')
  })

  it('多个文件时列出可下载文件，逐个发起下载', async () => {
    const user = userEvent.setup()
    const multi = summary(43, '图纸 等2个文件', 2)
    const { startDownload } = renderList([multi], { 43: detail(multi, [file(311, '底座.step'), file(312, '控制柜.pdf')]) })

    await user.click(await screen.findByRole('button', { name: '下载 图纸 等2个文件' }))

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('底座.step')).toBeVisible()
    expect(within(dialog).getByText('控制柜.pdf')).toBeVisible()
    expect(startDownload).not.toHaveBeenCalled()
    const buttons = within(dialog).getAllByRole('button', { name: /下载/ })
    await user.click(buttons[1])
    await vi.waitFor(() => expect(startDownload).toHaveBeenCalledExactlyOnceWith(312))
    expect(screen.getByTestId('location')).toHaveTextContent('/oem-portal/transfers')
  })

  it('列表数量过期时提示不可下载并刷新列表', async () => {
    const user = userEvent.setup()
    const stale = summary(44, '已过期.xlsx', 1)
    const { api, startDownload } = renderList([stale], { 44: detail(stale, [file(321, '已过期.xlsx', false)]) })

    await user.click(await screen.findByRole('button', { name: '下载 已过期.xlsx' }))

    expect(await screen.findByText('文件已不可下载')).toBeInTheDocument()
    expect(startDownload).not.toHaveBeenCalled()
    await vi.waitFor(() => expect(api.listTransfers).toHaveBeenCalledTimes(2))
  })

  it('勾选多行后批量下载所选传递单的全部可下载文件，且勾选不进入详情', async () => {
    const user = userEvent.setup()
    const first = summary(51, '甲.zip', 1)
    const second = summary(52, '乙.zip', 2)
    const { startDownload } = renderList([first, second], {
      51: detail(first, [file(401, '甲.zip')]),
      52: detail(second, [file(402, '乙1.zip'), file(403, '乙2.zip'), file(404, '已清理.zip', false)]),
    })
    const batch = await screen.findByRole('button', { name: /批量下载/ })
    expect(batch).toBeDisabled()
    await screen.findByRole('link', { name: '乙.zip' })
    for (const name of ['甲.zip', '乙.zip']) await user.click(within(screen.getByRole('link', { name }).closest('tr')!).getByRole('checkbox'))
    expect(screen.getByTestId('location')).toHaveTextContent('/oem-portal/transfers')
    expect(screen.getByTestId('location')).not.toHaveTextContent('/transfers/')
    await user.click(await screen.findByRole('button', { name: /批量下载（2）/ }))
    await vi.waitFor(() => expect(startDownload.mock.calls.map((call) => call[0])).toEqual([401, 402, 403]), { timeout: 5000 })
  })
  it('切换到历史视图后清空勾选，批量下载不会带上上一个视图的行；无可下载文件的行不能勾选', async () => {
    const user = userEvent.setup()
    const first = summary(61, '丙.zip', 1)
    const locked = summary(62, '锁定.zip', 0)
    renderList([first, locked], { 61: detail(first, [file(501, '丙.zip')]) })
    await screen.findByRole('link', { name: '丙.zip' })
    expect(within(screen.getByRole('link', { name: '锁定.zip' }).closest('tr')!).getByRole('checkbox')).toBeDisabled()
    // 灰掉的勾选框说明原因。
    await user.hover(within(screen.getByRole('link', { name: '锁定.zip' }).closest('tr')!).getByRole('checkbox').closest('.oem-select-disabled')!)
    expect(await screen.findByText('当前没有可下载的文件，不能批量下载')).toBeInTheDocument()
    await user.click(within(screen.getByRole('link', { name: '丙.zip' }).closest('tr')!).getByRole('checkbox'))
    expect(await screen.findByRole('button', { name: /批量下载（1）/ })).toBeEnabled()
    await user.click(screen.getByRole('tab', { name: '历史（已删除）' }))
    expect(await screen.findByRole('button', { name: /^批量下载$/ })).toBeDisabled()
  })

  it('点击预览加载中时自身不置灰且其他行置灰，禁用按钮由 Tooltip 直接包裹不套额外 span', async () => {
    const user = userEvent.setup()
    const first = summary(71, '甲图纸.pdf', 1, 1)
    const second = summary(72, '乙图纸.pdf', 1, 1)
    const unpreviewable = summary(73, '模型.step', 1, 0)
    let resolveDetail!: (value: TransferDetail) => void
    const pendingDetail = new Promise<TransferDetail>((resolve) => { resolveDetail = resolve })
    const api = {
      listTransfers: vi.fn().mockResolvedValue({ list: [first, second, unpreviewable], total: 3, page: 1, pageSize: 20 }),
      transfer: vi.fn().mockReturnValue(pendingDetail),
      startDownload: vi.fn(),
    } as unknown as OemApi

    render(
      <QueryClientProvider client={createAppQueryClient()}>
        <MemoryRouter initialEntries={['/oem-portal/transfers']}>
          <OemProvider value={{ api, realm: 'oem', base: '/oem-portal', permissions: new Set(), userId: 3, queryScope: ['list-preview-busy'] }}>
            <Routes>
              <Route path="/oem-portal/transfers" element={<TransferListPage />} />
            </Routes>
          </OemProvider>
        </MemoryRouter>
      </QueryClientProvider>,
    )

    const firstPreview = await screen.findByRole('button', { name: '预览 甲图纸.pdf' })
    const disabledPreview = screen.getByRole('button', { name: '预览 模型.step' })

    // 禁用按钮直接由 Arco Trigger 包裹（cursor: not-allowed + 按钮 pointer-events: none），无手动 inline-flex span。
    expect(disabledPreview).toBeDisabled()
    expect(disabledPreview.style.pointerEvents).toBe('none')
    expect(disabledPreview.parentElement?.style.cursor).toBe('not-allowed')
    expect(disabledPreview.closest('span[style*="inline-flex"]')).toBeNull()

    await user.click(firstPreview)
    expect(screen.getByRole('button', { name: '预览 甲图纸.pdf' })).toBeEnabled()
    expect(screen.getByRole('button', { name: '预览 甲图纸.pdf' })).toHaveClass('arco-btn-loading')
    expect(screen.getByRole('button', { name: '预览 乙图纸.pdf' })).toBeDisabled()
    expect(screen.getByRole('button', { name: '下载 乙图纸.pdf' })).toBeDisabled()

    resolveDetail(detail(first, [file(701, '甲图纸.pdf')]))
    expect(await screen.findByRole('region', { name: '文件预览' })).toHaveTextContent('甲图纸.pdf')
    expect(screen.getByRole('button', { name: '预览 乙图纸.pdf' })).toBeEnabled()
    expect(screen.getByRole('button', { name: '下载 乙图纸.pdf' })).toBeEnabled()
  })
})
