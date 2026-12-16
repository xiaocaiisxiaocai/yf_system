import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { expect, it, vi } from 'vitest'
import { AuditPage } from '../../oem/pages/admin/PolicyPages'

const api = vi.hoisted(() => ({ auditLogs: vi.fn() }))
vi.mock('../../oem/OemContext', () => ({ useOem: () => ({ api }) }))
vi.mock('../../oem/pages/hubSwitcher', () => ({ HubToolbar: () => null }))

it('按工令、厂商、操作人、时间查询规范书访问并显示首次及最近打开时间', async () => {
  api.auditLogs.mockResolvedValue({ total: 1, list: [{
    id: 1, action: 'OEM_SPEC_PREVIEW', actorRealm: 'oem', employeeNo: 'vendor1', actorId: 22,
    targetType: 'outsource_item', targetId: '15', createdAt: '2026-12-10T02:00:00Z',
    detail: { actorName: '李四', workOrderNo: 'WO15', vendorName: '甲公司', fileName: '规范书.pdf', firstReadAt: '2026-12-10T01:00:00Z', lastReadAt: '2026-12-10T02:00:00Z' },
  }] })
  const range = ['2026-12-10 00:00:00', '2026-12-11 00:00:00']
  const f = encodeURIComponent(JSON.stringify({ action: 'OEM_SPEC', range }))
  render(<MemoryRouter initialEntries={['/?f=' + f]}><AuditPage /></MemoryRouter>)
  expect(await screen.findByText('规范书.pdf')).toBeInTheDocument()
  expect(screen.getByText('李四')).toBeInTheDocument()
  for (const [placeholder, value] of [['厂商名称', '甲'], ['工令编号', 'WO15'], ['操作人姓名或账号', '李四']]) {
    fireEvent.change(screen.getByPlaceholderText(placeholder), { target: { value } })
  }
  fireEvent.blur(screen.getByPlaceholderText('操作人姓名或账号'))
  await waitFor(() => expect(api.auditLogs).toHaveBeenLastCalledWith(expect.objectContaining({
    action: 'OEM_SPEC', vendorName: '甲', workOrderNo: 'WO15', actorName: '李四',
    start: new Date(2026, 11, 10).toISOString(), end: new Date(2026, 11, 11).toISOString(),
  })))
  expect(screen.getByText('首次打开时间')).toBeInTheDocument()
  expect(screen.getByText('最近打开时间')).toBeInTheDocument()
  expect(screen.queryByText('查看')).not.toBeInTheDocument()
})
