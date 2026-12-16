import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import http from '../../api/client'
import ContactSheetPanel from '../../outsource/contactSheet/ContactSheetPanel'
import ContactSheetSides from '../../outsource/contactSheet/ContactSheetSides'
import { useAuth } from '../../store/auth'

const row = (id: number, project: string) => ({
  id, sortNo: id * 10, project, internalNote: '内部', groupChat: '', remark: '', version: 1, mergeUp: 0,
  internalWindow: '窗口甲\n电话：13800000001', internalManager: '', vendorWindow: '', vendorManager: '', handoff: '串接说明',
})
const sheet = (rows = [row(1, '电控'), { ...row(2, '机构'), mergeUp: 512 }]) => ({ vendorId: 7, vendorName: '甲厂商', version: 1, headerNote: '网址：http://example.invalid', rows, canManage: true })

function sideSheet() {
  return {
    vendorId: 7, vendorName: '甲厂商', version: 1, headerNote: '', vendorHeaderNote: '', canManage: true, rows: [],
    departments: [{
      id: 3, orgId: 30, canManage: true, name: '电控', version: 4, internalTitle: '迅得研发窗口', vendorTitle: '甲厂商窗口', headerNote: '', vendorHeaderNote: '',
      internalColumns: [{ id: 1, name: '项目', kind: 'project', sortNo: 10 }, { id: 2, name: '群聊名', kind: 'text', sortNo: 20 }],
      vendorColumns: [{ id: 9, name: '厂商项目名', kind: 'vendorProject', sortNo: 10 }],
      rows: [
        { id: 11, version: 3, cells: [{ columnId: 1, text: 'BOM', mergeUp: false, mergeLeft: false }, { columnId: 2, text: '甲群', mergeUp: false, mergeLeft: false }, { columnId: 9, text: '', mergeUp: false, mergeLeft: false }] },
        { id: 12, version: 4, cells: [{ columnId: 1, text: '机构', mergeUp: false, mergeLeft: false }, { columnId: 2, text: '乙群', mergeUp: false, mergeLeft: false }, { columnId: 9, text: '', mergeUp: false, mergeLeft: false }] },
      ],
    }],
  }
}

function mockGet(rows = [row(1, '电控'), row(2, '机构')]) {
  vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
    if (url.endsWith('/sheet')) return { data: sheet(rows) }
    return { data: [{ id: 7, name: '甲厂商', status: 'ACTIVE' }, { id: 8, name: '乙厂商', status: 'ACTIVE' }] }
  })
}

describe('ContactSheetPanel', () => {
  afterEach(() => { vi.restoreAllMocks(); useAuth.setState({ user: null }) })

  it.each(['编辑', '粘贴', '清空'])('合并格%s时把所有成员的版本和相同内容放入一次请求', async (action) => {
    const { departments } = sideSheet()
    departments[0].rows[1].cells[1] = { columnId: 2, text: '甲群', mergeUp: true, mergeLeft: false }
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    vi.spyOn(http, 'get').mockResolvedValue({ data: [] })
    render(<ContactSheetSides vendorId={7} vendorName="甲厂商" departments={departments} canManage />)
    const cell = screen.getByText('甲群')
    const grid = cell.closest('.contact-sheet-scroll')!
    const text = action === '清空' ? '' : '新群'
    fireEvent.mouseDown(cell, { button: 0 })
    if (action === '编辑') {
      fireEvent.doubleClick(cell)
      const input = screen.getByRole('textbox', { name: '群聊名' })
      fireEvent.change(input, { target: { value: text } })
      fireEvent.blur(input)
    } else if (action === '粘贴') {
      fireEvent.paste(grid, { clipboardData: { getData: () => '新群\n' } })
    } else {
      fireEvent.keyDown(grid, { key: 'Delete' })
    }
    expect(post).toHaveBeenCalledTimes(1)
    expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', { edits: [
      { rowId: 11, expectedVersion: 3, columnId: 2, text, merge: false },
      { rowId: 12, expectedVersion: 4, columnId: 2, text, merge: true },
    ] })
  })

  it('拒绝把不同值静默写入同一合并格，重复值只发送一次', () => {
    const { departments } = sideSheet()
    departments[0].rows[1].cells[1] = { columnId: 2, text: '甲群', mergeUp: true, mergeLeft: false }
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    vi.spyOn(http, 'get').mockResolvedValue({ data: [] })
    render(<ContactSheetSides vendorId={7} vendorName="甲厂商" departments={departments} canManage />)
    const cell = screen.getByText('甲群')
    const grid = cell.closest('.contact-sheet-scroll')!
    fireEvent.mouseDown(cell, { button: 0 })
    fireEvent.paste(grid, { clipboardData: { getData: () => '新群\n不同群' } })
    expect(post).not.toHaveBeenCalled()
    fireEvent.paste(grid, { clipboardData: { getData: () => '新群\n新群' } })
    expect(post).toHaveBeenCalledTimes(1)
    expect(post.mock.calls[0][1]).toEqual({ edits: [
      { rowId: 11, expectedVersion: 3, columnId: 2, text: '新群', merge: false },
      { rowId: 12, expectedVersion: 4, columnId: 2, text: '新群', merge: true },
    ] })
  })

  it('切部门和删行后，原选区不能用于复制、粘贴或清除', () => {
    const [first] = sideSheet().departments
    const second = { ...first, id: 5, name: '设计', rows: first.rows.slice(0, 1) }
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    vi.spyOn(http, 'get').mockResolvedValue({ data: [] })
    const show = (dept: typeof first) => <ContactSheetSides vendorId={7} vendorName="甲厂商" departments={[dept, second]} canManage />
    const { rerender } = render(show(first))
    const checkEmpty = () => {
      const grid = screen.getByText('BOM').closest('.contact-sheet-scroll')!
      const setData = vi.fn()
      fireEvent.copy(grid, { clipboardData: { setData } })
      fireEvent.paste(grid, { clipboardData: { getData: () => '误改' } })
      fireEvent.keyDown(grid, { key: 'Delete' })
      expect(setData).not.toHaveBeenCalled()
      expect(post).not.toHaveBeenCalled()
    }
    fireEvent.mouseDown(screen.getByText('乙群'), { button: 0 })
    fireEvent.click(screen.getByRole('tab', { name: '设计' }))
    checkEmpty()
    fireEvent.click(screen.getByRole('tab', { name: '电控' }))
    fireEvent.mouseDown(screen.getByText('甲群'), { button: 0 })
    rerender(show({ ...first, rows: first.rows.slice(0, 1) }))
    checkEmpty()
  })

  it.each([true, false])('只有管理员可整份替换，身份为管理员 %s', async (isSystemAdmin) => {
    useAuth.setState({ user: { id: 9, employeeNo: 'E09', realName: '维护员', email: '', userType: 'INTERNAL', supplierId: null, isSystemAdmin } })
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => ({ data: url.endsWith('/sheet') ? sideSheet() : [] }))
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    fireEvent.click(await screen.findByRole('button', { name: '复制到其他厂商' }))
    expect(await screen.findByText('只补没有的同名部门')).toBeVisible()
    expect(Boolean(screen.queryByText('整份替换'))).toBe(isSystemAdmin)
  })

  it('readers with export see the sheet without edit actions', async () => {
    useAuth.setState({ permissions: ['outsource:contact_view', 'outsource:contact_export'] })
    mockGet()
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage={false} />)
    expect((await screen.findAllByText('串接说明')).length).toBeGreaterThan(0)
    expect(screen.queryByRole('button', { name: '新增项目' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: '导出联络表' })).toBeInTheDocument()
  })

  it('managers reorder rows through the order endpoint', async () => {
    mockGet()
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findAllByText('串接说明')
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
    await screen.findAllByText('串接说明')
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
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/contacts/vendors/7/header-note', { headerNote: '新说明', expectedVersion: 1, vendorSide: false }))
  })

  it('keeps the vendor header note separate from ours', async () => {
    mockGet()
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: sheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findAllByText('串接说明')
    await user.dblClick(screen.getByText('双击填写（如网址、部门主管）'))
    const note = screen.getAllByRole('textbox').find((el) => el.tagName === 'TEXTAREA')!
    await user.type(note, '厂商说明')
    fireEvent.blur(note)
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/contacts/vendors/7/header-note', { headerNote: '厂商说明', expectedVersion: 1, vendorSide: true }))
  })

  it('adds a row by typing a project name in the last blank row', async () => {
    mockGet()
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findAllByText('串接说明')
    await user.type(screen.getByRole('textbox', { name: '新增项目' }), '新项目{Enter}')
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/rows', expect.objectContaining({ project: '新项目' })))
  })

  it('adds rows first when pasted cells run past the last row', async () => {
    mockGet()
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sheet([row(1, '电控'), row(2, '机构'), row(3, '新增甲')]) })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findAllByText('串接说明')
    await user.click(screen.getByText('机构'))
    fireEvent.paste(screen.getByRole('table', { name: '对接联络表' }).parentElement!, { clipboardData: { getData: () => '机构\t\n新增甲\t\n' } })
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/rows', expect.objectContaining({ project: '新增甲' })))
  })

  it('deletes several checked rows after one confirmation', async () => {
    mockGet()
    const del = vi.spyOn(http, 'delete').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findAllByText('串接说明')
    await user.click(screen.getByRole('checkbox', { name: '选择全部行' }))
    await user.click(screen.getByRole('button', { name: '删除所选（2）' }))
    await user.click(await screen.findByRole('button', { name: '删除' }))
    await waitFor(() => expect(del).toHaveBeenCalledTimes(2))
  })

  it('strips the quotes Excel puts around a multi-line cell when pasting into the editor', async () => {
    mockGet()
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findAllByText('串接说明')
    await user.dblClick(screen.getByText('机构'))
    const editor = screen.getAllByRole('textbox').find((el) => el.tagName === 'TEXTAREA')!
    await user.clear(editor)
    fireEvent.paste(editor, { clipboardData: { getData: () => '"程式标准化\n协助"\n' } })
    await user.keyboard('{Control>}{Enter}{/Control}')
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', {
      edits: [{ rowId: 2, expectedVersion: 1, field: 'project', text: '程式标准化\n协助' }],
    }))
  })

  it('starts empty until a department is added', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: {
        vendorId: 7, vendorName: '甲厂商', version: 0, headerNote: '', vendorHeaderNote: '', canManage: true, rows: [], departments: [],
      } }
      if (url.endsWith('/org-departments')) return { data: [{ id: 30, name: '电控' }] }
      return { data: [] }
    })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    expect(await screen.findByRole('button', { name: '新增部门' })).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: '电控' })).not.toBeInTheDocument()
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
    expect(screen.getByText('共 0 个项目')).toBeInTheDocument()
  })

  it('shows a department as two side tables and switches their layout', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: {
        vendorId: 7, vendorName: '甲厂商', version: 1, headerNote: '', vendorHeaderNote: '', canManage: true, rows: [],
        departments: [{
          id: 3, orgId: 30, canManage: true, name: '电控', version: 1, internalTitle: '迅得研发窗口', vendorTitle: '甲厂商窗口', headerNote: '', vendorHeaderNote: '',
          internalColumns: [{ id: 1, name: '项目', kind: 'project', sortNo: 10 }, { id: 2, name: '窗口', kind: 'people', sortNo: 20 }],
          vendorColumns: [{ id: 9, name: '厂商项目名', kind: 'vendorProject', sortNo: 10 }, { id: 10, name: '窗口', kind: 'people', sortNo: 20 }],
          rows: [{ id: 11, version: 1, cells: [{ columnId: 1, text: 'BOM', mergeUp: false, mergeLeft: false }, { columnId: 9, text: 'E-Ctrl', mergeUp: false, mergeLeft: false }] }],
        }],
      } }
      return { data: [] }
    })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    expect(await screen.findByRole('tab', { name: '电控' })).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: '总表' })).not.toBeInTheDocument()
    expect(screen.queryByRole('tablist', { name: '分侧' })).not.toBeInTheDocument()
    expect(screen.getAllByRole('table')).toHaveLength(2)
    expect(screen.getByText('厂商项目名')).toBeInTheDocument()
    const pair = screen.getAllByRole('table')[0].closest('.contact-sheet-pair')!
    expect(pair).not.toHaveClass('is-stacked')
    await user.click(screen.getByRole('button', { name: '上下' }))
    expect(pair).toHaveClass('is-stacked')
    expect(window.localStorage.getItem('yf:contact-sheet-layout')).toBe('column')
    await user.click(screen.getByRole('button', { name: '左右' }))
    expect(pair).not.toHaveClass('is-stacked')
    const handle = screen.getByRole('separator', { name: '调整厂商项目名列宽' })
    fireEvent.mouseDown(handle, { clientX: 100 })
    fireEvent.mouseMove(window, { clientX: 300 })
    fireEvent.mouseUp(window)
    expect(handle.closest('th')).toHaveStyle({ width: '200px' })
    expect(JSON.parse(window.localStorage.getItem('yf:contact-sheet-column-widths')!)).toEqual({ 9: 200 })
    fireEvent.doubleClick(handle)
    expect(handle.closest('th')).not.toHaveStyle({ width: '200px' })
    const headers = screen.getByRole('table', { name: '迅得联络表' }).querySelectorAll('th')
    expect(headers[headers.length - 1].querySelector('button')).toHaveAccessibleName('新增列')
  })

  it('moves a column within its own side', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: {
        vendorId: 7, vendorName: '甲厂商', version: 1, headerNote: '', vendorHeaderNote: '', canManage: true, rows: [],
        departments: [{
          id: 3, orgId: 30, canManage: true, name: '电控', version: 4, internalTitle: '迅得研发窗口', vendorTitle: '甲厂商窗口', headerNote: '', vendorHeaderNote: '',
          internalColumns: [{ id: 1, name: '项目', kind: 'project', sortNo: 10 }, { id: 2, name: '窗口', kind: 'people', sortNo: 20 }],
          vendorColumns: [{ id: 9, name: '厂商项目名', kind: 'vendorProject', sortNo: 10 }],
          rows: [{ id: 11, version: 1, cells: [{ columnId: 1, text: 'BOM', mergeUp: false, mergeLeft: false }] }],
        }],
      } }
      return { data: [{ id: 7, name: '甲厂商', status: 'ACTIVE' }] }
    })
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    await user.click(screen.getByRole('button', { name: '窗口列操作' }))
    await user.click(await screen.findByRole('menuitem', { name: '左移' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/contacts/vendors/7/departments/3/columns/order', {
      side: 'INTERNAL', columnIds: [2, 1], expectedVersion: 4,
    }))
  })

  it('saves a cell on the department sheet by column', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: {
        vendorId: 7, vendorName: '甲厂商', version: 1, headerNote: '', vendorHeaderNote: '', canManage: true, rows: [],
        departments: [{
          id: 3, orgId: 30, canManage: true, name: '电控', version: 1, internalTitle: '迅得研发窗口', vendorTitle: '甲厂商窗口', headerNote: '', vendorHeaderNote: '',
          internalColumns: [{ id: 1, name: '项目', kind: 'project', sortNo: 10 }],
          vendorColumns: [{ id: 9, name: '厂商项目名', kind: 'vendorProject', sortNo: 10 }],
          rows: [{ id: 11, version: 3, cells: [{ columnId: 1, text: 'BOM', mergeUp: false, mergeLeft: false }, { columnId: 9, text: '', mergeUp: false, mergeLeft: false }] }],
        }],
      } }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await user.dblClick(await screen.findByText('BOM'))
    const editor = screen.getByRole('textbox', { name: '项目' })
    await user.clear(editor)
    await user.type(editor, '电控二期{Enter}')
    fireEvent.blur(editor)
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', {
      edits: [{ rowId: 11, columnId: 1, expectedVersion: 3, text: '电控二期' }],
    }))
  })

  it('renames a column from its header menu and moves the selection with the arrow keys', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: sideSheet() }
      return { data: [] }
    })
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    await user.click(screen.getByRole('button', { name: '群聊名列操作' }))
    await user.click(await screen.findByRole('menuitem', { name: '改名' }))
    const name = screen.getByRole('textbox', { name: '列名' })
    expect(name).toHaveValue('群聊名')
    await user.clear(name)
    await user.type(name, '群名')
    fireEvent.blur(name)
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/contacts/vendors/7/columns/2', {
      name: '群名', expectedVersion: 4,
    }))

    await user.click(screen.getByText('BOM'))
    expect(screen.getByText('BOM').closest('td')).toHaveClass('is-active')
    fireEvent.keyDown(screen.getByText('BOM').closest('.contact-sheet-scroll')!, { key: 'ArrowRight' })
    expect(screen.getByText('甲群').closest('td')).toHaveClass('is-active')
    expect(screen.getByText('BOM').closest('td')).not.toHaveClass('is-active')
  })

  it('copies, cuts, merges and splits the selected department cells', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: sideSheet() }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    await user.click(screen.getByText('甲群'))
    const scroll = screen.getByText('甲群').closest('.contact-sheet-scroll')!
    const copied = new Map<string, string>()
    fireEvent.copy(scroll, { clipboardData: { setData: (type: string, value: string) => copied.set(type, value), getData: (type: string) => copied.get(type) ?? '' } })
    expect(copied.get('text/plain')).toBe('甲群')

    fireEvent.cut(scroll, { clipboardData: { setData: (type: string, value: string) => copied.set(type, value), getData: (type: string) => copied.get(type) ?? '' } })
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', {
      edits: [{ rowId: 11, columnId: 2, expectedVersion: 3, text: '' }],
    }))

    await user.click(screen.getByText('甲群'))
    await user.keyboard('{Shift>}')
    await user.click(screen.getByText('乙群'))
    await user.keyboard('{/Shift}')
    fireEvent.contextMenu(screen.getByText('乙群'))
    await user.click(await screen.findByRole('menuitem', { name: '合并单元格' }))
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', {
      edits: [{ rowId: 12, columnId: 2, expectedVersion: 4, text: '甲群', merge: true }],
    }))
  })

  it('merges a selection that spans two columns and two rows into one block', async () => {
    const data = sideSheet()
    const department = data.departments[0]
    department.internalColumns = [{ id: 1, name: '项目', kind: 'project', sortNo: 10 }, { id: 2, name: '甲列', kind: 'text', sortNo: 20 }, { id: 3, name: '乙列', kind: 'text', sortNo: 30 }]
    const plain = (columnId: number, text: string) => ({ columnId, text, mergeUp: false, mergeLeft: false })
    department.rows = [
      { id: 11, version: 3, cells: [plain(1, 'BOM'), plain(2, '甲一'), plain(3, '乙一'), plain(9, '')] },
      { id: 12, version: 4, cells: [plain(1, '机构'), plain(2, '甲二'), plain(3, '乙二'), plain(9, '')] },
    ]
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    await user.click(screen.getByText('甲一'))
    await user.keyboard('{Shift>}')
    await user.click(screen.getByText('乙二'))
    await user.keyboard('{/Shift}')
    fireEvent.contextMenu(screen.getByText('乙二'))
    await user.click(await screen.findByRole('menuitem', { name: '合并单元格' }))
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', {
      edits: [
        { rowId: 11, columnId: 3, expectedVersion: 3, text: '甲一', merge: false, mergeLeft: true },
        { rowId: 12, columnId: 2, expectedVersion: 4, text: '甲一', merge: true, mergeLeft: false },
        { rowId: 12, columnId: 3, expectedVersion: 4, text: '甲一', merge: true, mergeLeft: true },
      ],
    }))
  })

  it('splits a merged department cell from the context menu', async () => {
    const merged = sideSheet()
    merged.departments[0].rows[1].cells[1] = { columnId: 2, text: '甲群', mergeUp: true, mergeLeft: false }
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: merged }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    fireEvent.contextMenu(screen.getByText('甲群'))
    await user.click(await screen.findByRole('menuitem', { name: '拆分单元格' }))
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', {
      edits: [{ rowId: 12, columnId: 2, expectedVersion: 4, text: '甲群', merge: false }],
    }))
  })

  it('drops the quotes Excel puts around multi-line cells when pasting into selected cells', async () => {
    mockGet()
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findAllByText('串接说明')
    await user.click(screen.getByText('机构'))
    fireEvent.paste(screen.getByRole('table', { name: '对接联络表' }).parentElement!, { clipboardData: { getData: () => '"微信：甲\n微信：乙"\t"第一行\n第二行"\n' } })
    await waitFor(() => expect(post).toHaveBeenCalledWith('/outsource/contacts/vendors/7/cells', {
      edits: [
        { rowId: 2, expectedVersion: 1, field: 'project', text: '微信：甲\n微信：乙' },
        { rowId: 2, expectedVersion: 1, field: 'internalWindow', text: '第一行\n第二行' },
      ],
    }))
  })
})
