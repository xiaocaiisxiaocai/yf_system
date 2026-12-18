import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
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

const SAVE = '/outsource/contacts/vendors/7/save'
/** 批量保存带的请求配置：版本冲突由页面说明，不弹全局提示。 */
const QUIET = { quietVersionConflict: true }
const startEditing = () => fireEvent.click(screen.getByRole('button', { name: '编辑' }))
const saveDraft = () => fireEvent.click(screen.getByRole('button', { name: '保存' }))
const versionConflict = () => Object.assign(new Error('conflict'), { isAxiosError: true, response: { status: 409, data: { code: 40903 } } })

function mockGet(rows = [row(1, '电控'), row(2, '机构')]) {
  vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
    if (url.endsWith('/sheet')) return { data: sheet(rows) }
    return { data: [{ id: 7, name: '甲厂商', status: 'ACTIVE' }, { id: 8, name: '乙厂商', status: 'ACTIVE' }] }
  })
}

describe('ContactSheetPanel', () => {
  afterEach(() => { vi.restoreAllMocks(); useAuth.setState({ user: null }) })

  it.each(['编辑', '粘贴', '清空'])('合并格%s时写整个合并块，保存时连同各行的版本一次提交', async (action) => {
    const { departments } = sideSheet()
    departments[0].rows[1].cells[1] = { columnId: 2, text: '甲群', mergeUp: true, mergeLeft: false }
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    vi.spyOn(http, 'get').mockResolvedValue({ data: [] })
    render(<ContactSheetSides vendorId={7} vendorName="甲厂商" departments={departments} sheetVersion={1} canManage />)
    startEditing()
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
    expect(post).not.toHaveBeenCalled()
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1))
    expect(post).toHaveBeenCalledWith(SAVE, {
      expectedSheetVersion: 1, departments: [], rows: [{ id: 11, version: 3 }, { id: 12, version: 4 }],
      operations: [{ kind: 'cells', cells: [{ rowId: 11, columnId: 2, text, merge: false }, { rowId: 12, columnId: 2, text, merge: true }] }],
    }, QUIET)
    await waitFor(() => expect(screen.getByRole('button', { name: '编辑' })).toBeInTheDocument())
  })

  it('拒绝把不同值静默写入同一合并格，重复值只记一次', async () => {
    const { departments } = sideSheet()
    departments[0].rows[1].cells[1] = { columnId: 2, text: '甲群', mergeUp: true, mergeLeft: false }
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    vi.spyOn(http, 'get').mockResolvedValue({ data: [] })
    render(<ContactSheetSides vendorId={7} vendorName="甲厂商" departments={departments} sheetVersion={1} canManage />)
    startEditing()
    const cell = screen.getByText('甲群')
    const grid = cell.closest('.contact-sheet-scroll')!
    fireEvent.mouseDown(cell, { button: 0 })
    fireEvent.paste(grid, { clipboardData: { getData: () => '新群\n不同群' } })
    expect(screen.getByRole('button', { name: '保存' })).toBeDisabled()
    fireEvent.paste(grid, { clipboardData: { getData: () => '新群\n新群' } })
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1))
    expect(post.mock.calls[0][1]).toMatchObject({ operations: [{ kind: 'cells', cells: [
      { rowId: 11, columnId: 2, text: '新群', merge: false },
      { rowId: 12, columnId: 2, text: '新群', merge: true },
    ] }] })
  })

  it('切部门和删行后，原选区不能用于复制、粘贴或清除', () => {
    const [first] = sideSheet().departments
    const second = { ...first, id: 5, name: '设计', rows: first.rows.slice(0, 1) }
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {} })
    vi.spyOn(http, 'get').mockResolvedValue({ data: [] })
    const show = (dept: typeof first) => <ContactSheetSides vendorId={7} vendorName="甲厂商" departments={[dept, second]} canManage />
    const { rerender } = render(show(first))
    startEditing()
    const checkEmpty = () => {
      const grid = screen.getByText('BOM').closest('.contact-sheet-scroll')!
      const setData = vi.fn()
      fireEvent.copy(grid, { clipboardData: { setData } })
      fireEvent.paste(grid, { clipboardData: { getData: () => '误改' } })
      fireEvent.keyDown(grid, { key: 'Delete' })
      expect(setData).not.toHaveBeenCalled()
      expect(screen.getByRole('button', { name: '保存' })).toBeDisabled()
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

  it('starts empty until a department is added in edit mode', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: {
        vendorId: 7, vendorName: '甲厂商', version: 0, headerNote: '', vendorHeaderNote: '', canManage: true, rows: [], departments: [],
      } }
      if (url.endsWith('/org-departments')) return { data: [{ id: 30, name: '电控' }] }
      return { data: [] }
    })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    expect(await screen.findByText('还没有部门，点「编辑」后新增')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '新增部门' })).not.toBeInTheDocument()
    startEditing()
    expect(await screen.findByRole('button', { name: '新增部门' })).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: '电控' })).not.toBeInTheDocument()
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
    expect(screen.getByText('共 0 个项目')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '导入联络表' })).toBeDisabled()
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
    // 查看时只读：没有新增列、新增项目，双击格子不打开编辑框。
    expect(screen.queryByRole('button', { name: '新增列' })).not.toBeInTheDocument()
    expect(screen.queryByRole('textbox', { name: '新增项目' })).not.toBeInTheDocument()
    fireEvent.doubleClick(screen.getByText('BOM'))
    expect(screen.queryByRole('textbox', { name: '项目' })).not.toBeInTheDocument()
    startEditing()
    const headers = screen.getByRole('table', { name: '迅得联络表' }).querySelectorAll('th')
    expect(headers[headers.length - 1].querySelector('button')).toHaveAccessibleName('新增列')
    expect(screen.getByRole('textbox', { name: '新增项目' })).toBeInTheDocument()
  })

  it('moves a column within its own side and saves the new order', async () => {
    const data = {
      vendorId: 7, vendorName: '甲厂商', version: 1, headerNote: '', vendorHeaderNote: '', canManage: true, rows: [],
      departments: [{
        id: 3, orgId: 30, canManage: true, name: '电控', version: 4, internalTitle: '迅得研发窗口', vendorTitle: '甲厂商窗口', headerNote: '', vendorHeaderNote: '',
        internalColumns: [{ id: 1, name: '项目', kind: 'project', sortNo: 10 }, { id: 2, name: '窗口', kind: 'people', sortNo: 20 }],
        vendorColumns: [{ id: 9, name: '厂商项目名', kind: 'vendorProject', sortNo: 10 }],
        rows: [{ id: 11, version: 1, cells: [{ columnId: 1, text: 'BOM', mergeUp: false, mergeLeft: false }] }],
      }],
    }
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => ({ data: url.endsWith('/sheet') ? data : [{ id: 7, name: '甲厂商', status: 'ACTIVE' }] }))
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data })
    const put = vi.spyOn(http, 'put')
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    expect(screen.queryByRole('button', { name: '窗口列操作' })).not.toBeInTheDocument()
    startEditing()
    await user.click(screen.getByRole('button', { name: '窗口列操作' }))
    await user.click(await screen.findByRole('menuitem', { name: '左移' }))
    const headerCells = [...screen.getByRole('table', { name: '迅得联络表' }).querySelectorAll('.contact-sheet-head-row th')]
    const headers = headerCells.map((th) => th.textContent)
    expect(headers[0]).toContain('窗口')
    // 项目列的最小宽度挂在列类型上：移到第二列后仍是它，厂商侧的厂商项目名也有
    expect(headerCells[0]).not.toHaveClass('is-project')
    expect(headerCells[1]).toHaveClass('is-project')
    expect(screen.getByRole('table', { name: '外包联络表' }).querySelector('.contact-sheet-head-row th')).toHaveClass('is-project')
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledWith(SAVE, {
      expectedSheetVersion: 1, departments: [{ id: 3, version: 4 }], rows: [],
      operations: [{ kind: 'orderColumns', departmentId: 3, side: 'INTERNAL', order: [2, 1] }],
    }, QUIET))
    expect(put).not.toHaveBeenCalled()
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
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sideSheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByText('BOM')
    startEditing()
    await user.dblClick(screen.getByText('BOM'))
    const editor = screen.getByRole('textbox', { name: '项目' })
    await user.clear(editor)
    await user.type(editor, '电控二期{Enter}')
    fireEvent.blur(editor)
    expect(screen.getByText('电控二期')).toBeInTheDocument()
    expect(post).not.toHaveBeenCalled()
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledWith(SAVE, {
      expectedSheetVersion: 1, departments: [], rows: [{ id: 11, version: 3 }],
      operations: [{ kind: 'cells', cells: [{ rowId: 11, columnId: 1, text: '电控二期' }] }],
    }, QUIET))
  })

  it('renames a column from its header menu and moves the selection with the arrow keys', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: sideSheet() }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sideSheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    startEditing()
    await user.click(screen.getByRole('button', { name: '群聊名列操作' }))
    await user.click(await screen.findByRole('menuitem', { name: '改名' }))
    const name = screen.getByRole('textbox', { name: '列名' })
    expect(name).toHaveValue('群聊名')
    await user.clear(name)
    await user.type(name, '群名')
    fireEvent.blur(name)
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledWith(SAVE, {
      expectedSheetVersion: 1, departments: [{ id: 3, version: 4 }], rows: [],
      operations: [{ kind: 'renameColumn', columnId: 2, name: '群名' }],
    }, QUIET))

    await screen.findByRole('button', { name: '编辑' })
    await user.click(screen.getByText('BOM'))
    expect(screen.getByText('BOM').closest('td')).toHaveClass('is-active')
    fireEvent.keyDown(screen.getByText('BOM').closest('.contact-sheet-scroll')!, { key: 'ArrowRight' })
    expect(screen.getByText('甲群').closest('td')).toHaveClass('is-active')
    expect(screen.getByText('BOM').closest('td')).not.toHaveClass('is-active')
  })

  it('copies while viewing and cuts only while editing', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: sideSheet() }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sideSheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    await user.click(screen.getByText('甲群'))
    const scroll = screen.getByText('甲群').closest('.contact-sheet-scroll')!
    const copied = new Map<string, string>()
    const clipboardData = { setData: (type: string, value: string) => copied.set(type, value), getData: (type: string) => copied.get(type) ?? '' }
    fireEvent.copy(scroll, { clipboardData })
    expect(copied.get('text/plain')).toBe('甲群')
    fireEvent.cut(scroll, { clipboardData })
    expect(screen.getByText('甲群')).toBeInTheDocument()

    startEditing()
    fireEvent.cut(scroll, { clipboardData })
    expect(screen.queryByText('甲群')).not.toBeInTheDocument()
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledWith(SAVE, {
      expectedSheetVersion: 1, departments: [], rows: [{ id: 11, version: 3 }],
      operations: [{ kind: 'cells', cells: [{ rowId: 11, columnId: 2, text: '' }] }],
    }, QUIET))
  })

  it('merges the selected department cells', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: sideSheet() }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sideSheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    startEditing()
    await user.click(screen.getByText('甲群'))
    await user.keyboard('{Shift>}')
    await user.click(screen.getByText('乙群'))
    await user.keyboard('{/Shift}')
    fireEvent.contextMenu(screen.getByText('乙群'))
    await user.click(await screen.findByRole('menuitem', { name: '合并单元格' }))
    expect(screen.queryByText('乙群')).not.toBeInTheDocument()
    expect(screen.getByText('甲群').closest('td')).toHaveAttribute('rowspan', '2')
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledWith(SAVE, {
      expectedSheetVersion: 1, departments: [], rows: [{ id: 12, version: 4 }],
      operations: [{ kind: 'cells', cells: [{ rowId: 12, columnId: 2, text: '甲群', merge: true }] }],
    }, QUIET))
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
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    startEditing()
    await user.click(screen.getByText('甲一'))
    await user.keyboard('{Shift>}')
    await user.click(screen.getByText('乙二'))
    await user.keyboard('{/Shift}')
    fireEvent.contextMenu(screen.getByText('乙二'))
    await user.click(await screen.findByRole('menuitem', { name: '合并单元格' }))
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledWith(SAVE, {
      expectedSheetVersion: 1, departments: [], rows: [{ id: 11, version: 3 }, { id: 12, version: 4 }],
      operations: [{ kind: 'cells', cells: [
        { rowId: 11, columnId: 3, text: '甲一', merge: false, mergeLeft: true },
        { rowId: 12, columnId: 2, text: '甲一', merge: true, mergeLeft: false },
        { rowId: 12, columnId: 3, text: '甲一', merge: true, mergeLeft: true },
      ] }],
    }, QUIET))
  })

  it('splits a merged department cell from the context menu', async () => {
    const merged = sideSheet()
    merged.departments[0].rows[1].cells[1] = { columnId: 2, text: '甲群', mergeUp: true, mergeLeft: false }
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: merged }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: merged })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    fireEvent.contextMenu(screen.getByText('甲群'))
    expect(screen.queryByRole('menuitem', { name: '拆分单元格' })).not.toBeInTheDocument()
    startEditing()
    fireEvent.contextMenu(screen.getByText('甲群'))
    await user.click(await screen.findByRole('menuitem', { name: '拆分单元格' }))
    expect(screen.getAllByText('甲群')).toHaveLength(2)
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledWith(SAVE, {
      expectedSheetVersion: 1, departments: [], rows: [{ id: 12, version: 4 }],
      operations: [{ kind: 'cells', cells: [{ rowId: 12, columnId: 2, text: '甲群', merge: false }] }],
    }, QUIET))
  })

  it('keeps project names when clearing and deletes rows from the context menu after a confirmation', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: sideSheet() }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockResolvedValue({ data: sideSheet() })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    startEditing()
    expect(screen.getByText('共 2 个项目')).toBeInTheDocument()
    const grid = screen.getByText('BOM').closest('.contact-sheet-scroll')!
    await user.click(screen.getByText('BOM'))
    await user.keyboard('{Shift>}')
    await user.click(screen.getByText('甲群'))
    await user.keyboard('{/Shift}')
    fireEvent.keyDown(grid, { key: 'Delete' })
    expect(screen.getByText('BOM')).toBeInTheDocument()
    expect(screen.queryByText('甲群')).not.toBeInTheDocument()

    await user.click(screen.getByText('机构'))
    fireEvent.keyDown(grid, { key: 'Delete' })
    expect(await screen.findByText('项目名不能清空；要删除这一行，请右键「删除此行」')).toBeInTheDocument()
    expect(screen.getByText('机构')).toBeInTheDocument()

    fireEvent.contextMenu(screen.getByText('BOM'))
    await user.click(await screen.findByRole('menuitem', { name: '删除此行' }))
    expect(screen.queryByText('BOM')).not.toBeInTheDocument()
    expect(screen.getByText('共 1 个项目')).toBeInTheDocument()
    saveDraft()
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('将删除：1 行。保存后不可恢复。')).toBeInTheDocument()
    expect(post).not.toHaveBeenCalled()
    await user.click(within(dialog).getByRole('button', { name: '保存' }))
    await waitFor(() => expect(post).toHaveBeenCalledWith(SAVE, {
      expectedSheetVersion: 1, departments: [], rows: [{ id: 11, version: 3 }],
      operations: [{ kind: 'cells', cells: [{ rowId: 11, columnId: 2, text: '' }] }, { kind: 'deleteRow', rowId: 11 }],
    }, QUIET))
  })

  it('reloads after someone else saved first and keeps the draft for another save', async () => {
    const latest = sideSheet()
    latest.departments[0].rows[0] = { ...latest.departments[0].rows[0], version: 5 }
    latest.departments[0].rows[0].cells[1] = { columnId: 2, text: '别人改的群', mergeUp: false, mergeLeft: false }
    let loads = 0
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) { loads += 1; return { data: loads === 1 ? sideSheet() : latest } }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post').mockRejectedValueOnce(versionConflict()).mockResolvedValue({ data: latest })
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    startEditing()
    await user.dblClick(screen.getByText('乙群'))
    const editor = screen.getByRole('textbox', { name: '群聊名' })
    await user.clear(editor)
    await user.type(editor, '我的群')
    fireEvent.blur(editor)
    saveDraft()
    expect(await screen.findByText('联络表已被他人修改：已载入最新内容并保留你的修改，请检查后再保存。')).toBeInTheDocument()
    // 冲突由页面说明，请求层不再另弹「请刷新后重试」。
    expect(post.mock.calls[0][2]).toEqual(QUIET)
    expect(screen.getByText('别人改的群')).toBeInTheDocument()
    expect(screen.getByText('我的群')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '保存' })).toBeEnabled()
    saveDraft()
    await waitFor(() => expect(post).toHaveBeenCalledTimes(2))
    expect(post.mock.calls[1][1]).toEqual({
      expectedSheetVersion: 1, departments: [], rows: [{ id: 12, version: 4 }],
      operations: [{ kind: 'cells', cells: [{ rowId: 12, columnId: 2, text: '我的群' }] }],
    })
  })

  it('asks before cancelling unsaved edits', async () => {
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url.endsWith('/sheet')) return { data: sideSheet() }
      return { data: [] }
    })
    const post = vi.spyOn(http, 'post')
    const user = userEvent.setup({ pointerEventsCheck: 0 })
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByRole('table', { name: '迅得联络表' })
    startEditing()
    expect(screen.getByRole('button', { name: '复制到其他厂商' })).toBeDisabled()
    await user.type(screen.getByRole('textbox', { name: '新增项目' }), '新项目{Enter}')
    expect(screen.getByText('新项目')).toBeInTheDocument()
    expect(screen.getByText('有未保存的修改')).toBeInTheDocument()
    expect(screen.getByText('共 3 个项目')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: '取消' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('放弃未保存的修改？')).toBeInTheDocument()
    expect(within(dialog).getByText('本次编辑还没保存的修改都会丢失。')).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: '放弃修改' }))
    await waitFor(() => expect(screen.queryByText('新项目')).not.toBeInTheDocument())
    expect(screen.getByText('共 2 个项目')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '编辑' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '复制到其他厂商' })).toBeEnabled()
    expect(post).not.toHaveBeenCalled()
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
