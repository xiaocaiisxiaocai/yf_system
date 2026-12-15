import { lockTextSelectionWhileRangeDragging } from './rangeDrag'
import PeopleEditDialog from './PeopleEditDialog'
import { useEffect, useMemo, useRef, useState, type ClipboardEvent, type KeyboardEvent, type MouseEvent, type ReactNode } from 'react'
import { Button, Space } from '@arco-design/web-react'
import './ContactSheet.css'
import { growToContent } from './growTextarea'
import {
  cellText, editsForCell, isPeopleField, mergeEdits, mergeGroup, parseClipboardText, parseExcelBlock, parsePeople, normalizePeopleText, rowSpans, splitEdits, stripExcelQuotes, toClipboardText,
  type CellEdit, type CellField,
} from './sheetMerge'

export interface SheetRow {
  id: number
  version?: number
  mergeUp?: number
  project: string
  groupChat: string
  remark: string
  internalNote?: string
  vendorProject?: string
  internalWindow: string
  internalManager: string
  vendorWindow: string
  vendorManager: string
}

export interface RowMenuItem { key: string; label: string; disabled?: boolean; danger?: boolean; run: () => void }

/** 有权限的人才有：把表格里的修改写回服务器，并给出每一行的操作（复制、移动、删除）。 */
export interface SheetEditor<R> {
  saveCells: (edits: CellEdit[]) => Promise<void>
  saveHeaderNote: (text: string) => Promise<void>
  saveVendorHeaderNote: (text: string) => Promise<void>
  addRow: (project: string) => Promise<void>
  /** 新增若干行（只填项目名），成功时返回最新的整张表的行，失败返回 null。 */
  addRows: (projects: string[]) => Promise<R[] | null>
  /** 删除若干行（调用方负责确认）；全部成功后 resolve。 */
  deleteRows: (rows: R[]) => Promise<void>
  rowItems: (row: R, index: number) => RowMenuItem[]
}

type ColKey = CellField
const BASE_COLS: ColKey[] = ['project', 'internalWindow', 'internalManager', 'groupChat', 'handoff', 'vendorProject', 'vendorWindow', 'vendorManager', 'remark']
const FIELDS: CellField[] = ['project', 'internalWindow', 'internalManager', 'groupChat', 'vendorWindow', 'vendorManager', 'remark', 'internalNote', 'vendorProject', 'handoff']
/** 这些列一行就够，回车直接确认；其余列回车换行，Ctrl+回车确认。 */
const SINGLE_LINE: ReadonlySet<ColKey> = new Set(['project', 'groupChat', 'vendorProject'])
/** 编辑框铺满原来的单元格（合并格、多行格都不会因为进入编辑而变矮）。 */
const fitToCell = (element: HTMLTextAreaElement | null) => {
  if (element?.parentElement) element.style.minHeight = `${Math.max(36, element.parentElement.offsetHeight)}px`
  growToContent(element)
}
const PEOPLE_HINT = '姓名\n电话：\n邮箱：\n微信：\n\n（多人之间空一行）'

const VENDOR_SIDE: ReadonlySet<ColKey> = new Set(['vendorProject', 'vendorWindow', 'vendorManager', 'remark', 'internalNote'])

interface Pos { r: number; c: number }
interface MenuState { x: number; y: number; items: (RowMenuItem | 'separator')[] }

/** 人员格：姓名和电话同一行，邮箱、微信有才显示；多人之间有分隔。 */
function People({ text }: { text: string }) {
  const seen = new Map<string, number>()
  return (
    <>
      {parsePeople(text).map((person) => {
        const base = `${person.name}|${person.phone}|${person.email}|${person.wechat}`
        const nth = seen.get(base) ?? 0
        seen.set(base, nth + 1)
        return { person, key: `${base}|${nth}` }
      }).map(({ person, key }) => (
        <div key={key} className="contact-sheet-person">
          <span className="contact-sheet-person-name">{person.name}</span>
          <div className="contact-sheet-person-lines">
            {person.notes.map((note) => <div key={note} className="contact-sheet-person-note">{note}</div>)}
            {person.phone && <div className="contact-sheet-person-field"><span>电话：</span>{person.phone}</div>}
            {person.email && <div className="contact-sheet-person-field"><span>邮箱：</span>{person.email}</div>}
            {person.wechat && <div className="contact-sheet-person-field"><span>微信：</span>{person.wechat}</div>}
            {person.others.map((line) => <div key={line}>{line}</div>)}
          </div>
        </div>
      ))}
    </>
  )
}

/**
 * 对接联络表（版式同 Excel）：左为我司窗口，中间是整张表共用的串接工作，右为厂商窗口。
 * 传入 editor 时是可编辑的表格：单击选格、双击或直接打字编辑、方向键移动、Ctrl+C/V 复制粘贴（与 Excel 互通）、右键合并/拆分。
 */
export default function ContactSheetTable<R extends SheetRow>({ rows, headerNote = '', vendorHeaderNote = '', vendorName, showInternalNote, editor, onSaveHeaderNote, vendorView, onEditProject }: {
  rows: R[]
  headerNote?: string
  vendorHeaderNote?: string
  vendorName: string
  showInternalNote?: boolean
  editor?: SheetEditor<R>
  /** 只读表格里只开放厂商自己的表头说明（厂商门户）：双击改写，失焦保存。 */
  onSaveHeaderNote?: (text: string) => Promise<void>
  /** 厂商门户视图：项目列显示厂商自己的项目名（行里的 project 已是显示名），不单列「厂商项目名」；双击改写这一格覆盖的行。 */
  vendorView?: boolean
  onEditProject?: (rows: R[], text: string) => Promise<void>
}) {
  const [noteDraft, setNoteDraft] = useState<string | null>(null)
  const noteSaving = useRef(false)
  const commitNote = async () => {
    if (noteDraft === null || noteSaving.current || !onSaveHeaderNote) return
    const value = stripExcelQuotes(noteDraft).trim()
    noteSaving.current = true
    setNoteDraft(null)
    try { if (value !== vendorHeaderNote.trim()) await onSaveHeaderNote(value) } finally { noteSaving.current = false }
  }
  /** 表头说明有两格：c=0 是我司的，c=1 是厂商的。 */
  const noteText = (c: number) => (c === 1 ? vendorHeaderNote : headerNote)
  const cols = useMemo<ColKey[]>(() => {
    const base = vendorView ? BASE_COLS.filter((col) => col !== 'vendorProject') : BASE_COLS
    return showInternalNote ? [...base, 'internalNote'] : base
  }, [showInternalNote, vendorView])
  const [projectDraft, setProjectDraft] = useState<{ r: number; value: string } | null>(null)
  const projectSaving = useRef(false)
  const commitProject = async () => {
    if (!projectDraft || projectSaving.current || !onEditProject) return
    const { r, value } = projectDraft
    const { start, end } = mergeGroup(rows, 'project', r)
    projectSaving.current = true
    setProjectDraft(null)
    try { if (value.trim() !== rows[start].project) await onEditProject(rows.slice(start, end + 1), value.trim()) } finally { projectSaving.current = false }
  }
  const spans = useMemo(() => Object.fromEntries(FIELDS.map((field) => [field, rowSpans(rows, field)])) as Record<CellField, number[]>, [rows])
  const editable = editor !== undefined
  const box = useRef<HTMLDivElement>(null)
  const [anchor, setAnchor] = useState<Pos | null>(null)
  const [focus, setFocus] = useState<Pos | null>(null)
  const [editing, setEditing] = useState<{ pos: Pos; value: string } | null>(null)
  const [menu, setMenu] = useState<MenuState | null>(null)
  const [newProject, setNewProject] = useState('')
  const newInput = useRef<HTMLInputElement>(null)
  const [checked, setChecked] = useState<ReadonlySet<number>>(new Set())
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
  const fieldAt = (c: number): CellField => cols[c]
  /** 选区落在合并格里时，把行号归到合并组的第一行。 */
  const normalize = (pos: Pos): Pos => {
    if (pos.r < 0) return { r: -1, c: pos.c === 1 ? 1 : 0 }
    const field = fieldAt(pos.c)
    return { r: mergeGroup(rows, field, Math.min(pos.r, rows.length - 1)).start, c: pos.c }
  }
  const range = anchor && focus && anchor.r >= 0 && focus.r >= 0
    ? { r0: Math.min(anchor.r, focus.r), r1: Math.max(anchor.r, focus.r), c0: Math.min(anchor.c, focus.c), c1: Math.max(anchor.c, focus.c) }
    : null
  const noteSelected = anchor?.r === -1
  const cellRowsRange = (r: number, c: number): [number, number] => {
    const field = fieldAt(c)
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
    let value: string
    if (target.r < 0) value = noteText(target.c)
    else value = cellText(rows[target.r], fieldAt(target.c))
    finished.current = false
    setEditing({ pos: target, value: replaceWith ?? value })
    select(target)
  }

  const run = async (task: () => Promise<void>) => {
    if (saving.current) return
    saving.current = true
    try { await task() } finally { saving.current = false }
  }
  const commit = async (move?: Pos, override?: string) => {
    if (!editing || !editor || finished.current) return
    finished.current = true
    const { pos } = editing
    const field = pos.r < 0 ? null : fieldAt(pos.c)
    const cleaned = stripExcelQuotes(override ?? editing.value)
    const value = field !== null && isPeopleField(field) ? normalizePeopleText(cleaned) : cleaned
    setEditing(null)
    box.current?.focus()
    const before = pos.r < 0 ? noteText(pos.c) : field === null ? '' : cellText(rows[pos.r], field)
    if (value !== before) {
      await run(async () => {
        if (pos.r < 0) await (pos.c === 1 ? editor.saveVendorHeaderNote(value) : editor.saveHeaderNote(value))
        else if (field !== null) await editor.saveCells(editsForCell(rows, field, pos.r, value))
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
    for (const { r, c, text: rawText } of targets) {
      if (r >= rowsNow.length || c >= colCount) continue
      const field = fieldAt(c)
      const unquoted = stripExcelQuotes(rawText)
      const text = isPeopleField(field) ? normalizePeopleText(unquoted) : unquoted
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
    })
  }
  const selectedTargets = (text: string) => {
    if (!range) return []
    const targets: { r: number; c: number; text: string }[] = []
    for (let r = range.r0; r <= range.r1; r++) for (let c = range.c0; c <= range.c1; c++) targets.push({ r, c, text })
    return targets
  }

  const copyText = (): string | null => {
    if (noteSelected) return noteText(anchor?.c ?? 0)
    if (!range) return null
    const matrix: string[][] = []
    for (let r = range.r0; r <= range.r1; r++) {
      const line: string[] = []
      for (let c = range.c0; c <= range.c1; c++) {
        line.push(cellText(rows[r], fieldAt(c)))
      }
      matrix.push(line)
    }
    return toClipboardText(matrix)
  }
  /** 用户在单元格里划选了文字时，复制/剪切走浏览器默认行为，只复制选中的那段。 */
  const hasTextSelection = () => { const selection = window.getSelection(); return selection !== null && !selection.isCollapsed && selection.toString() !== '' }
  const onCopy = (event: ClipboardEvent) => {
    if (editing || hasTextSelection()) return
    const text = copyText()
    if (text === null) return
    event.preventDefault()
    event.clipboardData.setData('text/plain', text)
  }
  const onCut = (event: ClipboardEvent) => {
    if (editing || !editor || hasTextSelection()) return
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
    if (noteSelected) { const note = text.replace(/\n+$/, ''); void run(() => (anchor?.c === 1 ? editor.saveVendorHeaderNote(note) : editor.saveHeaderNote(note))); return }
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
    if (noteSelected) {
      const vendorSide = anchor?.c === 1
      if (editor && noteText(vendorSide ? 1 : 0) !== '') await run(() => (vendorSide ? editor.saveVendorHeaderNote('') : editor.saveHeaderNote('')))
      return
    }
    await writeCells(selectedTargets(''))
  }

  const move = (dr: number, dc: number, extend: boolean) => {
    const from = focus ?? { r: 0, c: 0 }
    if (from.r < 0) {
      if (dc !== 0) select({ r: -1, c: from.c + dc >= 1 ? 1 : 0 })
      else if (dr > 0 && rows.length > 0) select({ r: 0, c: 0 })
      return
    }
    let { r, c } = from
    c = Math.max(0, Math.min(colCount - 1, c + dc))
    if (dr > 0) r = cellRowsRange(from.r, from.c)[1] + 1
    else if (dr < 0) r = cellRowsRange(from.r, from.c)[0] - 1
    if (r < 0) { if (editable && !extend) select({ r: -1, c: VENDOR_SIDE.has(cols[from.c]) ? 1 : 0 }); return }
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
    // 不拦截默认行为：在单元格内拖动可以划选文字去复制；Shift+点击是扩选格子，要拦掉浏览器自己的文字扩选。
    if (event.shiftKey) event.preventDefault()
    if (editing) void commit()
    select({ r, c }, event.shiftKey)
    box.current?.focus()
  }
  const onCellMouseEnter = (event: MouseEvent, r: number, c: number) => {
    if (editable && event.buttons === 1 && !editing && anchor && anchor.r >= 0) {
      const next = normalize({ r, c })
      // 拖到另一个格子就是选格子：丢掉刚才在原格里划的文字选区
      if (next.r !== anchor.r || next.c !== anchor.c) lockTextSelectionWhileRangeDragging(box.current)
      setFocus(next)
    }
  }

  const editor_ = (pos: Pos): ReactNode => {
    const col = pos.r < 0 ? null : cols[pos.c]
    const multi = col === null || !SINGLE_LINE.has(col)
    return (
      <textarea className="contact-sheet-editor" ref={fitToCell} autoFocus value={editing!.value} rows={Math.max(multi ? 3 : 1, editing!.value.split('\n').length)}
        placeholder={col !== null && isPeopleField(col) ? PEOPLE_HINT : undefined}
        onFocus={(event) => { const end = event.currentTarget.value.length; event.currentTarget.setSelectionRange(end, end) }}
        onChange={(event) => { growToContent(event.target); setEditing({ pos, value: event.target.value }) }}
        onBlur={() => void commit()}
        onPaste={(event) => {
          // Excel 复制含换行的格子时会给文本加一层引号：粘进编辑框时去掉
          const raw = event.clipboardData.getData('text/plain')
          const parsed = parseClipboardText(raw)
          if (parsed.length !== 1 || parsed[0].length !== 1 || parsed[0][0] === raw.replace(/\r?\n$/, '')) return
          event.preventDefault()
          const { selectionStart, selectionEnd, value } = event.currentTarget
          setEditing({ pos, value: value.slice(0, selectionStart) + parsed[0][0] + value.slice(selectionEnd) })
        }}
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

  const checkedRows = rows.filter((row) => checked.has(row.id))
  const toggleRow = (id: number) => setChecked((prev) => { const next = new Set(prev); if (!next.delete(id)) next.add(id); return next })
  const toggleAll = () => setChecked(checkedRows.length === rows.length ? new Set() : new Set(rows.map((row) => row.id)))
  const removeChecked = () => { if (editor && checkedRows.length > 0) void run(async () => { await editor.deleteRows(checkedRows); setChecked(new Set()) }) }

  const noteOnly = !editable && onSaveHeaderNote !== undefined
  const showNote = editable || noteOnly || headerNote.trim() !== '' || vendorHeaderNote.trim() !== ''
  const internalSpan = (editable ? 1 : 0) + 5
  const vendorSpan = 3 + (showInternalNote ? 1 : 0) + (vendorView ? 0 : 1)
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
    if (field === 'project' && vendorView && onEditProject) {
      return (
        <td key={field} rowSpan={spans[field][r]} className="contact-sheet-project is-editable"
          onDoubleClick={() => { if (!projectSaving.current) setProjectDraft({ r, value: row.project }) }}>
          {projectDraft?.r === r ? (
            <input className="contact-sheet-editor" autoFocus aria-label="项目名" value={projectDraft.value} maxLength={64}
              onChange={(event) => setProjectDraft({ r, value: event.target.value })}
              onBlur={() => void commitProject()}
              onKeyDown={(event) => {
                if (event.key === 'Escape') { event.preventDefault(); setProjectDraft(null) }
                else if (event.key === 'Enter' && !event.nativeEvent.isComposing) { event.preventDefault(); void commitProject() }
              }} />
          ) : row.project}
        </td>
      )
    }
    const base = field === 'project' || field === 'vendorProject' ? 'contact-sheet-project' : isPeopleField(field) ? 'contact-sheet-people' : 'contact-sheet-text'
    return (
      <td key={field} rowSpan={spans[field][r]} className={cellClass(r, c, base)} {...cellProps(r, c)}>
        {editingAt(r, c) && !isPeopleField(field) ? editor_({ r, c })
          : isPeopleField(field) ? <People text={row[field as 'internalWindow']} /> : cellText(row, field)}
      </td>
    )
  }

  const peopleEditing = editing !== null && editing.pos.r >= 0 && isPeopleField(fieldAt(editing.pos.c)) ? editing : null
  return (
    <div className="contact-sheet-scroll">
      {peopleEditing && (
        <PeopleEditDialog title="编辑联系人" value={peopleEditing.value} onCancel={cancel} onSave={(text) => void commit(undefined, text)} />
      )}
      {editor && checkedRows.length > 0 && (
        <div className="contact-sheet-toolbar">
          <Space size={8}>
            <Button size="small" status="danger" disabled={editing !== null} onClick={removeChecked}>{`删除所选（${checkedRows.length}）`}</Button>
          </Space>
        </div>
      )}
      <div ref={box} className="contact-sheet-box" tabIndex={editable ? 0 : undefined} onKeyDown={onKeyDown} onCopy={onCopy} onCut={onCut} onPaste={onPaste}>
        <table className={`contact-sheet${editable ? ' is-editable' : ''}`} aria-label="对接联络表">
          <thead>
            <tr>
              {editable && (
                <th rowSpan={2} className="contact-sheet-rowno">
                  <input type="checkbox" aria-label="选择全部行" checked={rows.length > 0 && checkedRows.length === rows.length} onChange={toggleAll} />
                </th>
              )}
              <th colSpan={5} className="contact-sheet-group-internal">迅得研发窗口</th>
              <th colSpan={3 + (showInternalNote ? 1 : 0) + (vendorView ? 0 : 1)} className="contact-sheet-group-vendor">{vendorName || '厂商'}窗口</th>
            </tr>
            <tr>
              <th>项目</th><th className="is-people">窗口</th><th className="is-people">主管</th><th className="is-wide">群聊名</th><th className="is-handoff">串接工作</th>
              {!vendorView && <th className="is-wide">厂商项目名</th>}
              <th className="is-people">窗口</th><th className="is-people">主管</th><th className="is-wide">备注</th>
              {showInternalNote && <th>内部备注</th>}
            </tr>
          </thead>
          <tbody>
            {showNote && (
              <tr className="contact-sheet-note-row">
                <td colSpan={internalSpan}
                  className={`contact-sheet-note${editable ? ' is-editable' : ''}${noteSelected && anchor?.c === 0 ? ' is-active is-in-range' : ''}`}
                  {...(editable ? {
                    onMouseDown: (event: MouseEvent) => onCellMouseDown(event, -1, 0),
                    onDoubleClick: () => startEdit({ r: -1, c: 0 }),
                    onContextMenu: (event: MouseEvent) => openMenu(event, -1, null),
                  } : {})}>
                  {editing?.pos.r === -1 && editing.pos.c === 0 ? editor_({ r: -1, c: 0 })
                    : headerNote.trim() !== '' ? headerNote : editable ? <span className="contact-sheet-muted-inline">双击填写（如网址、部门主管）</span> : null}
                </td>
                <td colSpan={vendorSpan}
                  className={`contact-sheet-note${editable || noteOnly ? ' is-editable' : ''}${noteSelected && anchor?.c === 1 ? ' is-active is-in-range' : ''}`}
                  {...(editable ? {
                    onMouseDown: (event: MouseEvent) => onCellMouseDown(event, -1, 1),
                    onDoubleClick: () => startEdit({ r: -1, c: 1 }),
                    onContextMenu: (event: MouseEvent) => openMenu(event, -1, null),
                  } : noteOnly ? { onDoubleClick: () => { if (!noteSaving.current) setNoteDraft(vendorHeaderNote) } } : {})}>
                  {noteDraft !== null ? (
                    <textarea className="contact-sheet-editor" ref={growToContent} autoFocus aria-label="表头说明" value={noteDraft} rows={Math.max(3, noteDraft.split('\n').length)}
                      onFocus={(event) => { const end = event.currentTarget.value.length; event.currentTarget.setSelectionRange(end, end) }}
                      onChange={(event) => { growToContent(event.target); setNoteDraft(event.target.value) }}
                      onBlur={() => void commitNote()}
                      onKeyDown={(event) => {
                        if (event.key === 'Escape') { event.preventDefault(); setNoteDraft(null) }
                        else if (event.key === 'Enter' && !event.nativeEvent.isComposing && (event.ctrlKey || event.metaKey)) { event.preventDefault(); void commitNote() }
                      }} />
                  ) : editing?.pos.r === -1 && editing.pos.c === 1 ? editor_({ r: -1, c: 1 })
                    : vendorHeaderNote.trim() !== '' ? vendorHeaderNote : editable || noteOnly ? <span className="contact-sheet-muted-inline">双击填写（如网址、部门主管）</span> : null}
                </td>
              </tr>
            )}
            {rows.map((row, r) => (
              <tr key={row.id}>
                {editable && (
                  <th className="contact-sheet-rowno" scope="row">
                    <input type="checkbox" aria-label={`选择第 ${r + 1} 行`} checked={checked.has(row.id)} onChange={() => toggleRow(row.id)} />
                    <span className="is-clickable" title="行操作"
                      onClick={(event) => { event.stopPropagation(); openMenu(event, r, null) }} onContextMenu={(event) => openMenu(event, r, null)}>{r + 1}</span>
                  </th>
                )}
                {cols.map((col, c) => {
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
                    onCopy={(event) => event.stopPropagation()} onCut={(event) => event.stopPropagation()}
                    onPaste={(event) => {
                      event.stopPropagation()
                      // Excel 复制的单格文本带引号、换行：去掉引号，换行改成空格，一行显示
                      const parsed = parseClipboardText(event.clipboardData.getData('text/plain'))
                      if (parsed.length !== 1 || parsed[0].length !== 1) return
                      event.preventDefault()
                      const { selectionStart, selectionEnd, value } = event.currentTarget
                      const from = selectionStart ?? value.length
                      const to = selectionEnd ?? from
                      setNewProject(value.slice(0, from) + parsed[0][0].replace(/\s*\n\s*/g, ' ').trim() + value.slice(to))
                    }}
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
