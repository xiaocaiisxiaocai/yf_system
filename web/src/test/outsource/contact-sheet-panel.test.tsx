import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import http from '../../api/client'
import ContactSheetPanel from '../../outsource/contactSheet/ContactSheetPanel'

const person = (id: number, name: string) => ({ personId: id, kind: 'PERSON', name, phone: '1380000000' + id, email: null, wechat: null, scopeType: 'INTERNAL', status: 'ACTIVE' })
const row = (id: number, project: string) => ({
  id, sortNo: id * 10, project, internalNote: '内部', groupChat: '', remark: '', version: 1, mergeUp: 0,
  internalWindow: [person(1, '窗口甲')], internalManager: [], vendorWindow: [], vendorManager: [],
})
const sheet = (rows = [row(1, '电控'), row(2, '机构')]) => ({ vendorId: 7, vendorName: '甲厂商', handoffText: '串接说明', handoffVersion: 1, headerNote: '网址：http://example.invalid', rows, canManage: true })

function mockGet(rows = [row(1, '电控'), row(2, '机构')]) {
  vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
    if (url.endsWith('/sheet')) return { data: sheet(rows) }
    return { data: { people: [], vendors: [{ id: 7, name: '甲厂商', status: 'ACTIVE' }, { id: 8, name: '乙厂商', status: 'ACTIVE' }] } }
  })
}

describe('ContactSheetPanel', () => {
  afterEach(() => { vi.restoreAllMocks() })

  it('read-only users see the sheet without edit actions', async () => {
    mockGet()
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage={false} />)
    expect(await screen.findByText('串接说明')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '新增项目' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: '导出联络表' })).toBeInTheDocument()
  })

  it('managers reorder rows through the order endpoint', async () => {
    mockGet()
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByText('串接说明')
    await user.click(screen.getAllByTitle('行操作')[0])
    await user.click(await screen.findByRole('menuitem', { name: '下移' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/contacts/vendors/7/rows/order', { rowIds: [2, 1] }))
  })

  it('shows the header note and lets managers edit a cell in place', async () => {
    mockGet()
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    expect(await screen.findByText('网址：http://example.invalid')).toBeInTheDocument()
    await user.dblClick(screen.getByText('电控'))
    const editor = screen.getAllByRole('textbox').find((el) => el.tagName === 'TEXTAREA')!
    await user.clear(editor)
    await user.type(editor, '电控二期{Enter}')
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', {
      edits: [{ rowId: 1, expectedVersion: 1, field: 'project', text: '电控二期' }],
    }))
  })

  it('pastes copied cells into the selected cell and keeps the header note editable', async () => {
    mockGet()
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sheet() })
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: sheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByText('串接说明')
    await user.click(screen.getByText('机构'))
    fireEvent.paste(screen.getByRole('table', { name: '对接联络表' }).parentElement!, { clipboardData: { getData: () => '机构二\t新群\n' } })
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', {
      edits: [
        { rowId: 2, expectedVersion: 1, field: 'project', text: '机构二' },
        { rowId: 2, expectedVersion: 1, field: 'internalWindow', text: '新群' },
      ],
    }))
    await user.dblClick(screen.getByText('网址：http://example.invalid'))
    const note = screen.getAllByRole('textbox').find((el) => el.tagName === 'TEXTAREA')!
    await user.clear(note)
    await user.type(note, '新说明')
    fireEvent.blur(note)
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/contacts/vendors/7/header-note', { headerNote: '新说明', expectedVersion: 1 }))
  })

  it('adds a row by typing a project name in the last blank row', async () => {
    mockGet()
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByText('串接说明')
    await user.type(screen.getByRole('textbox', { name: '新增项目' }), '新项目{Enter}')
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/rows', expect.objectContaining({ project: '新项目' })))
  })

  it('adds rows first when pasted cells run past the last row', async () => {
    mockGet()
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sheet([row(1, '电控'), row(2, '机构'), row(3, '新增甲')]) })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByText('串接说明')
    await user.click(screen.getByText('机构'))
    fireEvent.paste(screen.getByRole('table', { name: '对接联络表' }).parentElement!, { clipboardData: { getData: () => '机构\t\n新增甲\t\n' } })
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/rows', expect.objectContaining({ project: '新增甲' })))
  })
})
