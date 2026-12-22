import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router-dom'
import { describe, expect, it, vi } from 'vitest'
import type { OemApi } from '../../oem/api/OemApi'
import { OemProvider } from '../../oem/OemContext'
import PortalContactsPage from '../../oem/pages/PortalContactsPage'
import type { ApiResponses } from '../../api/types'
import * as downloads from '../../utils/saveBlob'

const cell = (columnId: number, text: string, mergeUp = false) => ({ columnId, text, mergeUp, mergeLeft: false })
const sheet: ApiResponses['GET /oem/contacts'] = {
  vendorName: '甲厂商', headerNote: '', vendorHeaderNote: '', version: 3, rows: [],
  departments: [{
    id: 3, name: '电控', version: 4, internalTitle: '迅得研发窗口', vendorTitle: '甲厂商窗口', headerNote: '我司说明：周主管', vendorHeaderNote: '网址：http://example.invalid',
    orgId: null, canManage: false,
    internalColumns: [{ id: 1, name: '项目', kind: 'project', sortNo: 10 }, { id: 2, name: '窗口', kind: 'people', sortNo: 20 }, { id: 5, name: '串接工作', kind: 'text', sortNo: 50 }],
    vendorColumns: [{ id: 9, name: '厂商项目名', kind: 'vendorProject', sortNo: 10 }],
    rows: [
      { id: 1, version: 7, cells: [cell(1, '电控'), cell(2, '窗口甲\n电话：13800000001\n微信：wx_a'), cell(5, '1.先对图\n2.再试做'), cell(9, 'E-Ctrl')] },
      { id: 2, version: 2, cells: [cell(1, '机构'), cell(2, ''), cell(5, '1.先对图\n2.再试做', true), cell(9, 'Mech')] },
    ],
  }],
}

describe('PortalContactsPage', () => {
  it.each([true, false])('厂商粘贴多个项目名，同值合并为一批，失败时停止并刷新（中途失败 %s）', async (failure) => {
    const dto = {
      ...sheet, departments: [{
        id: 3, name: '电控', version: 4, internalTitle: '迅得', vendorTitle: '甲厂商', headerNote: '', vendorHeaderNote: '',
        internalColumns: [{ id: 1, name: '项目', kind: 'project', sortNo: 10 }],
        vendorColumns: [{ id: 9, name: '厂商项目名', kind: 'vendorProject', sortNo: 10 }],
        orgId: null, canManage: false,
        rows: ['One', 'One', 'Two', 'Three'].map((text, index) => ({
          id: 11 + index, version: 3 + index, cells: [{ columnId: 9, text, mergeUp: index === 1, mergeLeft: false }],
        })),
      }],
    }
    const contactMatrix = vi.fn<OemApi['contactMatrix']>().mockResolvedValue(dto)
    const saveContactVendorProject = vi.fn<OemApi['saveContactVendorProject']>().mockResolvedValue(dto)
    if (failure) saveContactVendorProject.mockResolvedValueOnce(dto).mockRejectedValueOnce(new Error('冲突'))
    render(<MemoryRouter><OemProvider value={{
      api: { contactMatrix, saveContactVendorProject } as unknown as OemApi,
      realm: 'oem', base: '/oem-portal', permissions: new Set(), userId: 5, queryScope: ['portal', 5],
    }}><PortalContactsPage /></OemProvider></MemoryRouter>)
    const cell = await screen.findByText('One')
    fireEvent.mouseDown(cell, { button: 0 })
    fireEvent.paste(cell.closest('.contact-sheet-scroll')!, { clipboardData: { getData: () => 'A\nA\nB\nC\n越界' } })
    expect(saveContactVendorProject).not.toHaveBeenCalled()
    fireEvent.paste(cell.closest('.contact-sheet-scroll')!, { clipboardData: { getData: () => 'A\nA\nB\nC' } })
    await waitFor(() => expect(saveContactVendorProject).toHaveBeenCalledTimes(failure ? 2 : 3))
    expect(saveContactVendorProject).toHaveBeenNthCalledWith(1, [{ rowId: 11, expectedVersion: 3 }, { rowId: 12, expectedVersion: 4 }], 'A', 9)
    expect(saveContactVendorProject).toHaveBeenNthCalledWith(2, [{ rowId: 13, expectedVersion: 5 }], 'B', 9)
    if (failure) {
      expect(contactMatrix).toHaveBeenCalledTimes(2)
      expect(await screen.findByText(/已保存 2 行/)).toBeVisible()
    } else {
      expect(saveContactVendorProject).toHaveBeenNthCalledWith(3, [{ rowId: 14, expectedVersion: 6 }], 'C', 9)
    }
  })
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
    expect(screen.getByText('E-Ctrl')).toBeInTheDocument()
    expect(screen.getByText('机构')).toBeInTheDocument()
    expect(screen.getByText('甲厂商窗口')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /新增|编辑|删除|复制/ })).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: '导出 Excel' }))
    expect(contactMatrixExport).toHaveBeenCalledTimes(1)
    await waitFor(() => expect(save).toHaveBeenCalledWith(blob, expect.stringMatching(/^对接联络表_\d{8}\.xlsx$/)))
    save.mockRestore()
  })

  it('lets the vendor rewrite the header note and saves it with the department version', async () => {
    const user = userEvent.setup()
    const contactMatrix = vi.fn<OemApi['contactMatrix']>().mockResolvedValue(sheet)
    const saveContactHeaderNote = vi.fn<OemApi['saveContactHeaderNote']>().mockResolvedValue({ ...sheet, departments: [{ ...sheet.departments[0], vendorHeaderNote: '网址：http://new.invalid', version: 5 }] })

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
    await waitFor(() => expect(saveContactHeaderNote).toHaveBeenCalledWith('网址：http://new.invalid', 4, 3))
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
        rows: [{ id: 11, version: 2, cells: [{ columnId: 1, text: 'BOM', mergeUp: false, mergeLeft: false }, { columnId: 2, text: '窗口甲\n电话：13800000001', mergeUp: false, mergeLeft: false }, { columnId: 9, text: 'E-Ctrl', mergeUp: false, mergeLeft: false }, { columnId: 10, text: '厂商窗口', mergeUp: false, mergeLeft: false }] }],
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
    expect(await screen.findAllByRole('table')).toHaveLength(2)
    await user.dblClick(screen.getByText('窗口甲'))
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
  })

  it('lets the vendor set its own project name and saves it with the row version', async () => {
    const user = userEvent.setup()
    const contactMatrix = vi.fn<OemApi['contactMatrix']>().mockResolvedValue(sheet)
    const saveContactVendorProject = vi.fn<OemApi['saveContactVendorProject']>().mockResolvedValue({
      ...sheet, departments: [{ ...sheet.departments[0], rows: [sheet.departments[0].rows[0], { id: 2, version: 3, cells: [cell(1, '机构'), cell(9, 'Mech-2')] }] }],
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

    await user.dblClick(await screen.findByText('Mech'))
    const box = screen.getByRole('textbox', { name: '厂商项目名' })
    await user.clear(box)
    await user.type(box, 'Mech-2')
    fireEvent.blur(box)
    await waitFor(() => expect(saveContactVendorProject).toHaveBeenCalledWith([{ rowId: 2, expectedVersion: 2 }], 'Mech-2', 9))
    expect(await screen.findByText('Mech-2')).toBeInTheDocument()
  })
})
