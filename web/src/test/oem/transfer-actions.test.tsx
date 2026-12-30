import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { describe, expect, it, vi } from 'vitest'
import { createAppQueryClient } from '../../api/queryClient'
import type { OemApi } from '../../oem/api/OemApi'
import type { TransferDetail, TransferFile } from '../../oem/api/types'
import { OemProvider } from '../../oem/OemContext'
import TransferDetailPage from '../../oem/pages/TransferDetailPage'


function detail(): TransferDetail {
  return {
    summary: {
      id: 88,
      direction: 'INTERNAL_TO_OEM',
      companyId: 9,
      companyName: '甲厂',
      title: '等待处置的传递单',
      sender: { realm: 'internal', id: 7, employeeNo: 'A0007', realName: '发送人' }, signerName: null, recipientNames: [],
      lifecycleStatus: 'SEALED',
      approvalStatus: 'APPROVAL_BLOCKED',
      approvalBlockedReason: '原审批人已停用',
      validationSummary: 'VALID',
      fileCount: 0,
      totalBytes: 0,
      availableCount: 0,
      purgePendingCount: 0,
      purgedCount: 0,
      missingCount: 0,
      downloadableCount: 0,
      previewableCount: 0,
      createdAt: '2026-10-05T00:00:00Z',
      sentAt: '2026-10-05T00:05:00Z',
      releasedAt: null,
      purgeDueAt: null,
      version: 4,
    },
    description: null,
    retention: { templateId: 1, templateName: '保留七天', mode: 'AFTER_RELEASE', releaseTtlMinutes: 10080, receiptGraceMinutes: null, summary: '发布后七天删除' },
    manifestSha256: null,
    expiresAt: null,
    closedReason: null,
    closedAt: null,
    capabilities: { canEdit: false, canSend: false, canDelete: false, canReadContent: true, canWithdraw: false, contentPurpose: 'NONE' },
    files: [],
    approval: {
      instanceId: 5,
      status: 'APPROVAL_BLOCKED',
      blockedReason: '原审批人已停用',
      currentSortNo: 1,
      version: 6,
      templateName: '默认审批',
      nodes: [{
        sortNo: 1,
        name: '课别主管',
        approverSource: 'DIRECT_LEADER',
        approvalMode: 'SINGLE',
        status: 'PENDING',
        skipReason: null,
        usedFallback: false,
        completedAt: null,
        tasks: [{
          id: 51,
          status: 'PENDING',
          approverUserId: 21,
          approverName: '已停用主管',
          approverEmployeeNo: 'A0021',
          reason: null,
          decidedAt: null,
          version: 3,
        }],
      }],
    },
  }
}

function renderDetail(api: Partial<OemApi>) {
  return render(
    <QueryClientProvider client={createAppQueryClient()}>
      <MemoryRouter initialEntries={['/oem/transfers/88']}>
        <OemProvider value={{
          api: api as OemApi,
          realm: 'internal',
          base: '/oem',
          permissions: new Set(['oem:approval_recover', 'oem:transfer_view']),
          userId: 7,
          queryScope: ['actions'],
        }}>
          <Routes>
            <Route path="/oem/transfers/:id" element={<TransferDetailPage />} />
          </Routes>
        </OemProvider>
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

describe('ODM/OEMA 终止传递', () => {
  it('同步连点终止只提交一次', async () => {
    let resolveCancel!: (value: TransferDetail) => void
    const cancel = vi.fn().mockImplementation(() => new Promise<TransferDetail>((resolve) => { resolveCancel = resolve }))
    renderDetail({ transfer: vi.fn().mockResolvedValue(detail()), cancel })

    const terminate = await screen.findByRole('button', { name: '终止传递' })
    await act(async () => {
      fireEvent.click(terminate)
      fireEvent.click(terminate)
    })
    expect(await screen.findAllByRole('dialog')).toHaveLength(1)

    fireEvent.change(screen.getByPlaceholderText('请输入终止原因（发送人将收到通知）'), { target: { value: '审批人离职' } })
    const ok = screen.getByRole('button', { name: '确定' })
    await act(async () => {
      fireEvent.click(ok)
      fireEvent.click(ok)
    })
    expect(cancel).toHaveBeenCalledTimes(1)
    expect(cancel).toHaveBeenCalledWith(88, '审批人离职', 4)

    resolveCancel({ ...detail(), summary: { ...detail().summary, lifecycleStatus: 'CANCELLED' } })
    expect(await screen.findByText('传递已终止')).toBeInTheDocument()
  })
})

describe('ODM/OEMA 厂商发来的传递单自动刷新', () => {
  // 详情接口先读传递单、后读文件，不是同一快照：发布刚好在两次读取之间提交时，返回的是“处理中 + 文件可用”。
  it.each([
    ['文件已可用', 'VALID', 'AVAILABLE', 'RELEASED', '已发送'],
    ['文件未通过校验', 'INVALID', 'QUARANTINED', 'BLOCKED', '文件阻断'],
  ])('%s但传递单仍显示处理中时继续刷新，直到显示最终状态', async (_case, validationStatus, payloadStatus, finalStatus, finalLabel) => {
    const file = {
      id: 3, originalName: '回传.pdf', ext: 'pdf', sizeBytes: 10, sha256: 'a'.repeat(64), validationStatus, payloadStatus,
      validationAttempts: 0, validationMessage: null, createdAt: '2026-10-05T00:00:00Z', firstRecipientDownloadAt: null,
      purgeDueAt: null, purgedAt: null, downloadable: false, previewable: false,
    } as TransferFile
    const inbound = (lifecycleStatus: string) => ({
      ...detail(),
      summary: { ...detail().summary, direction: 'OEM_TO_INTERNAL', lifecycleStatus, approvalStatus: 'NOT_REQUIRED', approvalBlockedReason: null },
      files: [file],
      approval: null,
    }) as TransferDetail
    const transfer = vi.fn().mockResolvedValueOnce(inbound('SEALED')).mockResolvedValue(inbound(finalStatus))
    // Only the polling interval is faked: Testing Library keeps waiting in real time.
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    try {
      renderDetail({ transfer })
      expect(await screen.findByText('处理中', {}, { timeout: 10_000 })).toBeInTheDocument()
      expect(transfer).toHaveBeenCalledTimes(1)
      act(() => { vi.advanceTimersByTime(5000) })
      expect(transfer).toHaveBeenCalledTimes(2)
      expect(await screen.findByText(finalLabel, {}, { timeout: 5000 })).toBeInTheDocument()
      act(() => { vi.advanceTimersByTime(20_000) })
      expect(transfer).toHaveBeenCalledTimes(2)
    } finally {
      vi.useRealTimers()
    }
  })
})

describe('ODM/OEMA 撤回传递', () => {
  const withdrawable = () => ({
    ...detail(),
    summary: { ...detail().summary, approvalStatus: 'PENDING', approvalBlockedReason: null },
    capabilities: { canEdit: false, canSend: false, canDelete: false, canReadContent: true, canWithdraw: true, contentPurpose: 'SENDER' as const },
  }) as TransferDetail

  it('发送人在无人审批前可撤回：确认后按当前版本提交并显示已撤回', async () => {
    const withdraw = vi.fn().mockResolvedValue({
      ...withdrawable(),
      summary: { ...withdrawable().summary, lifecycleStatus: 'CANCELLED' },
      capabilities: { ...withdrawable().capabilities, canWithdraw: false },
      closedReason: '发送人撤回',
    })
    renderDetail({ transfer: vi.fn().mockResolvedValue(withdrawable()), withdraw })

    fireEvent.click(await screen.findByRole('button', { name: '撤回' }))
    expect(withdraw).not.toHaveBeenCalled()
    fireEvent.click(await screen.findByRole('button', { name: '确定' }))
    await waitFor(() => expect(withdraw).toHaveBeenCalledWith(88, 4))
    expect(await screen.findByText('已撤回')).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByRole('button', { name: '撤回' })).not.toBeInTheDocument())
  })

  it('不可撤回时没有撤回按钮', async () => {
    renderDetail({ transfer: vi.fn().mockResolvedValue(detail()) })
    await screen.findByRole('button', { name: '终止传递' })
    expect(screen.queryByRole('button', { name: '撤回' })).not.toBeInTheDocument()
  })

  it('撤回时状态已变化：刷新为最新状态并提示，不报错中断', async () => {
    const conflict = Object.assign(new Error('conflict'), { response: { status: 409, data: { code: 40903 } } })
    const latest = { ...detail(), summary: { ...detail().summary, lifecycleStatus: 'RELEASED' } } as TransferDetail
    const transfer = vi.fn().mockResolvedValueOnce(withdrawable()).mockResolvedValue(latest)
    const withdraw = vi.fn().mockRejectedValue(conflict)
    renderDetail({ transfer, withdraw })

    fireEvent.click(await screen.findByRole('button', { name: '撤回' }))
    fireEvent.click(await screen.findByRole('button', { name: '确定' }))
    await waitFor(() => expect(withdraw).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(screen.queryByRole('button', { name: '撤回' })).not.toBeInTheDocument())
  })
})

describe('ODM/OEMA 审批进度', () => {
  it('审批进度放在附件表的最后一列，下方没有审批流程卡片，也没有改派入口', async () => {
    const base = detail()
    const file = {
      id: 1, originalName: '图纸.pdf', ext: 'pdf', sizeBytes: 1024, sha256: 'a'.repeat(64), validationStatus: 'VALID', payloadStatus: 'AVAILABLE',
      validationAttempts: 0, validationMessage: null, createdAt: '2026-10-05T00:00:00Z', firstRecipientDownloadAt: null, purgeDueAt: null, purgedAt: null, downloadable: false, previewable: false,
    } as TransferFile
    renderDetail({ transfer: vi.fn().mockResolvedValue({ ...base, files: [file, { ...file, id: 2, originalName: '清单.xlsx' }] }) })

    await screen.findByText('图纸.pdf')
    const headers = screen.getAllByRole('columnheader').map((header) => header.textContent)
    expect(headers[headers.length - 1]).toBe('审批')
    // 审批列只留审批状态（和处理时间）；审批人姓名、节点说明不再铺在表里。
    expect(screen.getAllByText('审批异常').length).toBeGreaterThan(1)
    expect(screen.queryByText('已停用主管（A0021）')).not.toBeInTheDocument()
    expect(screen.queryByText(/审批流程/)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '改派' })).not.toBeInTheDocument()

    // 鼠标悬停在审批列状态标签上时，Popover 展示节点与审批人详情。
    const approvalCellTag = screen.getAllByText('审批异常').at(-1)!
    fireEvent.mouseEnter(approvalCellTag.closest('[tabindex="0"]')!)
    expect(await screen.findByText(/1\. 课别主管/)).toBeInTheDocument()
    expect(screen.getByText(/已停用主管（A0021）/)).toBeInTheDocument()
  })

  it('详情页禁用的附件操作按钮和提交按钮由 Tooltip 直接包裹，无多余手动 span 包装', async () => {
    const base = detail()
    const draftDetail: TransferDetail = {
      ...base,
      summary: { ...base.summary, lifecycleStatus: 'DRAFT', approvalStatus: null },
      capabilities: { canEdit: true, canSend: true, canDelete: true, canReadContent: true, canWithdraw: false, contentPurpose: 'SENDER' },
      approval: null,
      files: [{
        id: 1, originalName: '图纸.step', ext: 'step', sizeBytes: 1024, sha256: 'a'.repeat(64),
        validationStatus: 'INVALID', payloadStatus: 'QUARANTINED', validationAttempts: 1, validationMessage: '格式异常',
        createdAt: '2026-10-05T00:00:00Z', firstRecipientDownloadAt: null, purgeDueAt: null, purgedAt: null, downloadable: false, previewable: false,
      } as TransferFile],
    }
    renderDetail({ transfer: vi.fn().mockResolvedValue(draftDetail) })

    const previewBtn = await screen.findByRole('button', { name: '预览' })
    const downloadBtn = screen.getByRole('button', { name: '下载' })
    const submitBtn = screen.getByRole('button', { name: '提交审批' })

    for (const btn of [previewBtn, downloadBtn, submitBtn]) {
      expect(btn).toBeDisabled()
      expect(btn.style.pointerEvents).toBe('none')
      expect(btn.parentElement?.style.cursor).toBe('not-allowed')
      expect(btn.closest('span[style*="inline-flex"]')).toBeNull()
    }
  })
})

describe('ODM/OEMA 厂商门户草稿可通知人员恢复', () => {
  it('可通知人员加载中、加载失败可重试、空列表时提示，避免厂商被困', async () => {
    const base = detail()
    const portalDraft: TransferDetail = {
      ...base,
      summary: { ...base.summary, direction: 'OEM_TO_INTERNAL', lifecycleStatus: 'DRAFT', approvalStatus: null },
      capabilities: { canEdit: true, canSend: true, canDelete: true, canReadContent: true, canWithdraw: false, contentPurpose: 'SENDER' },
      approval: null,
      files: [{
        id: 1, originalName: '回传.pdf', ext: 'pdf', sizeBytes: 1024, sha256: 'a'.repeat(64),
        validationStatus: 'VALID', payloadStatus: 'AVAILABLE', validationAttempts: 0, validationMessage: null,
        createdAt: '2026-10-05T00:00:00Z', firstRecipientDownloadAt: null, purgeDueAt: null, purgedAt: null, downloadable: true, previewable: true,
      } as TransferFile],
    }
    let rejectFirst!: (reason?: unknown) => void
    const transferRecipientChoices = vi.fn()
      .mockImplementationOnce(() => new Promise((_resolve, reject) => { rejectFirst = reject }))
      .mockResolvedValueOnce([])

    render(
      <QueryClientProvider client={createAppQueryClient()}>
        <MemoryRouter initialEntries={['/oem-portal/transfers/88']}>
          <OemProvider value={{
            api: { transfer: vi.fn().mockResolvedValue(portalDraft), transferRecipientChoices } as unknown as OemApi,
            realm: 'oem',
            base: '/oem-portal',
            permissions: new Set(),
            userId: 31,
            queryScope: ['portal-draft-choices'],
          }}>
            <Routes>
              <Route path="/oem-portal/transfers/:id" element={<TransferDetailPage />} />
            </Routes>
          </OemProvider>
        </MemoryRouter>
      </QueryClientProvider>,
    )

    expect(await screen.findByText('正在加载可通知人员…')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '发送文件' })).toBeDisabled()

    await act(async () => rejectFirst(new Error('network down')))
    expect(await screen.findByText('可通知人员加载失败')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '发送文件' })).toBeDisabled()

    fireEvent.click(screen.getByRole('button', { name: '重试' }))
    expect(await screen.findByText('没有可通知的公司人员，暂时无法发送，请联系公司管理员。')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '发送文件' })).toBeDisabled()
    expect(transferRecipientChoices).toHaveBeenCalledTimes(2)
  })
})
