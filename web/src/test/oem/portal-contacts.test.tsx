import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router-dom'
import { describe, expect, it, vi } from 'vitest'
import type { OemApi } from '../../oem/api/OemApi'
import { OemProvider } from '../../oem/OemContext'
import PortalContactsPage from '../../oem/pages/PortalContactsPage'
import type { ApiResponses } from '../../api/types'
import * as downloads from '../../utils/saveBlob'

// A response from before departments existed: the page falls back to the plain table when the field is absent.
const sheet = {
  vendorName: '甲厂商',
  handoffText: '1.先对图\n2.再试做',
  headerNote: '我司说明：周主管',
  vendorHeaderNote: '网址：http://example.invalid',
  version: 3,
  rows: [
    { id: 1, mergeUp: 0, project: '电控', groupChat: 'A群', remark: '厂商备注', internalWindow: '窗口甲\n电话：13800000001\n微信：wx_a', internalManager: '电控课', vendorWindow: '厂商窗口\n电话：13900000001', vendorManager: '', vendorProject: 'E-Ctrl', version: 7, handoff: '1.先对图\n2.再试做' },
    { id: 2, mergeUp: 512, project: '机构', groupChat: '', remark: '', internalWindow: '', internalManager: '', vendorWindow: '', vendorManager: '', vendorProject: '', version: 2, handoff: '1.先对图\n2.再试做' },
  ],
} as unknown as ApiResponses['GET /oem/contacts']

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
    expect(screen.getByText('电控课')).toBeInTheDocument()
    expect(screen.getByText('E-Ctrl')).toBeInTheDocument()
    expect(screen.getByText('机构')).toBeInTheDocument()
    expect(screen.getByText('甲厂商窗口')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /新增|编辑|删除|复制/ })).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: '导出 Excel' }))
    expect(contactMatrixExport).toHaveBeenCalledTimes(1)
    await waitFor(() => expect(save).toHaveBeenCalledWith(blob, expect.stringMatching(/^对接联络表_\d{8}\.xlsx$/)))
    save.mockRestore()
  })

  it('lets the vendor rewrite the header note and saves it with the sheet version', async () => {
    const user = userEvent.setup()
    const contactMatrix = vi.fn<OemApi['contactMatrix']>().mockResolvedValue(sheet)
    const saveContactHeaderNote = vi.fn<OemApi['saveContactHeaderNote']>().mockResolvedValue({ ...sheet, vendorHeaderNote: '网址：http://new.invalid', version: 4 })

    render(
      <MemoryRouter>
        <OemProvider value={{
          api: { contactMatrix, saveContactHeaderNote } as unknown as OemApi,
          realm: 'oem', base: '/oem-portal', permissions: new Set(), userId: 5, queryScope: ['portal', 5],
        }}>
          <PortalContactsPage />
        </OemProvider>
      </MemoryRouter>,
    )

    // 我司说明只读；厂商只改自己的那一格
    await user.dblClick(await screen.findByText('我司说明：周主管'))
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
    await user.dblClick(await screen.findByText('网址：http://example.invalid'))
    const box = screen.getByRole('textbox', { name: '表头说明' })
    await user.clear(box)
    await user.type(box, '网址：http://new.invalid')
    await user.tab()
    await waitFor(() => expect(saveContactHeaderNote).toHaveBeenCalledWith('网址：http://new.invalid', 3))
    expect(await screen.findByText('网址：http://new.invalid')).toBeInTheDocument()
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
  })

  it('shows both sides and does not open a window cell for editing', async () => {
    const user = userEvent.setup()
    const contactMatrix = vi.fn<OemApi['contactMatrix']>().mockResolvedValue({
      ...sheet,
      departments: [{
        id: 3, name: '电控', version: 4, internalTitle: '迅得研发窗口', vendorTitle: '甲厂商窗口', headerNote: '我司说明：周主管', vendorHeaderNote: '网址：http://example.invalid',
        internalColumns: [{ id: 1, name: '项目', kind: 'project', sortNo: 10 }, { id: 2, name: '窗口', kind: 'people', sortNo: 20 }],
        vendorColumns: [{ id: 9, name: '厂商项目名', kind: 'vendorProject', sortNo: 10 }, { id: 10, name: '窗口', kind: 'people', sortNo: 20 }],
        orgId: null, canManage: false,
        rows: [{ id: 11, version: 2, cells: [{ columnId: 1, text: 'BOM', mergeUp: false }, { columnId: 2, text: '窗口甲\n电话：13800000001', mergeUp: false }, { columnId: 9, text: 'E-Ctrl', mergeUp: false }, { columnId: 10, text: '厂商窗口', mergeUp: false }] }],
      }],
    })
    render(
      <MemoryRouter>
        <OemProvider value={{
          api: { contactMatrix } as unknown as OemApi,
          realm: 'oem', base: '/oem-portal', permissions: new Set(), userId: 5, queryScope: ['portal', 5],
        }}>
          <PortalContactsPage />
        </OemProvider>
      </MemoryRouter>,
    )
    expect(await screen.findByRole('tab', { name: '总表' })).toBeInTheDocument()
    expect(screen.getAllByRole('table')).toHaveLength(2)
    await user.dblClick(screen.getByText('窗口甲'))
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
  })

  it('lets the vendor set its own project name and saves it with the row version', async () => {
    const user = userEvent.setup()
    const contactMatrix = vi.fn<OemApi['contactMatrix']>().mockResolvedValue(sheet)
    const saveContactVendorProject = vi.fn<OemApi['saveContactVendorProject']>().mockResolvedValue({
      ...sheet, rows: [sheet.rows[0], { ...sheet.rows[1], vendorProject: 'Mech', version: 3 }],
    })

    render(
      <MemoryRouter>
        <OemProvider value={{
          api: { contactMatrix, saveContactVendorProject } as unknown as OemApi,
          realm: 'oem', base: '/oem-portal', permissions: new Set(), userId: 5, queryScope: ['portal', 5],
        }}>
          <PortalContactsPage />
        </OemProvider>
      </MemoryRouter>,
    )

    await user.dblClick(await screen.findByText('机构'))
    const box = screen.getByRole('textbox', { name: '项目名' })
    await user.clear(box)
    await user.type(box, 'Mech{Enter}')
    await waitFor(() => expect(saveContactVendorProject).toHaveBeenCalledWith([{ rowId: 2, expectedVersion: 2 }], 'Mech'))
    expect(await screen.findByText('Mech')).toBeInTheDocument()
  })
})
