import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const hashMocks = vi.hoisted(() => ({ fileMd5: vi.fn() }))
vi.mock('../../api/file-hash', () => ({
  fileMd5: hashMocks.fileMd5,
  createChunkHasher: () => ({ sha256: async () => 'a'.repeat(64), dispose: () => undefined }),
}))

import { createAppQueryClient } from '../../api/queryClient'
import { fmtTime } from '../../api/types'
import type { OemApi } from '../../oem/api/OemApi'
import type { Realm, TransferDetail } from '../../oem/api/types'
import { OemProvider } from '../../oem/OemContext'
import TransferListPage from '../../oem/pages/TransferListPage'

const workOrder = { id: 109, workOrderNo: 'WO-109', customer: '客户甲', vendorName: '甲厂', disabledReason: null }

function detail(id: number, lifecycleStatus: TransferDetail['summary']['lifecycleStatus'] = 'DRAFT', version = 1): TransferDetail {
  return {
    summary: {
      id,
      direction: 'INTERNAL_TO_OEM',
      companyId: 9,
      companyName: '甲厂',
      title: '图纸.zip',
      sender: { realm: 'internal', id: 7, employeeNo: 'A0007', realName: '发送人' }, signerName: null, recipientNames: [],
      lifecycleStatus,
      approvalStatus: lifecycleStatus === 'DRAFT' ? null : 'PENDING',
      approvalBlockedReason: null,
      validationSummary: 'PENDING',
      fileCount: lifecycleStatus === 'DRAFT' ? 2 : 2,
      totalBytes: 6,
      availableCount: 0,
      purgePendingCount: 0,
      purgedCount: 0,
      missingCount: 0,
      downloadableCount: 0,
      previewableCount: 0,
      createdAt: '2026-10-05T00:00:00Z',
      sentAt: lifecycleStatus === 'DRAFT' ? null : '2026-10-05T00:01:00Z',
      releasedAt: null,
      purgeDueAt: null,
      version,
    },
    description: null,
    retention: { templateId: 1, templateName: '默认', mode: 'KEEP', releaseTtlMinutes: null, receiptGraceMinutes: null, summary: '永久保留' },
    manifestSha256: null,
    expiresAt: null,
    closedReason: null,
    closedAt: null,
    capabilities: { canEdit: lifecycleStatus === 'DRAFT', canSend: lifecycleStatus === 'DRAFT', canDelete: lifecycleStatus === 'DRAFT', canReadContent: true, canWithdraw: false, contentPurpose: 'SENDER' },
    files: [],
    approval: null,
  }
}

function createApi(overrides: Partial<OemApi> = {}): OemApi {
  return {
    departments: vi.fn().mockResolvedValue([]),
    transferRecipientChoices: vi.fn().mockResolvedValue([]),
    listTransfers: vi.fn().mockResolvedValue({ list: [], total: 0, page: 1, pageSize: 20 }),
    companyOptions: vi.fn().mockResolvedValue([{ id: 9, name: '甲厂', canReceive: true, unavailableReason: null }]),
    sendableItems: vi.fn().mockResolvedValue([workOrder]),
    sendOptions: vi.fn().mockResolvedValue({ allowSendWithoutWorkOrder: true }),
    createTransfer: vi.fn().mockResolvedValue(detail(41)),
    initUpload: vi.fn().mockImplementation((_id: number, body: { fileName: string }) => Promise.resolve({
      sessionId: body.fileName,
      chunkSize: 16,
      totalChunks: 1,
      uploadedChunks: [],
    })),
    putChunk: vi.fn().mockResolvedValue(undefined),
    merge: vi.fn().mockResolvedValue({}),
    abortUpload: vi.fn().mockResolvedValue(undefined),
    transfer: vi.fn().mockResolvedValue(detail(41, 'DRAFT', 4)),
    send: vi.fn().mockResolvedValue(detail(41, 'SEALED', 5)),
    ...overrides,
  } as unknown as OemApi
}

function LocationProbe() {
  return <output aria-label="当前路径">{useLocation().pathname}</output>
}

function renderList(api: OemApi, realm: Realm = 'internal', search = '') {
  const base = realm === 'internal' ? '/oem' : '/oem-portal'
  return render(
    <QueryClientProvider client={createAppQueryClient()}>
      <MemoryRouter initialEntries={[`${base}/transfers${search}`]}>
        <OemProvider value={{
          api,
          realm,
          base,
          permissions: realm === 'internal' ? new Set(['oem:transfer_create']) : new Set(),
          userId: realm === 'internal' ? 7 : 31,
          queryScope: [realm, 1],
        }}>
          <Routes>
            <Route path={`${base}/transfers`} element={<><TransferListPage /><LocationProbe /></>} />
            <Route path={`${base}/transfers/:id`} element={<LocationProbe />} />
          </Routes>
        </OemProvider>
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

async function openSendDialog(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('button', { name: '发送文件' }))
  return screen.findByRole('dialog')
}

async function enterWorkOrder(dialog: HTMLElement, user: ReturnType<typeof userEvent.setup>, realm: Realm = 'internal') {
  await user.type(within(dialog).getByRole('textbox', { name: '工令' }), workOrder.workOrderNo)
  await within(dialog).findByText(realm === 'internal' ? '发送给：甲厂 · 客户甲' : '客户：客户甲')
}

async function openInternalDialog(user: ReturnType<typeof userEvent.setup>) {
  const dialog = await openSendDialog(user)
  await enterWorkOrder(dialog, user)
  return dialog
}

async function choose(dialog: HTMLElement, user: ReturnType<typeof userEvent.setup>, ...names: string[]) {
  const files = names.map((name) => new File(['abc'], name, { type: 'application/octet-stream' }))
  await user.upload(within(dialog).getByLabelText('选择文件'), files)
  await waitFor(() => expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeEnabled())
}

async function openSenderFilter(_user?: unknown) {
  const header = screen.getAllByRole('columnheader').find((cell) => cell.textContent?.includes('发送人') && cell.querySelector('.arco-table-filters'))!
  fireEvent.click(header.querySelector('.arco-table-filters')!)
  return await screen.findByRole('textbox', { name: '筛选发送人' })
}

describe('ODM/OEMA 一键发送文件', () => {
  beforeEach(() => {
    hashMocks.fileMd5.mockResolvedValue('md5')
  })

  it('internal send dialog has no vendor select and requires entering a work order', async () => {
    const user = userEvent.setup()
    const api = createApi()
    renderList(api)

    const dialog = await openSendDialog(user)
    expect(within(dialog).queryByText('目标 ODM/OEMA 厂商')).not.toBeInTheDocument()
    expect(within(dialog).getByRole('textbox', { name: '工令' })).toHaveAttribute('placeholder', '输入工令号，多个用逗号分隔')
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '图纸.pdf'))
    const submit = within(dialog).getByRole('button', { name: '提交审批' })
    expect(submit).toBeDisabled()
    fireEvent.submit(dialog.querySelector('form')!)
    expect(await within(dialog).findByText('请输入工令号')).toBeVisible()
    expect(api.createTransfer).not.toHaveBeenCalled()

    await enterWorkOrder(dialog, user)
    expect(submit).toBeEnabled()
  })

  it('typing an exact work order number selects it and shows the vendor', async () => {
    const user = userEvent.setup()
    const api = createApi({
      sendableItems: vi.fn().mockResolvedValue([
        { ...workOrder, id: 110, workOrderNo: 'P-WO-109', customer: '客户乙', vendorName: '乙厂' },
        workOrder,
      ]),
    })
    renderList(api)
    const dialog = await openSendDialog(user)
    expect(api.sendableItems).not.toHaveBeenCalled()
    await user.type(within(dialog).getByRole('textbox', { name: '工令' }), ' wo-109 ')
    expect(api.sendableItems).not.toHaveBeenCalled()
    expect(await within(dialog).findByText('发送给：甲厂 · 客户甲')).toBeVisible()
    expect(api.sendableItems).toHaveBeenCalledTimes(1)
    expect(api.sendableItems).toHaveBeenCalledWith('wo-109', expect.any(AbortSignal))
    expect(within(dialog).queryByRole('button', { name: 'P-WO-109' })).not.toBeInTheDocument()
  })

  it('unknown work order shows the not-found hint and keeps submit disabled', async () => {
    const user = userEvent.setup()
    const api = createApi({ sendableItems: vi.fn().mockResolvedValue([]) })
    renderList(api)
    const dialog = await openSendDialog(user)
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '图纸.pdf'))
    await user.type(within(dialog).getByRole('textbox', { name: '工令' }), 'NO-SUCH-WO')
    expect(await within(dialog).findByText(/外发工令里没有这个工令，或该工令已完成/)).toBeVisible()
    expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeDisabled()
    expect(api.createTransfer).not.toHaveBeenCalled()
  })

  it('工令搜不到时回退为选择厂商发送：选了厂商才能提交，并按厂商创建传递单', async () => {
    const user = userEvent.setup()
    const api = createApi({ sendableItems: vi.fn().mockResolvedValue([]) })
    renderList(api)
    const dialog = await openSendDialog(user)
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '图纸.pdf'))
    await user.type(within(dialog).getByRole('textbox', { name: '工令' }), 'NO-SUCH-WO')
    await user.click(await within(dialog).findByRole('button', { name: '改为选择厂商发送' }))
    const submit = within(dialog).getByRole('button', { name: '提交审批' })
    expect(submit).toBeDisabled()

    await user.click((await within(dialog).findAllByText('选择厂商'))[0])
    fireEvent.click((await screen.findAllByText('甲厂')).at(-1)!)
    await waitFor(() => expect(submit).toBeEnabled())
    await user.click(submit)

    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers/41'))
    expect(api.createTransfer).toHaveBeenCalledWith({ oemCompanyId: 9 })
    expect(api.send).toHaveBeenCalledWith(41, 4)
  })

  it('过渡期开关关闭后工令搜不到也没有回退按钮，不能不选工令发送', async () => {
    const user = userEvent.setup()
    const api = createApi({
      sendableItems: vi.fn().mockResolvedValue([]),
      sendOptions: vi.fn().mockResolvedValue({ allowSendWithoutWorkOrder: false }),
    })
    renderList(api)
    const dialog = await openSendDialog(user)
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '图纸.pdf'))
    await user.type(within(dialog).getByRole('textbox', { name: '工令' }), 'NO-SUCH-WO')
    expect(await within(dialog).findByText(/外发工令里没有这个工令/)).toBeVisible()
    await waitFor(() => expect(api.sendOptions).toHaveBeenCalled())
    expect(within(dialog).queryByRole('button', { name: '改为选择厂商发送' })).not.toBeInTheDocument()
    expect(within(dialog).queryByText('选择厂商')).not.toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeDisabled()
  })

  it('改了工令号就退出回退模式，需要重新点按钮', async () => {
    const user = userEvent.setup()
    const api = createApi({ sendableItems: vi.fn().mockResolvedValue([]) })
    renderList(api)
    const dialog = await openSendDialog(user)
    const input = within(dialog).getByRole('textbox', { name: '工令' })
    await user.type(input, 'NO-SUCH-WO')
    await user.click(await within(dialog).findByRole('button', { name: '改为选择厂商发送' }))
    expect((await within(dialog).findAllByText('选择厂商')).length).toBeGreaterThan(0)
    await user.type(input, '1')
    await within(dialog).findByRole('button', { name: '改为选择厂商发送' })
    expect(within(dialog).queryByText('选择厂商')).not.toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: '改为选择厂商发送' }))
    await user.click(await within(dialog).findByRole('button', { name: '返回选择工令' }))
    expect(within(dialog).queryByText('选择厂商')).not.toBeInTheDocument()
  })

  it('找到工令时不出现厂商选择，仍按工令创建', async () => {
    const user = userEvent.setup()
    const api = createApi()
    renderList(api)
    const dialog = await openInternalDialog(user)
    expect(within(dialog).queryByText('目标 ODM/OEMA 厂商')).not.toBeInTheDocument()
    expect(within(dialog).queryByText('选择厂商')).not.toBeInTheDocument()
  })

  it('厂商门户工令搜不到时直接发给本公司，不带工令也不选厂商', async () => {
    const user = userEvent.setup()
    const api = createApi({
      sendableItems: vi.fn().mockResolvedValue([]),
      transferRecipientChoices: vi.fn().mockResolvedValue([{ userId: 51, realName: '王五' }]),
    } as Partial<OemApi>)
    renderList(api, 'oem')
    await user.click(await screen.findByRole('button', { name: '发送文件' }))
    const dialog = await screen.findByRole('dialog')
    await within(dialog).findByText('通知公司人员')
    await user.type(within(dialog).getByRole('textbox', { name: '工令' }), 'NO-SUCH-WO')
    await user.click(await within(dialog).findByRole('button', { name: '不选工令，直接发送' }))
    expect(await within(dialog).findByText(/将直接发送给公司/)).toBeVisible()
    expect(within(dialog).queryByText('目标 ODM/OEMA 厂商')).not.toBeInTheDocument()
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '回传.pdf'))
    await user.click(within(dialog).getByRole('combobox', { name: '通知公司人员' }))
    fireEvent.click((await screen.findAllByText('王五')).at(-1)!)
    await user.type(within(dialog).getByLabelText('签名'), '张三')
    await user.click(within(dialog).getByRole('button', { name: '发送文件' }))
    await waitFor(() => expect(api.send).toHaveBeenCalledWith(41, 4, [51], '张三'))
    expect(api.createTransfer).toHaveBeenCalledWith({})
    expect(api.companyOptions).not.toHaveBeenCalled()
  })

  it('同一厂商的多个工令合并为一张传递单，文件只上传一次', async () => {
    const user = userEvent.setup()
    const api = createApi({
      sendableItems: vi.fn().mockImplementation((no: string) => Promise.resolve([{ ...workOrder, id: no === 'WO-1' ? 1 : 2, workOrderNo: no }])),
      transfer: vi.fn().mockResolvedValue(detail(41, 'DRAFT', 4)),
    })
    renderList(api)
    const dialog = await openSendDialog(user)
    await user.type(within(dialog).getByRole('textbox', { name: '工令' }), 'WO-1，WO-2')
    await within(dialog).findByText(/共 2 个工令，将合并为一张传递单发送给 甲厂/)
    await choose(dialog, user, '图纸.pdf')

    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))

    await waitFor(() => expect(api.send).toHaveBeenCalledOnce())
    expect(api.createTransfer).toHaveBeenCalledExactlyOnceWith({ outsourceItemIds: [1, 2] })
    expect(api.initUpload).toHaveBeenCalledOnce()
    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers/41'))
  })

  it('不同厂商的工令按厂商分 Tab，每家各上传并各生成一张传递单', async () => {
    const user = userEvent.setup()
    const api = createApi({
      sendableItems: vi.fn().mockImplementation((no: string) => Promise.resolve([
        { ...workOrder, id: no === 'WO-1' ? 1 : 2, workOrderNo: no, vendorName: no === 'WO-1' ? '甲厂' : '乙厂' }])),
      createTransfer: vi.fn().mockResolvedValueOnce(detail(41)).mockResolvedValueOnce(detail(42)),
      transfer: vi.fn().mockImplementation((id: number) => Promise.resolve(detail(id, 'DRAFT', 4))),
      send: vi.fn().mockImplementation((id: number) => Promise.resolve(detail(id, 'SEALED', 5))),
    })
    renderList(api)
    const dialog = await openSendDialog(user)
    await user.type(within(dialog).getByRole('textbox', { name: '工令' }), 'WO-1,WO-2')
    await within(dialog).findByText(/涉及 2 家厂商/)
    expect(within(dialog).getByRole('tab', { name: /甲厂/ })).toBeVisible()
    expect(within(dialog).getByRole('tab', { name: /乙厂/ })).toBeVisible()

    // 还有厂商没选文件时不能提交
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '甲图.pdf'))
    await waitFor(() => expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeDisabled())
    await user.click(within(dialog).getByRole('tab', { name: /乙厂/ }))
    await user.upload(within(dialog).getAllByLabelText('选择文件').at(-1)!, new File(['abc'], '乙图.pdf'))
    await waitFor(() => expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeEnabled())

    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))

    await waitFor(() => expect(api.send).toHaveBeenCalledTimes(2))
    expect(api.createTransfer).toHaveBeenNthCalledWith(1, { outsourceItemId: 1 })
    expect(api.createTransfer).toHaveBeenNthCalledWith(2, { outsourceItemId: 2 })
    expect(api.initUpload).toHaveBeenCalledTimes(2)
    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers'))
  })

  it('从 Excel 竖着粘贴多行工令时转成逗号分隔', async () => {
    const user = userEvent.setup()
    const api = createApi({
      sendableItems: vi.fn().mockImplementation((no: string) => Promise.resolve([{ ...workOrder, id: 1, workOrderNo: no }])),
    })
    renderList(api)
    const dialog = await openSendDialog(user)
    const input = within(dialog).getByRole('textbox', { name: '工令' })
    await user.click(input)
    await user.paste('21095241\r\n21095251\r\n')

    await waitFor(() => expect(input).toHaveValue('21095241，21095251'))
    await within(dialog).findByText(/共 2 个工令/)
  })

  it('多个工令里有找不到的，提示出来且不能提交', async () => {
    const user = userEvent.setup()
    const api = createApi({
      sendableItems: vi.fn().mockImplementation((no: string) => Promise.resolve(no === 'WO-1' ? [{ ...workOrder, workOrderNo: 'WO-1' }] : [])),
    })
    renderList(api)
    const dialog = await openSendDialog(user)
    await user.type(within(dialog).getByRole('textbox', { name: '工令' }), 'WO-1, WO-9')
    await within(dialog).findByText('外发工令里没有这些工令，或已完成：WO-9')
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '图纸.pdf'))
    expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeDisabled()
  })

  it('上传中可以转入后台：弹窗收起，右下角显示进度，上传不中断', async () => {
    const user = userEvent.setup()
    let release!: () => void
    const api = createApi({ putChunk: vi.fn().mockImplementation(() => new Promise<void>((resolve) => { release = resolve })) })
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '图纸.pdf')
    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    await user.click(await within(dialog).findByRole('button', { name: '转入后台' }))

    const panel = await screen.findByRole('status', { name: '后台传输进度' })
    expect(within(panel).getByText('图纸.pdf')).toBeVisible()
    expect(api.abortUpload).not.toHaveBeenCalled()

    release()
    await waitFor(() => expect(api.send).toHaveBeenCalledOnce())
    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers/41'))
  })

  it('自己取消上传不算失败：不报错、不发送，并删掉刚建的草稿', async () => {
    const user = userEvent.setup()
    const api = createApi({ putChunk: vi.fn().mockImplementation((_s: string, _i: number, _b: Blob, _h: string, signal?: AbortSignal) => new Promise<void>((_resolve, reject) => signal?.addEventListener('abort', () => reject(new Error('aborted'))))), deleteDraft: vi.fn().mockResolvedValue(undefined) } as Partial<OemApi>)
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '图纸.pdf')
    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    await user.click(await within(dialog).findByRole('button', { name: '取消「图纸.pdf」' }))

    await waitFor(() => expect(api.deleteDraft).toHaveBeenCalledOnce())
    expect(within(dialog).queryByText(/文件上传失败/)).not.toBeInTheDocument()
    expect(api.send).not.toHaveBeenCalled()
  })

  it('partial input offers clickable suggestions', async () => {
    const user = userEvent.setup()
    const similar = [workOrder, ...Array.from({ length: 5 }, (_, index) => ({
      ...workOrder, id: index + 110, workOrderNo: `WO-${index + 110}`,
    }))]
    const api = createApi({ sendableItems: vi.fn().mockResolvedValueOnce(similar).mockResolvedValueOnce([workOrder]) })
    renderList(api)
    const dialog = await openSendDialog(user)
    const input = within(dialog).getByRole('textbox', { name: '工令' })
    await user.type(input, 'WO-1')
    const submit = within(dialog).getByRole('button', { name: '提交审批' })
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '图纸.pdf'))
    const suggestion = await within(dialog).findByRole('button', { name: 'WO-109' })
    expect(within(dialog).getAllByRole('button', { name: /^WO-/ })).toHaveLength(5)
    expect(submit).toBeDisabled()
    await user.click(suggestion)
    expect(input).toHaveValue(workOrder.workOrderNo)
    expect(await within(dialog).findByText('发送给：甲厂 · 客户甲')).toBeVisible()
    expect(api.sendableItems).toHaveBeenLastCalledWith(workOrder.workOrderNo, expect.any(AbortSignal))
    expect(submit).toBeEnabled()
  })

  it('a work order with a disabled reason shows the reason and cannot be submitted', async () => {
    const user = userEvent.setup()
    const api = createApi({
      sendableItems: vi.fn().mockResolvedValue([{ ...workOrder, disabledReason: '厂商无可接收账号' }]),
    })
    renderList(api)

    const dialog = await openSendDialog(user)
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '阻止.pdf'))
    await enterWorkOrder(dialog, user)
    expect(within(dialog).getByText('厂商无可接收账号')).toBeVisible()
    expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeDisabled()
    fireEvent.submit(dialog.querySelector('form')!)
    expect(api.createTransfer).not.toHaveBeenCalled()
  })

  it('vendor dialog hides the vendor name', async () => {
    const user = userEvent.setup()
    const api = createApi()
    renderList(api, 'oem')

    const dialog = await openSendDialog(user)
    await enterWorkOrder(dialog, user, 'oem')
    expect(within(dialog).queryByText(/甲厂/)).not.toBeInTheDocument()
    expect(api.sendableItems).toHaveBeenCalledTimes(1)
    expect(api.companyOptions).not.toHaveBeenCalled()
  })

  it('lookup failure shows an error with retry', async () => {
    const user = userEvent.setup()
    const api = createApi({
      sendableItems: vi.fn().mockRejectedValueOnce({ response: { data: { message: '工令服务暂不可用' } } })
        .mockResolvedValueOnce([workOrder]),
    })
    renderList(api)

    const dialog = await openSendDialog(user)
    await user.type(within(dialog).getByRole('textbox', { name: '工令' }), workOrder.workOrderNo)
    expect(await within(dialog).findByText(/工令服务暂不可用/)).toBeVisible()
    expect(within(dialog).getByRole('textbox', { name: '工令' })).toBeEnabled()
    await user.click(within(dialog).getByRole('button', { name: '重试' }))
    expect(await within(dialog).findByText('发送给：甲厂 · 客户甲')).toBeVisible()
    expect(within(dialog).queryByText(/工令服务暂不可用/)).not.toBeInTheDocument()
    expect(api.sendableItems).toHaveBeenCalledTimes(2)
  })

  it('changing the input while a lookup is pending ignores the superseded response', async () => {
    const user = userEvent.setup()
    let resolveFirst!: (items: typeof workOrder[]) => void
    const sendableItems = vi.fn()
      .mockImplementationOnce(() => new Promise<typeof workOrder[]>((resolve) => { resolveFirst = resolve }))
      .mockResolvedValueOnce([])
    const api = createApi({ sendableItems })
    renderList(api)

    const dialog = await openSendDialog(user)
    const input = within(dialog).getByRole('textbox', { name: '工令' })
    await user.type(input, workOrder.workOrderNo)
    expect(within(dialog).getByText('正在查询工令…')).toBeVisible()
    await waitFor(() => expect(sendableItems).toHaveBeenCalledTimes(1))
    await user.type(input, '0')
    expect(await within(dialog).findByText(/外发工令里没有这个工令，或该工令已完成/)).toBeVisible()
    await act(async () => resolveFirst([workOrder]))
    expect(within(dialog).queryByText(/发送给：/)).not.toBeInTheDocument()
    expect(within(dialog).getByText(/外发工令里没有这个工令，或该工令已完成/)).toBeVisible()
  })

  it('returning to the previous work order still waits for the full debounce', async () => {
    const user = userEvent.setup()
    const api = createApi()
    renderList(api)
    const dialog = await openSendDialog(user)
    await enterWorkOrder(dialog, user)
    const input = within(dialog).getByRole('textbox', { name: '工令' })

    vi.useFakeTimers()
    try {
      fireEvent.change(input, { target: { value: 'WO-1090' } })
      fireEvent.change(input, { target: { value: workOrder.workOrderNo } })
      await act(async () => { await vi.advanceTimersByTimeAsync(299) })
      expect(api.sendableItems).toHaveBeenCalledTimes(1)
      expect(within(dialog).queryByText(/发送给：/)).not.toBeInTheDocument()

      await act(async () => { await vi.advanceTimersByTimeAsync(1) })
      expect(api.sendableItems).toHaveBeenCalledTimes(2)
      expect(api.sendableItems).toHaveBeenLastCalledWith(workOrder.workOrderNo, expect.any(AbortSignal))
    } finally {
      vi.useRealTimers()
    }
  })

  it.for(['internal', 'oem'] as const)('list shows the work order column and a dash for legacy transfers (%s)', async (realm) => {
    const bound = { ...detail(41, 'RELEASED').summary, outsourceItemId: workOrder.id, workOrderNo: workOrder.workOrderNo }
    const legacy = { ...detail(42, 'RELEASED').summary, title: '旧单.zip' }
    const api = createApi({ listTransfers: vi.fn().mockResolvedValue({ list: [bound, legacy], total: 2, page: 1, pageSize: 20 }) })
    renderList(api, realm)

    const boundRow = (await screen.findByRole('link', { name: bound.title })).closest('tr')!
    const legacyRow = screen.getByRole('link', { name: legacy.title }).closest('tr')!
    const headers = screen.getAllByRole('columnheader').map((header) => header.textContent)
    expect(headers.slice(1, 3)).toEqual(['文件', '工令'])
    expect(within(boundRow).getByRole('cell', { name: workOrder.workOrderNo })).toBeVisible()
    expect(within(legacyRow).getAllByRole('cell')[2]).toHaveTextContent('-')
  })

  it('不支持的文件格式在选择时就被拒绝：不入队、不建草稿', async () => {
    // 系统选择框已按白名单过滤；拖放或手动选“所有文件”仍可能带入，这里模拟绕过过滤的情况。
    const user = userEvent.setup({ applyAccept: false })
    const api = createApi({ uploadRules: vi.fn().mockResolvedValue({ allowedExtensions: ['pdf', 'step'] }) } as Partial<OemApi>)
    renderList(api)
    const dialog = await openInternalDialog(user)
    await waitFor(() => expect(api.uploadRules).toHaveBeenCalled())
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '病毒.exe', { type: 'application/octet-stream' }))
    expect(await screen.findByText(/不支持的文件格式，已拒绝：病毒\.exe/)).toBeInTheDocument()
    expect(within(dialog).queryByText('病毒.exe')).not.toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeDisabled()
    expect(api.createTransfer).not.toHaveBeenCalled()
  })

  it('只选工令和多个文件即可依次建草稿、断点上传、读最新版本并提交审批', async () => {
    const user = userEvent.setup()
    const api = createApi()
    renderList(api)
    const dialog = await openInternalDialog(user)
    expect(within(dialog).queryByText('标题')).not.toBeInTheDocument()
    expect(within(dialog).queryByText('删除策略')).not.toBeInTheDocument()
    await choose(dialog, user, '图纸.pdf', '模型.step')

    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))

    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers/41'))
    expect(api.createTransfer).toHaveBeenCalledTimes(1)
    expect(api.createTransfer).toHaveBeenCalledWith({ outsourceItemId: workOrder.id })
    expect(api.initUpload).toHaveBeenCalledTimes(2)
    expect(api.transfer).toHaveBeenCalledWith(41)
    expect(api.send).toHaveBeenCalledWith(41, 4)
  })

  it('仅有创建权限时保留失败草稿，不删除、不重复提交，可以进入详情继续处理', async () => {
    const user = userEvent.setup()
    const draft = detail(41)
    draft.capabilities.canDelete = false
    const api = createApi({
      createTransfer: vi.fn().mockResolvedValue(draft),
      transfer: vi.fn().mockResolvedValue(draft),
      merge: vi.fn().mockRejectedValue(new Error('上传失败')),
      deleteDraft: vi.fn(),
    })
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '失败.pdf')
    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    const open = await within(dialog).findByRole('button', { name: '打开草稿' })
    expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeDisabled()
    expect(api.send).not.toHaveBeenCalled()
    expect(api.deleteDraft).not.toHaveBeenCalled()
    await user.click(open)
    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers/41'))
  })

  it('上传失败时不提交也不留任何记录，修复后重新提交会从头创建并上传', async () => {
    const user = userEvent.setup()
    const merge = vi.fn()
      .mockResolvedValueOnce({})
      .mockRejectedValueOnce({ response: { data: { message: '网络中断' } } })
      .mockResolvedValue({})
    const deleteDraft = vi.fn().mockResolvedValue(undefined)
    const api = createApi({ merge, deleteDraft } as Partial<OemApi>)
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '成功.pdf', '失败.step')

    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    expect(await within(dialog).findByText('文件上传失败，请修复失败项后重新提交。')).toBeInTheDocument()
    expect(api.send).not.toHaveBeenCalled()
    expect(deleteDraft).toHaveBeenCalledTimes(1)
    expect(dialog.textContent).not.toContain('草稿')

    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers/41'))
    expect(api.createTransfer).toHaveBeenCalledTimes(2)
    expect(api.send).toHaveBeenCalledTimes(1)
  })
  it('取消本地文件选择不创建草稿，快速双击也只执行一次提交', async () => {
    const user = userEvent.setup()
    let resolveCreate!: (value: TransferDetail) => void
    const createTransfer = vi.fn().mockImplementation(() => new Promise<TransferDetail>((resolve) => { resolveCreate = resolve }))
    const api = createApi({ createTransfer } as Partial<OemApi>)
    renderList(api)
    let dialog = await openInternalDialog(user)
    await choose(dialog, user, '取消.pdf')
    await user.click(within(dialog).getByRole('button', { name: '取消' }))
    // 已选了文件：先问一句，选「继续编辑」窗口还在，文件也还在。
    await user.click(await screen.findByRole('button', { name: '继续编辑' }))
    expect(within(dialog).getByText('取消.pdf')).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: '取消' }))
    await user.click(await screen.findByRole('button', { name: '放弃并关闭' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(createTransfer).not.toHaveBeenCalled()

    dialog = await openInternalDialog(user)
    await choose(dialog, user, '提交.pdf')
    const submit = within(dialog).getByRole('button', { name: '提交审批' })
    await user.dblClick(submit)
    expect(createTransfer).toHaveBeenCalledTimes(1)
    resolveCreate(detail(41))
    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers/41'))
    expect(api.send).toHaveBeenCalledTimes(1)
  })

  it('ODM/OEMA 回传绑定工令，发送结果未知时先查状态并避免重复发送', async () => {
    const user = userEvent.setup()
    const inboundDraft = detail(52, 'DRAFT', 3)
    inboundDraft.summary.direction = 'OEM_TO_INTERNAL'
    const inboundSealed = detail(52, 'SEALED', 4)
    inboundSealed.summary.direction = 'OEM_TO_INTERNAL'
    const transfer = vi.fn()
      .mockResolvedValueOnce(inboundDraft)
      .mockResolvedValueOnce(inboundSealed)
    const send = vi.fn().mockRejectedValue(new Error('response lost'))
    const api = createApi({
      createTransfer: vi.fn().mockResolvedValue(inboundDraft),
      transfer,
      send,
      transferRecipientChoices: vi.fn().mockResolvedValue([{ userId: 51, realName: '王五' }]),
    } as Partial<OemApi>)
    renderList(api, 'oem')

    await user.click(await screen.findByRole('button', { name: '发送文件' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).queryByText('目标 ODM/OEMA 厂商')).not.toBeInTheDocument()
    await enterWorkOrder(dialog, user, 'oem')
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '回传.pdf'))
    await user.click(within(dialog).getByRole('combobox', { name: '通知公司人员' }))
    fireEvent.click((await screen.findAllByText('王五')).at(-1)!)
    await user.type(within(dialog).getByLabelText('签名'), '张三')
    await user.click(within(dialog).getByRole('button', { name: '发送文件' }))

    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem-portal/transfers/52'))
    expect(api.createTransfer).toHaveBeenCalledWith({ outsourceItemId: workOrder.id })
    expect(send).toHaveBeenCalledTimes(1)
    expect(transfer).toHaveBeenCalledTimes(2)
  })

  it('厂商发件时须从可通知人员中勾选，只把勾选的人交给发送接口', async () => {
    const user = userEvent.setup()
    const api = createApi({
      transferRecipientChoices: vi.fn().mockResolvedValue([{ userId: 51, realName: '王五' }, { userId: 52, realName: '赵六' }]),
    } as Partial<OemApi>)
    renderList(api, 'oem')

    await user.click(await screen.findByRole('button', { name: '发送文件' }))
    const dialog = await screen.findByRole('dialog')
    await within(dialog).findByText('通知公司人员')
    await enterWorkOrder(dialog, user, 'oem')
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '回传.pdf'))
    await user.click(within(dialog).getByRole('button', { name: '发送文件' }))
    expect(await within(dialog).findByText('请选择要通知的公司人员')).toBeInTheDocument()
    expect(api.createTransfer).not.toHaveBeenCalled()

    await user.click(within(dialog).getByRole('combobox', { name: '通知公司人员' }))
    fireEvent.click((await screen.findAllByText('王五')).at(-1)!)
    // The signature is required: without it nothing is created or sent.
    await user.click(within(dialog).getByRole('button', { name: '发送文件' }))
    expect(await within(dialog).findByText('请填写签名')).toBeInTheDocument()
    expect(api.createTransfer).not.toHaveBeenCalled()
    await user.type(within(dialog).getByLabelText('签名'), '张三')
    await user.click(within(dialog).getByRole('button', { name: '发送文件' }))
    await waitFor(() => expect(api.send).toHaveBeenCalledWith(41, 4, [51], '张三'))
  })

  it('没有可通知的公司人员时厂商无法发送，并提示联系管理员', async () => {
    const user = userEvent.setup()
    const api = createApi()
    renderList(api, 'oem')

    await user.click(await screen.findByRole('button', { name: '发送文件' }))
    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findByText('没有可通知的公司人员，暂时无法发送，请联系公司管理员。')).toBeInTheDocument()
    await enterWorkOrder(dialog, user, 'oem')
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '回传.pdf'))
    await user.type(within(dialog).getByLabelText('签名'), '李四')
    expect(within(dialog).getByRole('button', { name: '发送文件' })).toBeDisabled()
    expect(api.createTransfer).not.toHaveBeenCalled()
  })

  it('可通知人员仍在加载时门户发送按钮保持禁用，加载完成后可用', async () => {
    const user = userEvent.setup()
    let resolveChoices!: (value: { userId: number; realName: string }[]) => void
    const transferRecipientChoices = vi.fn().mockImplementation(
      () => new Promise<{ userId: number; realName: string }[]>((resolve) => { resolveChoices = resolve }),
    )
    const api = createApi({ transferRecipientChoices } as Partial<OemApi>)
    renderList(api, 'oem')

    await user.click(await screen.findByRole('button', { name: '发送文件' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('正在加载可通知人员…')).toBeInTheDocument()
    await enterWorkOrder(dialog, user, 'oem')
    await user.upload(within(dialog).getByLabelText('选择文件'), new File(['abc'], '回传.pdf'))
    await user.type(within(dialog).getByLabelText('签名'), '李四')
    const submitBtn = within(dialog).getByRole('button', { name: '发送文件' })
    expect(submitBtn).toBeDisabled()

    await act(async () => resolveChoices([{ userId: 51, realName: '王五' }]))
    await waitFor(() => expect(submitBtn).toBeEnabled())
    expect(within(dialog).queryByText('正在加载可通知人员…')).not.toBeInTheDocument()
  })

  it('创建结果未知时阻止盲目重试，并提示回列表确认', async () => {
    const user = userEvent.setup()
    const createTransfer = vi.fn().mockRejectedValue(new Error('connection reset'))
    const api = createApi({ createTransfer } as Partial<OemApi>)
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '未知.pdf')

    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    expect(await within(dialog).findByText('提交结果未知。请关闭窗口并从列表确认，避免重复发送。')).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: '提交审批' })).toBeDisabled()
    expect(createTransfer).toHaveBeenCalledTimes(1)
    expect(api.initUpload).not.toHaveBeenCalled()
  })

  it('上传失败后关闭窗口直接关闭，不出现任何保留提示', async () => {
    const user = userEvent.setup()
    const deleteDraft = vi.fn().mockResolvedValue(undefined)
    const api = createApi({ merge: vi.fn().mockRejectedValue(new Error('merge failed')), deleteDraft } as Partial<OemApi>)
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '继续.pdf')
    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    await within(dialog).findByText('文件上传失败，请修复失败项后重新提交。')

    await user.click(within(dialog).getByRole('button', { name: '取消' }))
    await user.click(await screen.findByRole('button', { name: '放弃并关闭' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.queryByText(/草稿/)).not.toBeInTheDocument()
  })
  it('移除分片上传失败项时先取消服务端会话，避免草稿被活动上传阻塞', async () => {
    const user = userEvent.setup()
    const api = createApi({ putChunk: vi.fn().mockRejectedValue(new Error('chunk failed')) } as Partial<OemApi>)
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '分片失败.pdf')
    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    const remove = await within(dialog).findByRole('button', { name: '移除「分片失败.pdf」' })

    await user.click(remove)

    await waitFor(() => expect(api.abortUpload).toHaveBeenCalledWith('分片失败.pdf'))
    await waitFor(() => expect(within(dialog).queryByText('分片失败.pdf')).not.toBeInTheDocument())
    expect(api.send).not.toHaveBeenCalled()
  })

  it('重试已创建草稿前先核对状态，已提交时不再上传或发送', async () => {
    const user = userEvent.setup()
    const merge = vi.fn().mockRejectedValue(new Error('merge response lost'))
    const alreadySubmitted = detail(41, 'SEALED', 5)
    const transfer = vi.fn().mockResolvedValue(alreadySubmitted)
    const deleteDraft = vi.fn().mockResolvedValue(undefined)
    const api = createApi({ merge, transfer, deleteDraft } as Partial<OemApi>)
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '状态确认.pdf')
    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    await within(dialog).findByText('文件上传失败，请修复失败项后重新提交。')

    expect(within(dialog).getByRole('textbox', { name: '工令' })).toBeDisabled()
    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))

    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers/41'))
    // 一次是失败后核对能否撤销草稿（已提交，不能撤销），一次是重试前核对状态。
    expect(transfer).toHaveBeenCalledTimes(2)
    expect(merge).toHaveBeenCalledTimes(1)
    expect(api.send).not.toHaveBeenCalled()
    expect(deleteDraft).not.toHaveBeenCalled()
  })

  it('上传失败时撤销本次新建的草稿，不留任何草稿', async () => {
    const user = userEvent.setup()
    const merge = vi.fn().mockRejectedValue(new Error('merge failed'))
    const deleteDraft = vi.fn().mockResolvedValue(undefined)
    const api = createApi({ merge, deleteDraft } as Partial<OemApi>)
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '失败.pdf')
    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    expect(await within(dialog).findByText('文件上传失败，请修复失败项后重新提交。')).toBeInTheDocument()
    expect(deleteDraft).toHaveBeenCalledTimes(1)
    expect(within(dialog).queryByRole('button', { name: '打开草稿' })).not.toBeInTheDocument()
    expect(api.send).not.toHaveBeenCalled()
  })

  it('撤销失败时下次提交先清理遗留记录再重新创建，不重复留存', async () => {
    const user = userEvent.setup()
    const merge = vi.fn().mockRejectedValueOnce(new Error('merge failed')).mockResolvedValue({})
    const deleteDraft = vi.fn().mockRejectedValueOnce(new Error('network down')).mockResolvedValue(undefined)
    const api = createApi({ merge, deleteDraft } as Partial<OemApi>)
    renderList(api)
    const dialog = await openInternalDialog(user)
    await choose(dialog, user, '断线.pdf')
    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    await within(dialog).findByText('文件上传失败，请修复失败项后重新提交。')

    await user.click(within(dialog).getByRole('button', { name: '提交审批' }))
    await waitFor(() => expect(screen.getByLabelText('当前路径')).toHaveTextContent('/oem/transfers/41'))
    expect(deleteDraft).toHaveBeenCalledTimes(2)
    expect(api.createTransfer).toHaveBeenCalledTimes(2)
  })
  it('列表用往来厂商列标明发给谁或来自谁，并可按厂商筛选', async () => {
    const incoming = { ...detail(42, 'RELEASED').summary, id: 42, direction: 'OEM_TO_INTERNAL' as const, title: '回传.zip' }
    const listTransfers = vi.fn().mockResolvedValue({ list: [detail(41, 'SEALED').summary, incoming], total: 2, page: 1, pageSize: 20 })
    renderList(createApi({ listTransfers } as Partial<OemApi>), 'internal', '?companyId=9')

    const outRow = (await screen.findByRole('link', { name: '图纸.zip' })).closest('tr')!
    expect(within(outRow).getByTitle('发给 甲厂')).toBeInTheDocument()
    const inRow = screen.getByRole('link', { name: '回传.zip' }).closest('tr')!
    expect(within(inRow).getByTitle('来自 甲厂')).toBeInTheDocument()
    expect(listTransfers).toHaveBeenCalledWith(expect.objectContaining({ companyId: 9 }))
    expect(screen.getByPlaceholderText('搜索文件或厂商')).toBeInTheDocument()
  })

  it('厂商门户的往来对象显示具体人名，没有姓名时才回退为 SAA', async () => {
    const base = { ...detail(43, 'RELEASED').summary, direction: 'OEM_TO_INTERNAL' as const }
    const named = { ...base, id: 43, title: '厂商回传.zip', recipientNames: ['张三', '李四'] }
    const unnamed = { ...base, id: 44, title: '无人名.zip', recipientNames: [] }
    const received = { ...detail(45, 'RELEASED').summary, id: 45, direction: 'INTERNAL_TO_OEM' as const, title: '公司发来.zip' }
    renderList(createApi({
      listTransfers: vi.fn().mockResolvedValue({ list: [named, unnamed, received], total: 3, page: 1, pageSize: 20 }),
    } as Partial<OemApi>), 'oem')
    const row = (await screen.findByRole('link', { name: '厂商回传.zip' })).closest('tr')!
    expect(within(row).getByTitle('发给 张三、李四')).toBeInTheDocument()
    expect(within(screen.getByRole('link', { name: '无人名.zip' }).closest('tr')!).getByTitle('发给 SAA')).toBeInTheDocument()
    expect(within(screen.getByRole('link', { name: '公司发来.zip' }).closest('tr')!).getByTitle('来自 发送人')).toBeInTheDocument()
    expect(within(row).queryByText('公司')).not.toBeInTheDocument()
    expect(screen.queryByRole('combobox', { name: '往来厂商' })).not.toBeInTheDocument()
  })

  it('列表分「最新」和「历史（已删除）」两个页签，并有发送人、提交时间筛选和到期时间列', async () => {
    const expiring = { ...detail(41, 'RELEASED').summary, purgeDueAt: '2026-11-20T02:00:00Z' }
    const listTransfers = vi.fn().mockResolvedValue({ list: [expiring], total: 1, page: 1, pageSize: 20 })
    const user = userEvent.setup()
    renderList(createApi({ listTransfers } as Partial<OemApi>))

    // 默认是最新；到期时间列在提交时间之前。
    await screen.findByRole('link', { name: '图纸.zip' })
    expect(listTransfers).toHaveBeenLastCalledWith(expect.objectContaining({ scope: 'latest', sender: undefined, sentFrom: undefined, sentTo: undefined }))
    const headers = screen.getAllByRole('columnheader').map((header) => header.textContent)
    expect(headers.indexOf('到期时间')).toBeGreaterThan(-1)
    expect(headers.indexOf('到期时间')).toBe(headers.indexOf('提交时间') - 1)
    const row = screen.getByRole('link', { name: '图纸.zip' }).closest('tr')!
    expect(within(row).getByText(fmtTime('2026-11-20T02:00:00Z'))).toBeInTheDocument()

    const senderInput = await openSenderFilter(user)
    fireEvent.change(senderInput, { target: { value: '张三' } })
    fireEvent.keyDown(senderInput, { key: 'Enter', code: 'Enter', keyCode: 13, which: 13 })
    await waitFor(() => expect(listTransfers).toHaveBeenLastCalledWith(expect.objectContaining({ sender: '张三', scope: 'latest', page: 1 })))

    await user.click(screen.getByRole('tab', { name: '历史（已删除）' }))
    await waitFor(() => expect(listTransfers).toHaveBeenLastCalledWith(expect.objectContaining({ scope: 'purged', sender: '张三', page: 1 })))
    await user.click(screen.getByRole('tab', { name: '最新' }))
    await waitFor(() => expect(listTransfers).toHaveBeenLastCalledWith(expect.objectContaining({ scope: 'latest' })))
  })

  it('标题单元格是指向详情的链接，键盘也能进入', async () => {
    const api = createApi({
      listTransfers: vi.fn().mockResolvedValue({ list: [detail(41, 'SEALED').summary], total: 1, page: 1, pageSize: 20 }),
    } as Partial<OemApi>)
    renderList(api)
    expect(await screen.findByRole('link', { name: '图纸.zip' })).toHaveAttribute('href', '/oem/transfers/41')
  })
})
