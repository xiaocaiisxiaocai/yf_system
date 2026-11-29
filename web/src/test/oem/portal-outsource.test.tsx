import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import axios from 'axios'
import { MemoryRouter } from 'react-router-dom'
import { describe, expect, it, vi } from 'vitest'

import { OemApi } from '../../oem/api/OemApi'
import { OemProvider } from '../../oem/OemContext'
import PortalOutsourcePage from '../../oem/pages/PortalOutsourcePage'
import * as downloads from '../../utils/saveBlob'

const columns = [
  { key: 'serialNo', title: '序号' }, { key: 'outsourceDate', title: '外发日期' }, { key: 'status', title: '状态' },
  { key: 'workOrderNo', title: '工令' }, { key: 'files', title: '档案' }, { key: 'customer', title: '客户' }, { key: 'remark', title: '备注' },
]
const row = (id: number, no: string, status: string, label: string) => ({
  id, status, closed: false, fileCount: 0, purgedFileCount: 0,
  values: { serialNo: String(id), outsourceDate: '2026-11-04', status: label, workOrderNo: no, customer: '超穎', remark: null },
})
const page = (list: ReturnType<typeof row>[]) => ({ columns, list, total: list.length, page: 1, pageSize: 100 })

function renderPortal(api: Pick<OemApi, 'outsourceItems'> & Partial<Pick<OemApi, 'outsourceExport'>>) {
  return render(
    <MemoryRouter>
      <OemProvider value={{
        api: api as OemApi, realm: 'oem', base: '/oem-portal', permissions: new Set(), userId: 9, queryScope: ['portal', 9],
      }}>
        <PortalOutsourcePage />
      </OemProvider>
    </MemoryRouter>,
  )
}

describe('ODM/OEMA 门户外发工令', () => {
  it('显示本厂商的记录，按状态着色，可搜索和显示已完成', async () => {
    const user = userEvent.setup()
    const first = row(69, 'A1', 'NORMAL', '正常')
    const second = row(71, 'A2', 'PAUSED', '暂停')
    const last = row(204, 'Z1', 'NORMAL', '正常')
    const outsourceItems = vi.fn<OemApi['outsourceItems']>().mockImplementation(async (params) => {
      if (params.keyword) return page([second])
      if (params.page === 2) return { ...page([last]), total: 101, page: 2 }
      return { ...page([first, second]), total: 101 }
    })
    const exportFile = new Blob(['filtered file'])
    const outsourceExport = vi.fn<OemApi['outsourceExport']>().mockResolvedValue(exportFile)
    const save = vi.spyOn(downloads, 'saveBlob').mockImplementation(() => undefined)
    renderPortal({ outsourceItems, outsourceExport })
    const paused = (await screen.findByText('A2')).closest('tr')!
    expect(paused).toHaveClass('outsource-row--paused')
    expect(paused.cells[0]).toHaveTextContent(/^2$/)
    expect(within(paused).getByText('暂停')).toBeInTheDocument()
    expect(screen.getByText('A1').closest('tr')).toHaveClass('outsource-row--normal')
    expect(screen.getAllByRole('columnheader').map((header) => header.textContent)).toEqual(
      ['序号', '外发日期', '状态', '工令', '档案', '客户', '备注'])
    expect(screen.queryByRole('button', { name: /编辑|删除|发送|转迅得电控|撤回/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('textbox', { name: '签名' })).not.toBeInTheDocument()
    expect(outsourceItems).toHaveBeenLastCalledWith({ page: 1, pageSize: 100, keyword: '', includeClosed: false })

    await user.click(screen.getByText('2', { selector: '.arco-pagination-item' }))
    expect((await screen.findByText('Z1')).closest('tr')!.cells[0]).toHaveTextContent(/^101$/)
    const search = screen.getByPlaceholderText('工令、客户或机型')
    await user.type(search, 'A2')
    // Arco reads keyCode 13 for Enter, which user-event does not set in jsdom.
    fireEvent.keyDown(search, { key: 'Enter', code: 'Enter', keyCode: 13, charCode: 13, which: 13 })
    await waitFor(() => expect(outsourceItems).toHaveBeenLastCalledWith({ page: 1, pageSize: 100, keyword: 'A2', includeClosed: false }))
    expect((await screen.findByText('A2')).closest('tr')!.cells[0]).toHaveTextContent(/^1$/)
    await user.click(screen.getByText('显示已完成'))
    await waitFor(() => expect(outsourceItems).toHaveBeenLastCalledWith({ page: 1, pageSize: 100, keyword: 'A2', includeClosed: true }))
    await user.click(screen.getByRole('button', { name: '导出' }))
    expect(outsourceExport).toHaveBeenCalledExactlyOnceWith({ keyword: 'A2', includeClosed: true })
    await waitFor(() => expect(save).toHaveBeenCalledWith(exportFile, expect.stringMatching(/\.xlsx$/)))
    save.mockRestore()
  })

  it('vendor portal shows the column and loads from the vendor endpoint', async () => {
    const user = userEvent.setup()
    const vendorRow = { ...row(17, 'A17', 'NORMAL', '正常'), fileCount: 1 }
    const file = { fileId: 81, transferId: 19, name: '厂商图纸.pdf', sizeBytes: 2048, direction: 'OEM_TO_INTERNAL',
      vendorName: '本厂商', sentAt: '2026-11-24T01:30:00Z', state: 'AVAILABLE' }
    const portalHttp = axios.create()
    const get = vi.spyOn(portalHttp, 'get').mockResolvedValueOnce({ data: {
      ...page([vendorRow]), columns: [...columns, { key: 'electricalHandoff', title: '转迅得研发电控设计' }],
    } })
      .mockResolvedValueOnce({ data: { canOpen: true, files: [file] } })
    renderPortal(new OemApi(portalHttp))

    const header = await screen.findByRole('columnheader', { name: /^档案/ })
    expect(screen.queryByRole('columnheader', { name: /转迅得研发电控设计/ })).not.toBeInTheDocument()
    expect(header.previousElementSibling).toHaveTextContent('工令')
    expect(header).not.toHaveClass('arco-table-col-fixed-left')
    expect(get).toHaveBeenCalledTimes(1)
    await user.click(screen.getByRole('button', { name: '档案：1 个文件' }))
    expect(get).toHaveBeenNthCalledWith(2, '/oem/outsource-items/17/files', { params: undefined })
    const fileRow = within((await screen.findByText(file.name)).closest('li')!)
    expect(fileRow.getByText('厂商发来')).toBeInTheDocument()
    expect(fileRow.getByText(file.vendorName)).toBeInTheDocument()
    expect(fileRow.getByRole('button', { name: `预览 ${file.name}` })).toBeEnabled()
    expect(fileRow.getByRole('button', { name: `下载 ${file.name}` })).toBeEnabled()
  })
})
