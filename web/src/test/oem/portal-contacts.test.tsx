import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router-dom'
import { describe, expect, it, vi } from 'vitest'
import type { OemApi } from '../../oem/api/OemApi'
import { OemProvider } from '../../oem/OemContext'
import PortalContactsPage from '../../oem/pages/PortalContactsPage'
import * as downloads from '../../utils/saveBlob'

const person = (name: string, phone: string, extra: Record<string, unknown> = {}) => ({ kind: 'PERSON', name, phone, email: null, wechat: null, ...extra })

const sheet = {
  vendorName: '甲厂商',
  handoffText: '1.先对图\n2.再试做',
  headerNote: '网址：http://example.invalid',
  rows: [
    { id: 1, mergeUp: 0, project: '电控', groupChat: 'A群', remark: '厂商备注', internalWindow: [person('窗口甲', '13800000001', { wechat: 'wx_a' })], internalManager: [{ ...person('电控课', ''), kind: 'DEPARTMENT' }], vendorWindow: [person('厂商窗口', '13900000001')], vendorManager: [] },
    { id: 2, mergeUp: 0, project: '机构', groupChat: '', remark: '', internalWindow: [], internalManager: [], vendorWindow: [], vendorManager: [] },
  ],
}

describe('PortalContactsPage', () => {
  it('shows the vendor sheet read-only with the shared 串接工作 cell and exports it', async () => {
    const user = userEvent.setup()
    const contactMatrix = vi.fn<OemApi['contactMatrix']>().mockResolvedValue(sheet)
    const blob = new Blob(['xlsx'])
    const contactMatrixExport = vi.fn<OemApi['contactMatrixExport']>().mockResolvedValue(blob)
    const save = vi.spyOn(downloads, 'saveBlob').mockImplementation(() => undefined)

    render(
      <MemoryRouter>
        <OemProvider value={{
          api: { contactMatrix, contactMatrixExport } as unknown as OemApi,
          realm: 'oem', base: '/oem-portal', permissions: new Set(), userId: 5, queryScope: ['portal', 5],
        }}>
          <PortalContactsPage />
        </OemProvider>
      </MemoryRouter>,
    )

    const handoff = await screen.findByText(/1\.先对图/)
    expect(handoff.closest('td')).toHaveAttribute('rowspan', '2')
    expect(screen.getByText('13800000001')).toBeInTheDocument()
    expect(screen.getByText('wx_a')).toBeInTheDocument()
    expect(screen.getByText('部门/岗位')).toBeInTheDocument()
    expect(screen.getByText('甲厂商窗口')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /新增|编辑|删除|复制/ })).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: '导出 Excel' }))
    expect(contactMatrixExport).toHaveBeenCalledTimes(1)
    await waitFor(() => expect(save).toHaveBeenCalledWith(blob, expect.stringMatching(/^对接联络表_\d{8}\.xlsx$/)))
    save.mockRestore()
  })
})
