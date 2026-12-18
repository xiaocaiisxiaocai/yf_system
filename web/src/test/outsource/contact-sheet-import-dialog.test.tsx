import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import * as XLSX from 'xlsx'
import http from '../../api/client'
import ContactSheetImportDialog from '../../outsource/contactSheet/sheetImport'

const HEADERS = ['项目', '窗口', '主管', '群聊名', '串接工作', '', '厂商项目名', '窗口', '主管', '备注']
const workbookFile = () => {
  const workbook = XLSX.utils.book_new()
  for (const name of ['电控', '机构']) {
    XLSX.utils.book_append_sheet(workbook, XLSX.utils.aoa_to_sheet([
      ['迅得窗口', '', '', '', '', '', '厂商窗口', '', '', ''], HEADERS,
      ['表头说明：', '', '', '', '', '', '表头说明：', '', '', ''],
      [`${name}项目`, '曹士兰\n电话：15900000009', '', '', '', '', '', '', '', ''],
    ]), name)
  }
  return new File([XLSX.write(workbook, { type: 'array', bookType: 'xlsx' }) as ArrayBuffer], '对接联络表_厂商甲.xlsx')
}

afterEach(() => vi.restoreAllMocks())

type SentSheets = { sheets: { name: string }[] }
/** Every sheet the preview is sent comes back READY, numbered from 1 in the order sent. */
const readyPreview = (body: SentSheets) => ({ data: {
  ready: body.sheets.length, skipped: 0, invalid: 0,
  rows: body.sheets.map((sheet, index) => ({ rowNumber: index + 1, project: sheet.name, status: 'READY', message: null, detail: '' })),
} })

describe('ContactSheetImportDialog', () => {
  it('previews and imports department sheets, sending only the departments the preview accepted', async () => {
    const user = userEvent.setup()
    const post = vi.spyOn(http, 'post').mockImplementation(async (url: string) => url.endsWith('/import/preview')
      ? { data: { ready: 1, skipped: 0, invalid: 1, rows: [
        { rowNumber: 1, project: '电控', status: 'READY', message: null, detail: '' },
        { rowNumber: 2, project: '机构', status: 'INVALID', message: '没有这个部门的修改权限', detail: '' },
      ] } } as never
      : { data: { created: 1, updated: 0, skipped: 0, failed: 0, rows: [] } } as never)
    const onImported = vi.fn()
    render(<ContactSheetImportDialog vendorId={7} onClose={vi.fn()} onImported={onImported} />)

    await user.upload(screen.getByLabelText('选择 Excel 文件'), workbookFile())

    expect(await screen.findByText('没有这个部门的修改权限')).toBeInTheDocument()
    const [previewUrl, previewBody] = post.mock.calls[0] as [string, { sheets: { name: string; headers: string[]; rows: string[][] }[] }]
    expect(previewUrl).toBe('/outsource/contacts/vendors/7/import/preview')
    expect(previewBody).not.toHaveProperty('rows')
    expect(previewBody.sheets.map((sheet) => sheet.name)).toEqual(['电控', '机构'])
    expect(previewBody.sheets[0].headers).toEqual(HEADERS)
    expect(previewBody.sheets[0].rows).toEqual([['电控项目', '曹士兰\n电话：15900000009', '', '', '', '', '', '', '', '']])

    await user.click(screen.getByRole('button', { name: '确认导入' }))

    await waitFor(() => expect(post).toHaveBeenCalledTimes(2))
    const [importUrl, importBody] = post.mock.calls[1] as [string, { sheets: { name: string }[] }]
    expect(importUrl).toBe('/outsource/contacts/vendors/7/import')
    expect(importBody.sheets.map((sheet) => sheet.name)).toEqual(['电控'])
    expect(onImported).toHaveBeenCalled()
    // The refused department keeps the dialog open with its reason.
    expect(await screen.findByText('已导入')).toBeInTheDocument()
    expect(screen.getByText('没有这个部门的修改权限')).toBeInTheDocument()
  })

  it('imports only the departments left ticked and never sends the others to the server', async () => {
    const user = userEvent.setup()
    const post = vi.spyOn(http, 'post').mockImplementation(async (url: string, body?: unknown) => url.endsWith('/import/preview')
      ? readyPreview(body as SentSheets) as never
      : { data: { created: 1, updated: 0, skipped: 0, failed: 0, rows: [] } } as never)
    const sent = (call: number) => (post.mock.calls[call][1] as SentSheets).sheets.map((sheet) => sheet.name)
    const onClose = vi.fn()
    render(<ContactSheetImportDialog vendorId={7} onClose={onClose} onImported={vi.fn()} />)

    await user.upload(screen.getByLabelText('选择 Excel 文件'), workbookFile())
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1))
    expect(sent(0)).toEqual(['电控', '机构'])
    expect(screen.getByRole('checkbox', { name: '电控' })).toBeChecked()
    expect(screen.getByRole('checkbox', { name: '机构' })).toBeChecked()

    // Only 机构: the same file is previewed again with that sheet alone; 电控 is shown as not imported.
    await user.click(screen.getByRole('checkbox', { name: '电控' }))
    expect(await screen.findByText('未勾选，不导入')).toBeInTheDocument()
    expect(post).toHaveBeenCalledTimes(2)
    expect(sent(1)).toEqual(['机构'])

    // Nothing ticked: nothing to preview on the server and nothing to confirm.
    await user.click(screen.getByRole('checkbox', { name: '机构' }))
    await waitFor(() => expect(screen.getAllByText('未勾选，不导入')).toHaveLength(2))
    expect(post).toHaveBeenCalledTimes(2)
    expect(screen.getByRole('button', { name: '确认导入' })).toBeDisabled()

    await user.click(screen.getByRole('checkbox', { name: '机构' }))
    await waitFor(() => expect(post).toHaveBeenCalledTimes(3))
    await waitFor(() => expect(screen.getByRole('button', { name: '确认导入' })).toBeEnabled())
    await user.click(screen.getByRole('button', { name: '确认导入' }))

    await waitFor(() => expect(post).toHaveBeenCalledTimes(4))
    expect(post.mock.calls[3][0]).toBe('/outsource/contacts/vendors/7/import')
    expect(sent(3)).toEqual(['机构'])
    await waitFor(() => expect(onClose).toHaveBeenCalled())
  })
})
