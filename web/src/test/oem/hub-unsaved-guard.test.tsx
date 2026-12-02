import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router-dom'
import { describe, expect, it, vi } from 'vitest'
import { OemProvider } from '../../oem/OemContext'
import type { OemApi } from '../../oem/api/OemApi'
import { ApprovalsHub } from '../../oem/pages/OemHubs'

function setup() {
  const api = {
    retentionTemplates: vi.fn().mockResolvedValue([{
      id: 1, name: '统一', mode: 'AFTER_RELEASE', releaseTtlMinutes: 60, receiptGraceMinutes: null, status: 'ACTIVE',
      version: 1, summary: '发布 1 小时后删除', createdAt: '2026-10-05T00:00:00Z', updatedAt: '2026-10-05T00:00:00Z',
    }]),
    settings: vi.fn().mockResolvedValue([]),
  } as unknown as OemApi
  render(<MemoryRouter initialEntries={['/oem/approvals?tab=retention']}>
    <OemProvider value={{ api, realm: 'internal', base: '/oem', userId: 1, queryScope: ['hub'],
      permissions: new Set(['oem:retention_template_manage', 'oem:file_policy_manage']) }}>
      <ApprovalsHub />
    </OemProvider>
  </MemoryRouter>)
  return userEvent.setup()
}

describe('合并页的页签切换', () => {
  it('没改动时直接切换', async () => {
    const user = setup()
    await screen.findByText('当前规则：发布 1 小时后删除')
    await user.click(screen.getByRole('radio', { name: '文件与下载' }))
    expect(await screen.findByText('按需设置文件类型、上传容量及下载限制。')).toBeInTheDocument()
  })

  it('有未保存的修改时先确认，继续编辑则留在原页签', async () => {
    const user = setup()
    await screen.findByText('当前规则：发布 1 小时后删除')
    const duration = screen.getByRole('spinbutton')
    await user.clear(duration)
    await user.type(duration, '90')
    await user.click(screen.getByRole('radio', { name: '文件与下载' }))
    await user.click(await screen.findByRole('button', { name: '继续编辑' }))
    expect(screen.getByRole('spinbutton')).toHaveValue('90')
    await user.click(screen.getByRole('radio', { name: '文件与下载' }))
    await user.click(await screen.findByRole('button', { name: '放弃并关闭' }))
    expect(await screen.findByText('按需设置文件类型、上传容量及下载限制。')).toBeInTheDocument()
  })
})
