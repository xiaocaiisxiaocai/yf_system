import { useEffect, useMemo, useRef, useState, type ClipboardEvent, type KeyboardEvent, type MouseEvent, type ReactNode } from 'react'
import './ContactSheet.css'
import {
  cellText, editsForCell, isPeopleField, mergeEdits, mergeGroup, parseClipboardText, parseExcelBlock, rowSpans, splitEdits, toClipboardText,
  type CellEdit, type CellField,
} from './sheetMerge'

/** 表格里的一个人：姓名、电话、邮箱、微信各占一行；部门/岗位没有电话时只显示名称。 */
export interface SheetPerson {
  personId?: number
  kind: string
  name: string
  phone: string
  email?: string | null
  wechat?: string | null
  status?: string
}

export interface SheetRow {
  id: number
  version?: number
  mergeUp?: number
  project: string
  groupChat: string
  remark: string
  internalNote?: string
  internalWindow: SheetPerson[]
  internalManager: SheetPerson[]
  vendorWindow: SheetPerson[]
  vendorManager: SheetPerson[]
}

export interface RowMenuItem { key: string; label: string; disabled?: boolean; danger?: boolean; run: () => void }

/** 有权限的人才有：把表格里的修改写回服务器，并给出每一行的操作（复制、移动、删除）。 */
export interface SheetEditor<R> {
  saveCells: (edits: CellEdit[]) => Promise<void>
  saveHandoff: (text: string) => Promise<void>
  saveHeaderNote: (text: string) => Promise<void>
  addRow: (project: string) => Promise<void>
  /** 新增若干行（只填项目名），成功时返回最新的整张表的行，失败返回 null。 */
  addRows: (projects: string[]) => Promise<R[] | null>
  rowItems: (row: R, index: number) => RowMenuItem[]
}

type ColKey = CellField | 'handoff'
const BASE_COLS: ColKey[] = ['project', 'internalWindow', 'internalManager', 'groupChat', 'handoff', 'vendorWindow', 'vendorManager', 'remark']
const FIELDS: CellField[] = ['project', 'internalWindow', 'internalManager', 'groupChat', 'vendorWindow', 'vendorManager', 'remark', 'internalNote']
/** 这些列一行就够，回车直接确认；其余列回车换行，Ctrl+回车确认。 */
const SINGLE_LINE: ReadonlySet<ColKey> = new Set(['project', 'groupChat'])
/** 编辑框铺满原来的单元格（合并格、多行格都不会因为进入编辑而变矮）。 */
const fitToCell = (element: HTMLTextAreaElement | null) => {
  if (element?.parentElement) element.style.minHeight = `${Math.max(36, element.parentElement.offsetHeight)}px`
}
const PEOPLE_HINT = '姓名\n电话：\n邮箱：\n微信：\n\n（多人之间空一行）'

interface Pos { r: number; c: number }
interface MenuState { x: number; y: number; items: (RowMenuItem | 'separator')[] }

function People({ people }: { people: SheetPerson[] }) {
  return (
    <>
      {people.map((person) => (
        <div key={`${person.personId ?? ''}|${person.name}|${person.phone}`} className={`contact-sheet-person${person.status === 'DISABLED' ? ' is-disabled' : ''}`}>
          <div className="contact-sheet-person-name">
            {person.name}{person.kind === 'DEPARTMENT' && <span className="contact-sheet-tag">部门/岗位</span>}{person.status === 'DISABLED' && <span className="contact-sheet-tag">已停用</span>}
          </div>
          {(person.kind !== 'DEPARTMENT' || person.phone || person.email || person.wechat) && (
            <div className="contact-sheet-person-lines">
              <div><span>电话：</span>{person.phone}</div>
              <div><span>邮箱：</span>{person.email}</div>
              <div><span>微信：</span>{person.wechat}</div>
            </div>
          )}
        </div>
      ))}
    </>
  )
}

/**
 * 对接联络表（版式同 Excel）：左为我司窗口，中间是整张表共用的串接工作，右为厂商窗口。
 * 传入 editor 时是可编辑的表格：单击选格、双击或直接打字编辑、方向键移动、Ctrl+C/V 复制粘贴（与 Excel 互通）、右键合并/拆分。
 */
export default function ContactSheetTable<R extends SheetRow>({ rows, handoffText, headerNote = '', vendorName, showInternalNote, editor }: {
  rows: R[]
  handoffText: string
  headerNote?: string
  vendorName: string
  showInternalNote?: boolean
  editor?: SheetEditor<R>
}) {
  const cols = useMemo<ColKey[]>(() => showInternalNote ? [...BASE_COLS, 'internalNote'] : BASE_COLS, [showInternalNote])
  const spans = useMemo(() => Object.fromEntries(FIELDS.map((field) => [field, rowSpans(rows, field)])) as Record<CellField, number[]>, [rows])
  const editable = editor !== undefined
  const box = useRef<HTMLDivElement>(null)
  const [anchor, setAnchor] = useState<Pos | null>(null)
  const [focus, setFocus] = useState<Pos | null>(null)
  const [editing, setEditing] = useState<{ pos: Pos; value: string } | null>(null)
  const [menu, setMenu] = useState<MenuState | null>(null)
  const [newProject, setNewProject] = useState('')
  const newInput = useRef<HTMLInputElement>(null)
  const saving = useRef(false)
  const finished = useRef(false)

  useEffect(() => {
    if (!menu) return undefined
    const close = () => setMenu(null)
    const onKey = (event: globalThis.KeyboardEvent) => { if (event.key === 'Escape') close() }
    window.addEventListener('click', close)
    window.addEventListener('scroll', close, true)
    window.addEventListener('keydown', onKey)
    return () => { window.removeEventListener('click', close); window.removeEventListener('scroll', close, true); window.removeEventListener('keydown', onKey) }
  }, [menu])

  const colCount = cols.length
  const fieldAt = (c: number): CellField | null => { const col = cols[c]; return col === 'handoff' ? null : col }
  /** 选区落在合并格里时，把行号归到合并组的第一行。 */
  const normalize = (pos: Pos): Pos => {
    if (pos.r < 0) return { r: -1, c: 0 }
    const field = fieldAt(pos.c)
    if (field === null) return { r: 0, c: pos.c }
    return { r: mergeGroup(rows, field, Math.min(pos.r, rows.length - 1)).start, c: pos.c }
  }
  const range = anchor && focus && anchor.r >= 0 && focus.r >= 0
    ? { r0: Math.min(anchor.r, focus.r), r1: Math.max(anchor.r, focus.r), c0: Math.min(anchor.c, focus.c), c1: Math.max(anchor.c, focus.c) }
    : null
  const noteSelected = anchor?.r === -1
  const cellRowsRange = (r: number, c: number): [number, number] => {
    const field = fieldAt(c)
    if (field === null) return [0, rows.length - 1]
    const { start, end } = mergeGroup(rows, field, r)
    return [start, end]
  }
  const inRange = (r: number, c: number) => {
    if (!range || c < range.c0 || c > range.c1) return false
    const [start, end] = cellRowsRange(r, c)
    return start <= range.r1 && end >= range.r0
  }
  const isActive = (r: number, c: number) => focus !== null && focus.r === r && focus.c === c

  const select = (pos: Pos, extend = false) => {
    const next = normalize(pos)
    setFocus(next)
    if (!extend || !anchor || next.r < 0 || anchor.r < 0) setAnchor(next)
  }
  const startEdit = (pos: Pos, replaceWith?: string) => {
    if (!editor || saving.current) return
    const target = normalize(pos)
    const field = target.r < 0 ? null : fieldAt(target.c)
    let value: string
    if (target.r < 0) value = headerNote
    else if (field === null) value = handoffText
    else value = cellText(rows[target.r], field)
    finished.current = false
    setEditing({ pos: target, value: replaceWith ?? value })
    select(target)
  }

  const run = async (task: () => Promise<void>) => {
    if (saving.current) return
    saving.current = true
    try { await task() } finally { saving.current = false }
  }
  const commit = async (move?: Pos) => {
    if (!editing || !editor || finished.current) return
    finished.current = true
    const { pos, value } = editing
    setEditing(null)
    box.current?.focus()
    const field = pos.r < 0 ? null : fieldAt(pos.c)
    const before = pos.r < 0 ? headerNote : field === null ? handoffText : cellText(rows[pos.r], field)
    if (value !== before) {
      await run(async () => {
        if (pos.r < 0) await editor.saveHeaderNote(value)
        else if (field === null) await editor.saveHandoff(value)
        else await editor.saveCells(editsForCell(rows, field, pos.r, value))
      })
    }
    if (move) select(move)
  }
  const cancel = () => { finished.current = true; setEditing(null); box.current?.focus() }

  /** 对选区里每个格子写入文本（粘贴、清空共用）；matrix 为 null 时写空。 */
  const writeCells = async (targets: { r: number; c: number; text: string }[], rowsNow: readonly R[] = rows) => {
    if (!editor) return
    const edits: CellEdit[] = []
    const seen = new Set<string>()
    let handoff: string | undefined
    for (const { r, c, text } of targets) {
      if (r >= rowsNow.length || c >= colCount) continue
      const field = fieldAt(c)
      if (field === null) { if (handoff === undefined && (text !== '' || targets.length === 1)) handoff = text; continue }
      if (field === 'project' && text.trim() === '') continue
      const { start } = mergeGroup(rowsNow, field, r)
      const key = `${field}|${start}`
      if (seen.has(key)) continue
      seen.add(key)
      if (cellText(rowsNow[start], field) === text) continue
      edits.push(...editsForCell(rowsNow, field, start, text))
    }
    await run(async () => {
      if (edits.length > 0) await editor.saveCells(edits)
      if (handoff !== undefined && handoff !== handoffText) await editor.saveHandoff(handoff)
    })
  }
  const selectedTargets = (text: string) => {
    if (!range) return []
    const targets: { r: number; c: number; text: string }[] = []
    for (let r = range.r0; r <= range.r1; r++) for (let c = range.c0; c <= range.c1; c++) targets.push({ r, c, text })
    return targets
  }

  const copyText = (): string | null => {
    if (noteSelected) return headerNote
    if (!range) return null
    const matrix: string[][] = []
    for (let r = range.r0; r <= range.r1; r++) {
      const line: string[] = []
      for (let c = range.c0; c <= range.c1; c++) {
        const field = fieldAt(c)
        line.push(field === null ? (r === 0 ? handoffText : '') : cellText(rows[r], field))
      }
      matrix.push(line)
    }
    return toClipboardText(matrix)
  }
  const onCopy = (event: ClipboardEvent) => {
    if (editing) return
    const text = copyText()
    if (text === null) return
    event.preventDefault()
    event.clipboardData.setData('text/plain', text)
  }
  const onCut = (event: ClipboardEvent) => {
    if (editing || !editor) return
    const text = copyText()
    if (text === null) return
    event.preventDefault()
    event.clipboardData.setData('text/plain', text)
    void clearSelection()
  }
  const onPaste = (event: ClipboardEvent) => {
    if (editing || !editor) return
    const text = event.clipboardData.getData('text/plain')
    if (text === '') return
    event.preventDefault()
    if (noteSelected) { void run(() => editor.saveHeaderNote(text.replace(/\n+$/, ''))); return }
    if (!range) return
    const pasted = parseClipboardText(text)
    if (pasted.length === 0) return
    if (pasted.length === 1 && pasted[0].length === 1) { void writeCells(selectedTargets(pasted[0][0])); return }
    const block = parseExcelBlock(pasted)
    void pasteCells(block ?? pasted, range.r0, block ? 0 : range.c0)
  }
  /** 从 (r0, c0) 起铺开一块文本；超出现有行数的部分先新增行（项目列有内容时用它作项目名）。 */
  const pasteCells = async (matrix: string[][], r0: number, c0: number) => {
    if (!editor || saving.current) return
    let current: readonly R[] = rows
    const missing = r0 + matrix.length - rows.length
    if (missing > 0) {
      saving.current = true
      try {
        const projects = Array.from({ length: missing }, (_, i) => (c0 === 0 ? matrix[rows.length - r0 + i]?.[0]?.trim() : '') || '新项目')
        const next = await editor.addRows(projects)
        if (!next) return
        current = next
      } finally { saving.current = false }
    }
    await writeCells(matrix.flatMap((line, dr) => line.map((cell, dc) => ({ r: r0 + dr, c: c0 + dc, text: cell }))), current)
  }
  const clearSelection = async () => {
    if (noteSelected) { if (editor && headerNote !== '') await run(() => editor.saveHeaderNote('')); return }
    await writeCells(selectedTargets(''))
  }

  const move = (dr: number, dc: number, extend: boolean) => {
    const from = focus ?? { r: 0, c: 0 }
    if (from.r < 0) { if (dr > 0 && rows.length > 0) select({ r: 0, c: 0 }); return }
    let { r, c } = from
    c = Math.max(0, Math.min(colCount - 1, c + dc))
    if (dr > 0) r = cellRowsRange(from.r, from.c)[1] + 1
    else if (dr < 0) r = cellRowsRange(from.r, from.c)[0] - 1
    if (r < 0) { if (editable && !extend) select({ r: -1, c: 0 }); return }
    if (r >= rows.length) return
    select({ r, c }, extend)
  }
  const onKeyDown = (event: KeyboardEvent) => {
    if (!editor || editing || !focus) return
    const mod = event.ctrlKey || event.metaKey
    if (mod && !event.altKey && event.key.toLowerCase() === 'd' && range && range.r1 > range.r0 && !noteSelected) {
      // 向下填充（同 Excel 的 Ctrl+D）：选区每一列用最上面一格的内容填满整列选区
      event.preventDefault()
      const targets: { r: number; c: number; text: string }[] = []
      for (let c = range.c0; c <= range.c1; c++) {
        const field = fieldAt(c)
        if (field === null) continue
        for (let r = range.r0 + 1; r <= range.r1; r++) targets.push({ r, c, text: cellText(rows[range.r0], field) })
      }
      void writeCells(targets)
      return
    }
    if (mod || event.altKey) return
    switch (event.key) {
      case 'ArrowDown': event.preventDefault(); move(1, 0, event.shiftKey); return
      case 'ArrowUp': event.preventDefault(); move(-1, 0, event.shiftKey); return
      case 'ArrowLeft': event.preventDefault(); move(0, -1, event.shiftKey); return
      case 'ArrowRight': event.preventDefault(); move(0, 1, event.shiftKey); return
      case 'Tab': event.preventDefault(); move(0, event.shiftKey ? -1 : 1, false); return
      case 'Enter': case 'F2': event.preventDefault(); startEdit(focus); return
      case 'Delete': case 'Backspace': event.preventDefault(); void clearSelection(); return
      case 'Escape': if (anchor) setAnchor(focus); return
      default:
        if (event.key.length === 1) { event.preventDefault(); startEdit(focus, event.key) }
    }
  }

  const rowItemsAt = (r: number): (RowMenuItem | 'separator')[] => editor && r >= 0 && r < rows.length ? editor.rowItems(rows[r], r) : []
  const openMenu = (event: MouseEvent, r: number, c: number | null) => {
    if (!editor) return
    event.preventDefault()
    const items: (RowMenuItem | 'separator')[] = []
    if (c !== null) {
      if (!inRange(r, c)) select({ r, c })
      const field = fieldAt(c)
      const target = range && inRange(r, c) ? range : { r0: r, r1: r, c0: c, c1: c }
      if (field !== null && target.c0 === target.c1) {
        const expanded = [mergeGroup(rows, field, target.r0).start, mergeGroup(rows, field, target.r1).end]
        const merge = mergeEdits(rows, field, target.r0, target.r1)
        const split = splitEdits(rows, field, target.r0)
        const head = mergeGroup(rows, field, target.r0)
        if (expanded[1] > expanded[0] && !(head.start === expanded[0] && head.end === expanded[1])) items.push({ key: 'merge', label: '合并单元格', run: () => void run(() => editor.saveCells(merge)) })
        if (split.length > 0) items.push({ key: 'split', label: '拆分单元格', run: () => void run(() => editor.saveCells(split)) })
      }
      items.push({ key: 'clear', label: '清空内容', run: () => void clearSelection() })
    }
    const rowItems = rowItemsAt(r)
    if (rowItems.length > 0) { if (items.length > 0) items.push('separator'); items.push(...rowItems) }
    if (items.length > 0) setMenu({ x: event.clientX, y: event.clientY, items })
  }
  const onCellMouseDown = (event: MouseEvent, r: number, c: number) => {
    if (!editable || event.button === 2) return
    if ((event.target as HTMLElement).tagName === 'TEXTAREA') return
    event.preventDefault()
    if (editing) void commit()
    select({ r, c }, event.shiftKey)
    box.current?.focus()
  }
  const onCellMouseEnter = (event: MouseEvent, r: number, c: number) => {
    if (editable && event.buttons === 1 && !editing && anchor && anchor.r >= 0) setFocus(normalize({ r, c }))
  }

  const editor_ = (pos: Pos): ReactNode => {
    const col = pos.r < 0 ? null : cols[pos.c]
    const multi = col === null || !SINGLE_LINE.has(col)
    return (
      <textarea className="contact-sheet-editor" ref={fitToCell} autoFocus value={editing!.value} rows={Math.max(multi ? 3 : 1, editing!.value.split('\n').length)}
        placeholder={col !== null && col !== 'handoff' && isPeopleField(col) ? PEOPLE_HINT : undefined}
        onFocus={(event) => { const end = event.currentTarget.value.length; event.currentTarget.setSelectionRange(end, end) }}
        onChange={(event) => setEditing({ pos, value: event.target.value })}
        onBlur={() => void commit()}
        onKeyDown={(event) => {
          event.stopPropagation()
          if (event.key === 'Escape') { event.preventDefault(); cancel(); return }
          if (event.key === 'Tab') { event.preventDefault(); void commit(normalize({ r: pos.r, c: Math.max(0, Math.min(colCount - 1, pos.c + (event.shiftKey ? -1 : 1))) })); return }
          if (event.key === 'Enter' && !event.nativeEvent.isComposing && (event.ctrlKey || event.metaKey || (!multi && !event.shiftKey))) {
            event.preventDefault()
            const below = pos.r >= 0 && !multi ? cellRowsRange(pos.r, pos.c)[1] + 1 : -1
            void commit(below >= 0 && below < rows.length ? { r: below, c: pos.c } : undefined)
          }
        }} />
    )
  }

  const colSpanTotal = colCount + (editable ? 1 : 0)
  const showNote = editable || headerNote.trim() !== ''
  const cellClass = (r: number, c: number, base: string) =>
    `${base}${editable ? ' is-editable' : ''}${inRange(r, c) ? ' is-in-range' : ''}${isActive(r, c) ? ' is-active' : ''}`
  const cellProps = (r: number, c: number) => editable ? {
    onMouseDown: (event: MouseEvent) => onCellMouseDown(event, r, c),
    onMouseEnter: (event: MouseEvent) => onCellMouseEnter(event, r, c),
    onDoubleClick: () => startEdit({ r, c }),
    onContextMenu: (event: MouseEvent) => openMenu(event, r, c),
  } : {}
  const editingAt = (r: number, c: number) => editing !== null && editing.pos.r === r && editing.pos.c === c

  const renderField = (row: R, r: number, c: number, field: CellField): ReactNode => {
    if (spans[field][r] === 0) return null
    const base = field === 'project' ? 'contact-sheet-project' : isPeopleField(field) ? 'contact-sheet-people' : 'contact-sheet-text'
    return (
      <td key={field} rowSpan={spans[field][r]} className={cellClass(r, c, base)} {...cellProps(r, c)}>
        {editingAt(r, c) ? editor_({ r, c })
          : isPeopleField(field) ? <People people={row[field as 'internalWindow']} /> : cellText(row, field)}
      </td>
    )
  }

  return (
    <div className="contact-sheet-scroll">
      <div ref={box} className="contact-sheet-box" tabIndex={editable ? 0 : undefined} onKeyDown={onKeyDown} onCopy={onCopy} onCut={onCut} onPaste={onPaste}>
        <table className={`contact-sheet${editable ? ' is-editable' : ''}`} aria-label="对接联络表">
          <thead>
            <tr>
              {editable && <th rowSpan={2} className="contact-sheet-rowno" aria-label="行号" />}
              <th colSpan={5} className="contact-sheet-group-internal">迅得研发窗口</th>
              <th colSpan={3 + (showInternalNote ? 1 : 0)} className="contact-sheet-group-vendor">{vendorName || '厂商'}窗口</th>
            </tr>
            <tr>
              <th>项目</th><th>窗口</th><th>主管</th><th>群聊名</th><th>串接工作</th>
              <th>窗口</th><th>主管</th><th>备注</th>
              {showInternalNote && <th>内部备注</th>}
            </tr>
          </thead>
          <tbody>
            {showNote && (
              <tr className="contact-sheet-note-row">
                <td colSpan={colSpanTotal}
                  className={`contact-sheet-note${editable ? ' is-editable' : ''}${noteSelected ? ' is-active is-in-range' : ''}`}
                  {...(editable ? {
                    onMouseDown: (event: MouseEvent) => onCellMouseDown(event, -1, 0),
                    onDoubleClick: () => startEdit({ r: -1, c: 0 }),
                    onContextMenu: (event: MouseEvent) => openMenu(event, -1, null),
                  } : {})}>
                  {editing?.pos.r === -1 ? editor_({ r: -1, c: 0 })
                    : headerNote.trim() !== '' ? headerNote : <span className="contact-sheet-muted-inline">双击填写（如网址、部门主管）</span>}
                </td>
              </tr>
            )}
            {rows.map((row, r) => (
              <tr key={row.id}>
                {editable && (
                  <th className="contact-sheet-rowno is-clickable" scope="row" title="行操作"
                    onClick={(event) => { event.stopPropagation(); openMenu(event, r, null) }} onContextMenu={(event) => openMenu(event, r, null)}>{r + 1}</th>
                )}
                {cols.map((col, c) => {
                  if (col === 'handoff') {
                    return r === 0 ? (
                      <td key="handoff" rowSpan={rows.length} className={cellClass(0, c, 'contact-sheet-handoff')} {...cellProps(0, c)}>
                        {editingAt(0, c) ? editor_({ r: 0, c }) : handoffText || <span className="contact-sheet-muted-inline">未填写</span>}
                      </td>
                    ) : null
                  }
                  return renderField(row, r, c, col)
                })}
              </tr>
            ))}
            {editor && (
              <tr className="contact-sheet-new-row">
                <th className="contact-sheet-rowno" scope="row">+</th>
                <td colSpan={colCount}>
                  <input ref={newInput} className="contact-sheet-new-input" value={newProject} placeholder="输入项目名后回车，新增一行" aria-label="新增项目"
                    onChange={(event) => setNewProject(event.target.value)}
                    onCopy={(event) => event.stopPropagation()} onCut={(event) => event.stopPropagation()} onPaste={(event) => event.stopPropagation()}
                    onKeyDown={(event) => {
                      event.stopPropagation()
                      const name = newProject.trim()
                      if (event.key === 'Enter' && !event.nativeEvent.isComposing && name !== '') {
                        event.preventDefault()
                        void run(async () => { await editor.addRow(name); setNewProject(''); newInput.current?.focus() })
                      }
                    }} />
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
      {menu && (
        <div className="contact-sheet-menu" role="menu" style={{ left: menu.x, top: menu.y }} onClick={(event) => event.stopPropagation()}>
          {menu.items.map((item) => item === 'separator'
            ? <div key="separator" className="contact-sheet-menu-separator" role="separator" />
            : (
              <button key={item.key} type="button" role="menuitem" disabled={item.disabled} className={item.danger ? 'is-danger' : undefined}
                onClick={() => { setMenu(null); item.run() }}>{item.label}</button>
            ))}
        </div>
      )}
    </div>
  )
}
