import { useEffect, useMemo, useRef, useState, type ClipboardEvent, type KeyboardEvent, type MouseEvent, type ReactNode } from 'react'
import { Alert, Button, Dropdown, Menu, Message, Modal, Select, Space } from '@arco-design/web-react'
import { isVersionConflict } from '../../api/versionConflict'
import { confirmDiscard } from '../../hooks/useDiscardGuard'
import { useUnsavedChanges } from '../../components/unsavedChanges'
import { parseClipboardText, parsePeople, stripExcelQuotes, toClipboardText } from './sheetMerge'
import { growToContent } from './growTextarea'
import { blockAt, blockTextEdits, expandRange, isCovered, isSingleBlock, mergeBlockEdits, splitBlockEdits, type BlockEdit, type BlockGrid } from './sheetBlocks'
import PeopleEditDialog from './PeopleEditDialog'
import { useAlignedSideRows } from './alignRows'
import { lockTextSelectionWhileRangeDragging } from './rangeDrag'
import {
  sheetApi,
  type ContactColumn, type ContactDepartment, type ContactDepartmentRow, type VendorSheet,
} from './sheetApi'
import {
  deletionSummary, MAX_COLUMN_NAME_LENGTH, MAX_COLUMNS_PER_SIDE, MAX_DEPARTMENTS, MAX_ROWS_PER_SHEET, MAX_SAVE_OPERATIONS,
  PROJECT_CLEAR_HINT, PROJECT_RULE, replayOps, saveRequestOf, STANDARD_COLUMNS, validProject, type SheetOp, type SideName,
} from './sheetDraft'
import './ContactSheet.css'

/** 本页内最近一次复制的单元格（跨部门、跨厂商可用），系统剪贴板读不到时作为后备。 */
let sheetClipboard = ''
const rememberCopied = (text: string) => { sheetClipboard = text }
const lastCopied = () => sheetClipboard

async function writeSystemClipboard(text: string) {
  try {
    if (navigator.clipboard?.writeText) { await navigator.clipboard.writeText(text); return true }
  } catch { /* 非 HTTPS 或未授权，改用下面的旧方法 */ }
  const area = document.createElement('textarea')
  area.value = text
  area.setAttribute('readonly', '')
  area.style.position = 'fixed'
  area.style.opacity = '0'
  document.body.append(area)
  area.select()
  try { return document.execCommand('copy') } catch { return false } finally { area.remove() }
}

type LayoutName = 'row' | 'column'
const LAYOUT_KEY = 'yf:contact-sheet-layout'
const WIDTHS_KEY = 'yf:contact-sheet-column-widths'
const MIN_COLUMN_WIDTH = 60
const MAX_COLUMN_WIDTH = 900
const readWidths = (): Record<number, number> => {
  try {
    const parsed: unknown = JSON.parse(window.localStorage.getItem(WIDTHS_KEY) ?? '{}')
    return parsed !== null && typeof parsed === 'object' ? parsed as Record<number, number> : {}
  } catch { return {} }
}
const readLayout = (): LayoutName => {
  try { return window.localStorage.getItem(LAYOUT_KEY) === 'column' ? 'column' : 'row' } catch { return 'row' }
}
type CellPos = { side: SideName; r: number; c: number }
type CellRange = { side: SideName; r0: number; r1: number; c0: number; c1: number }
type TextTarget = { rowIndex: number; column: ContactColumn; text: string }
export type DepartmentCellEdit = { rowId: number; expectedVersion: number; columnId: number; text: string; merge?: boolean; mergeLeft?: boolean }

const selectionRange = (anchor: CellPos | null, focus: CellPos | null): CellRange | null => {
  if (!anchor || !focus || anchor.side !== focus.side) return null
  return { side: anchor.side, r0: Math.min(anchor.r, focus.r), r1: Math.max(anchor.r, focus.r), c0: Math.min(anchor.c, focus.c), c1: Math.max(anchor.c, focus.c) }
}

const cellOf = (row: ContactDepartmentRow, columnId: number) => row.cells.find((cell) => cell.columnId === columnId)
const textOf = (row: ContactDepartmentRow, columnId: number) => cellOf(row, columnId)?.text ?? ''

function People({ text }: { text: string }) {
  const seen = new Map<string, number>()
  return (
    <>
      {parsePeople(text).map((person) => {
        const base = `${person.name}|${person.phone}|${person.email}|${person.wechat}`
        const nth = (seen.get(base) ?? 0) + 1
        seen.set(base, nth)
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

/** 新增部门：只能从组织架构里已有的部门中选（成员只看得到自己的部门）。 */
function AddDepartment({ existing, onAdd }: { existing: ContactDepartment[]; onAdd: (option: { id: number; name: string }) => void }) {
  const [options, setOptions] = useState<{ id: number; name: string }[]>([])
  const [picking, setPicking] = useState(false)
  const [orgId, setOrgId] = useState<number | undefined>()
  useEffect(() => {
    let active = true
    void sheetApi.orgDepartments().then((list) => { if (active) setOptions(list) }).catch(() => undefined)
    return () => { active = false }
  }, [])
  const used = new Set(existing.map((item) => item.orgId))
  const free = options.filter((item) => !used.has(item.id))
  if (free.length === 0) return null
  if (!picking) return <Button size="mini" type="text" onClick={() => setPicking(true)}>新增部门</Button>
  return (
    <Space size={4}>
      <Select size="mini" aria-label="选择部门" placeholder="选择部门" value={orgId} onChange={(value: number) => setOrgId(value)} style={{ width: 160 }}
        options={free.map((item) => ({ label: item.name, value: item.id }))} />
      <Button size="mini" type="primary" disabled={orgId === undefined} onClick={() => {
        const option = free.find((item) => item.id === orgId)
        if (!option) return
        setPicking(false)
        setOrgId(undefined)
        onAdd(option)
      }}>添加</Button>
      <Button size="mini" type="text" onClick={() => { setPicking(false); setOrgId(undefined) }}>取消</Button>
    </Space>
  )
}

interface SheetProps {
  vendorId?: number
  vendorName: string
  departments: ContactDepartment[]
  sheetVersion?: number
  canManage?: boolean
  /** 厂商门户：窗口格只读，只能改本侧说明和厂商项目名。 */
  vendorMode?: boolean
  onReload?: () => Promise<void>
  /** 保存成功后用返回的整张表直接刷新，避免先闪回旧内容。 */
  onSaved?: (sheet: VendorSheet) => void
  /** 进入、退出编辑时通知外层（编辑中停用导入、复制到其他厂商这类整表改写）。 */
  onEditingChange?: (editing: boolean) => void
  /** 编辑中草稿的项目数，退出编辑时为 null：外层的「共 N 个项目」跟着草稿变。 */
  onDraftRowCountChange?: (count: number | null) => void
  onSaveVendorNote?: (departmentId: number, expectedVersion: number, text: string) => Promise<void>
  onEditVendorProjects?: (edits: DepartmentCellEdit[]) => Promise<void>
}

/** 「取消」退出的是整张表的编辑状态，不是关闭弹窗。 */
const DISCARD_EDITS = { title: '放弃未保存的修改？', content: '本次编辑还没保存的修改都会丢失。', okText: '放弃修改' }

type SelectedDepartment = { id?: number; orgId?: number | null }
type GridEditing = {
  /** 正在编辑：格子、表头、列、行和部门的改动都只记在页面上，点「保存」才一起提交。 */
  editing: boolean
  record: (...ops: SheetOp[]) => boolean
  newId: () => number
  editBar: ReactNode
  notice: ReactNode
}

/**
 * 刷新时保留当前页签；选区、编辑框和右键菜单只属于原来的行列顺序。
 * 有维护权限的人先点「编辑」：之后的改动只记在页面上（草稿 = 读到的联络表 + 依次重放的操作），
 * 点「保存」一次提交；别人先保存时载入最新内容并重放自己的修改，请用户检查后再保存。
 */
export default function ContactSheetSides(props: SheetProps) {
  const { vendorId, vendorName, departments: saved, sheetVersion, canManage = false, vendorMode = false, onReload, onSaved, onEditingChange, onDraftRowCountChange } = props
  const sheetManage = canManage && !vendorMode && vendorId !== undefined
  const [selected, setSelected] = useState<SelectedDepartment>(() => ({ id: saved[0]?.id, orgId: saved[0]?.orgId }))
  const [layout, setLayoutState] = useState<LayoutName>(readLayout)
  const setLayout = (next: LayoutName) => {
    setLayoutState(next)
    try { window.localStorage.setItem(LAYOUT_KEY, next) } catch { /* 存不下就只在本次有效 */ }
  }
  const [editing, setEditing] = useState(false)
  const [ops, setOps] = useState<SheetOp[]>([])
  const [saving, setSaving] = useState(false)
  const [conflict, setConflict] = useState(false)
  const nextId = useRef(-1)
  const replayed = useMemo(() => replayOps(saved, ops, vendorName), [saved, ops, vendorName])
  const departments = editing ? replayed.departments : saved
  const dirty = editing && replayed.ops.length > 0
  useUnsavedChanges(dirty)
  useEffect(() => { onEditingChange?.(editing) }, [editing, onEditingChange])
  const draftRowCount = editing ? departments.reduce((count, item) => count + item.rows.length, 0) : null
  useEffect(() => { onDraftRowCountChange?.(draftRowCount) }, [draftRowCount, onDraftRowCountChange])

  const department = departments.find((item) => item.id === selected.id)
    ?? (selected.orgId == null ? undefined : departments.find((item) => item.orgId === selected.orgId))
    ?? departments[0]
  const record = (...next: SheetOp[]) => {
    if (replayed.ops.length + next.length > MAX_SAVE_OPERATIONS) {
      Message.warning('改动太多，请先保存一次再继续')
      return false
    }
    setOps((current) => [...current, ...next])
    return true
  }
  const newId = () => {
    const id = nextId.current
    nextId.current -= 1
    return id
  }
  const leave = () => {
    setOps([])
    setEditing(false)
    setConflict(false)
  }
  const save = () => {
    if (vendorId === undefined || saving) return
    if (!dirty) { leave(); return }
    const body = saveRequestOf(saved, replayed.ops, sheetVersion ?? 0)
    const submit = async () => {
      setSaving(true)
      try {
        const next = await sheetApi.saveSheet(vendorId, body)
        // 新建的部门保存后才有正式编号：按组织部门找回当前页签。
        if (department) setSelected({ id: department.id > 0 ? department.id : undefined, orgId: department.orgId })
        if (onSaved) onSaved(next)
        else await onReload?.()
        leave()
        Message.success('已保存')
      } catch (failure) {
        // 版本冲突不弹全局提示（见 sheetApi.saveSheet）：载入最新内容，修改在新内容上重放后继续编辑，由下方说明告知。
        // 其他失败由请求层提示原因，保留草稿，改正后再保存。
        if (isVersionConflict(failure)) {
          setConflict(true)
          await onReload?.()
        }
      } finally {
        setSaving(false)
      }
    }
    const deletions = deletionSummary(saved, replayed.departments)
    if (!deletions) { void submit(); return }
    Modal.confirm({ title: '保存修改', content: deletions, okText: '保存', okButtonProps: { status: 'danger' }, onOk: submit })
  }

  const editBar = !sheetManage ? null : editing ? (
    <span className="contact-sheet-edit-bar">
      <span className="contact-sheet-edit-state">{dirty ? '有未保存的修改' : '编辑中'}</span>
      <Button size="mini" disabled={saving} onClick={() => confirmDiscard(dirty, leave, DISCARD_EDITS)}>取消</Button>
      <Button size="mini" type="primary" loading={saving} disabled={!dirty} onClick={save}>保存</Button>
    </span>
  ) : (
    <span className="contact-sheet-edit-bar">
      <Button size="mini" type="primary" onClick={() => setEditing(true)}>编辑</Button>
    </span>
  )
  const notice = editing && conflict ? (
    <Alert type="warning" closable onClose={() => setConflict(false)} style={{ marginBottom: 8 }}
      content="联络表已被他人修改：已载入最新内容并保留你的修改，请检查后再保存。" />
  ) : null

  const gridKey = JSON.stringify([vendorId, department?.id, department?.rows.map(row => row.id),
    department?.internalColumns.map(col => col.id), department?.vendorColumns.map(col => col.id)])
  return <DepartmentGrid key={gridKey} {...props} departments={departments} department={department} layout={layout} setLayout={setLayout}
    selectDepartment={(item) => setSelected({ id: item.id, orgId: item.orgId })}
    editing={editing} record={record} newId={newId} editBar={editBar} notice={notice} />
}

function DepartmentGrid({
  vendorId, vendorName, departments, canManage = false, vendorMode = false,
  onSaveVendorNote, onEditVendorProjects, department, layout, setLayout, selectDepartment,
  editing, record, newId, editBar, notice,
}: SheetProps & GridEditing & {
  department: ContactDepartment | undefined
  layout: LayoutName
  setLayout: (layout: LayoutName) => void
  selectDepartment: (department: SelectedDepartment & { id: number }) => void
}) {
  const [draft, setDraft] = useState<{ key: string; value: string } | null>(null)
  // 列宽按列保存在本浏览器里（拖表头右边缘调整，双击恢复默认）。
  const [widths, setWidths] = useState<Record<number, number>>(readWidths)
  const saveWidths = (next: Record<number, number>) => {
    setWidths(next)
    try { window.localStorage.setItem(WIDTHS_KEY, JSON.stringify(next)) } catch { /* 存不下就只在本次有效 */ }
  }
  const startResize = (event: MouseEvent<HTMLElement>, columnId: number) => {
    event.preventDefault()
    event.stopPropagation()
    const cell = event.currentTarget.closest('th')
    if (!cell) return
    const startX = event.clientX
    const startWidth = cell.getBoundingClientRect().width
    let latest = startWidth
    const move = (moved: globalThis.MouseEvent) => {
      latest = Math.min(MAX_COLUMN_WIDTH, Math.max(MIN_COLUMN_WIDTH, Math.round(startWidth + moved.clientX - startX)))
      setWidths((current) => ({ ...current, [columnId]: latest }))
    }
    const stop = () => {
      window.removeEventListener('mousemove', move)
      window.removeEventListener('mouseup', stop)
      saveWidths({ ...widths, [columnId]: latest })
    }
    window.addEventListener('mousemove', move)
    window.addEventListener('mouseup', stop)
  }
  const [peopleEdit, setPeopleEdit] = useState<{ rowIndex: number; column: ContactColumn; text: string; seed?: string } | null>(null)
  const [anchor, setAnchor] = useState<CellPos | null>(null)
  const [focus, setFocus] = useState<CellPos | null>(null)
  const [menu, setMenu] = useState<{ x: number; y: number; side: SideName } | null>(null)
  const [project, setProject] = useState('')
  // 右键菜单：点到别处、鼠标移开菜单、滚动、改窗口大小或按 Esc 都关闭。
  const menuRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (!menu) return
    const close = () => setMenu(null)
    const onPointerDown = (event: Event) => { if (!(event.target instanceof Node && menuRef.current?.contains(event.target))) close() }
    // 菜单出现在光标处，光标未必进过菜单，所以按距离判断而不是靠 mouseleave。
    const onMove = (event: globalThis.MouseEvent) => {
      const box = menuRef.current?.getBoundingClientRect()
      if (!box) return
      const gap = 48
      if (event.clientX < box.left - gap || event.clientX > box.right + gap || event.clientY < box.top - gap || event.clientY > box.bottom + gap) close()
    }
    const onKey = (event: globalThis.KeyboardEvent) => { if (event.key === 'Escape') close() }
    window.addEventListener('mousedown', onPointerDown, true)
    window.addEventListener('mousemove', onMove)
    window.addEventListener('scroll', close, true)
    window.addEventListener('resize', close)
    window.addEventListener('blur', close)
    window.addEventListener('keydown', onKey)
    return () => {
      window.removeEventListener('mousedown', onPointerDown, true)
      window.removeEventListener('mousemove', onMove)
      window.removeEventListener('scroll', close, true)
      window.removeEventListener('resize', close)
      window.removeEventListener('blur', close)
      window.removeEventListener('keydown', onKey)
    }
  }, [menu])
  const pairRef = useRef<HTMLDivElement>(null)
  useAlignedSideRows(pairRef, layout === 'row', department)
  const sheetManage = canManage && !vendorMode && vendorId !== undefined
  /** 编辑中才能改；只有自己部门的那一页可编辑，别的部门只读。 */
  const editSheet = sheetManage && editing
  const manage = editSheet && department?.canManage === true
  const addDepartment = (option: { id: number; name: string }) => {
    if (departments.length >= MAX_DEPARTMENTS) { Message.warning(`每家厂商最多 ${MAX_DEPARTMENTS} 个部门`); return }
    const id = newId()
    if (record({ kind: 'addDepartment', orgId: option.id, name: option.name, newId: id, newColumnIds: STANDARD_COLUMNS.map(() => newId()) }))
      selectDepartment({ id, orgId: option.id })
  }
  if (!department) {
    return (
      <div className="contact-sheet-departments">
        {notice}
        <div className="contact-sheet-tabs" role="tablist" aria-label="部门">
          {editSheet && <AddDepartment existing={departments} onAdd={addDepartment} />}
          {sheetManage && !editing && <span className="contact-sheet-muted-inline">还没有部门，点「编辑」后新增</span>}
          <span className="contact-sheet-tab-tools">{editBar}</span>
        </div>
      </div>
    )
  }

  const editable = (column: ContactColumn) => {
    if (vendorMode) return column.kind === 'vendorProject'
    return manage
  }

  const gridOf = (columns: ContactColumn[]): BlockGrid => department.rows.map((row) => columns.map((column) => {
    const cell = cellOf(row, column.id)
    return cell && { text: cell.text, mergeUp: cell.mergeUp, mergeLeft: cell.mergeLeft }
  }))
  const grids: Record<SideName, BlockGrid> = { INTERNAL: gridOf(department.internalColumns), VENDOR: gridOf(department.vendorColumns) }
  const sideColumns = (side: SideName) => side === 'INTERNAL' ? department.internalColumns : department.vendorColumns
  // 选区碰到合并块就扩成整块（和 Excel 一样）
  const rawRange = selectionRange(anchor, focus)
  const range: CellRange | null = rawRange ? { side: rawRange.side, ...expandRange(grids[rawRange.side], rawRange) } : null
  const toCellEdits = (side: SideName, edits: BlockEdit[]): DepartmentCellEdit[] => edits.map((edit) => {
    const row = department.rows[edit.r]
    return {
      rowId: row.id, columnId: sideColumns(side)[edit.c].id, expectedVersion: row.version, text: edit.text,
      ...(edit.merge === undefined ? {} : { merge: edit.merge }), ...(edit.mergeLeft === undefined ? {} : { mergeLeft: edit.mergeLeft }),
    }
  })
  const selectedText = (side: SideName) => {
    if (!range || range.side !== side) return null
    const columns = side === 'INTERNAL' ? department.internalColumns : department.vendorColumns
    const matrix: string[][] = []
    for (let rowIndex = range.r0; rowIndex <= range.r1; rowIndex += 1) {
      const line: string[] = []
      for (let columnIndex = range.c0; columnIndex <= range.c1; columnIndex += 1) {
        const column = columns[columnIndex]
        line.push(column ? textOf(department.rows[rowIndex], column.id) : '')
      }
      matrix.push(line)
    }
    return toClipboardText(matrix)
  }
  const writeEdits = (edits: DepartmentCellEdit[]) => {
    if (edits.length === 0) return
    if (vendorMode) {
      void onEditVendorProjects?.(edits)
      return
    }
    if (!manage) return
    record({
      kind: 'cells',
      cells: edits.map(({ rowId, columnId, text, merge, mergeLeft }) => ({
        rowId, columnId, text, ...(merge === undefined ? {} : { merge }), ...(mergeLeft === undefined ? {} : { mergeLeft }),
      })),
    })
  }
  const updateDepartment = (patch: Partial<Pick<ContactDepartment, 'internalTitle' | 'vendorTitle' | 'headerNote' | 'vendorHeaderNote'>>) => {
    record({
      kind: 'updateDepartment', departmentId: department.id,
      internalTitle: patch.internalTitle ?? department.internalTitle, vendorTitle: patch.vendorTitle ?? department.vendorTitle,
      headerNote: patch.headerNote ?? department.headerNote, vendorHeaderNote: patch.vendorHeaderNote ?? department.vendorHeaderNote,
    })
  }
  const hintEdit = () => { if (sheetManage && !editing) Message.info('请先点「编辑」，改完再点「保存」') }
  // 合并只影响显示。导出逐行取值，编辑、粘贴和清空都要写整个合并组，包含隐藏行的版本。
  // 项目名是这一行的身份：清空、剪切、粘贴空值都跳过项目格（删除整行用右键「删除此行」）。
  const writeText = (targets: TextTarget[]) => {
    const blocks = new Map<string, { side: SideName; r: number; c: number; text: string }>()
    let skippedProject = false
    for (const { rowIndex, column, text: raw } of targets) {
      if (!editable(column)) continue
      const side: SideName = department.internalColumns.includes(column) ? 'INTERNAL' : 'VENDOR'
      const columnIndex = sideColumns(side).indexOf(column)
      const block = blockAt(grids[side], rowIndex, columnIndex)
      const key = `${side}:${block.r}:${block.c}`
      const text = stripExcelQuotes(raw).trim()
      if (column.kind === 'project') {
        if (text === '') { skippedProject = true; continue }
        if (!validProject(text)) { Message.warning(PROJECT_RULE); return }
      }
      const previous = blocks.get(key)
      if (previous && text === '') continue // Excel 合并格里被盖住的格子可能是空的。
      if (previous?.text && previous.text !== text) {
        Message.warning('合并单元格中有多个不同的值，请拆分后再粘贴')
        return
      }
      blocks.set(key, { side, r: block.r, c: block.c, text })
    }
    const edits: DepartmentCellEdit[] = []
    for (const { side, r, c, text } of blocks.values()) {
      const cellEdits = blockTextEdits(grids[side], r, c, text)
      if (cellEdits.every((edit) => grids[side][edit.r][edit.c]?.text === text)) continue
      edits.push(...toCellEdits(side, cellEdits))
    }
    if (edits.length === 0) {
      if (skippedProject) Message.warning(PROJECT_CLEAR_HINT)
      return
    }
    writeEdits(edits)
  }
  const clearRange = (side: SideName) => {
    if (!range || range.side !== side) return
    const columns = side === 'INTERNAL' ? department.internalColumns : department.vendorColumns
    const targets: TextTarget[] = []
    for (let rowIndex = range.r0; rowIndex <= range.r1; rowIndex += 1) {
      for (let columnIndex = range.c0; columnIndex <= range.c1; columnIndex += 1) {
        targets.push({ rowIndex, column: columns[columnIndex], text: '' })
      }
    }
    writeText(targets)
  }
  const textSelected = () => {
    const selection = window.getSelection()
    return selection !== null && !selection.isCollapsed && selection.toString() !== ''
  }
  const copySelection = (event: ClipboardEvent<HTMLDivElement>, side: SideName) => {
    if (event.target instanceof HTMLTextAreaElement || event.target instanceof HTMLInputElement || textSelected()) return
    const text = selectedText(side)
    if (text === null) return
    event.preventDefault()
    event.clipboardData.setData('text/plain', text)
    rememberCopied(text)
  }
  /** 右键「复制单元格」：写系统剪贴板（内网 HTTP 下可能不可用），同时留一份给本页的「粘贴单元格」。 */
  const copyCells = (side: SideName) => {
    const text = selectedText(side)
    if (text === null) return
    rememberCopied(text)
    void writeSystemClipboard(text).then((ok) => Message.success(ok ? '已复制' : '已复制，可在联络表内用右键粘贴'))
  }
  /** 右键「粘贴单元格」：优先读系统剪贴板，读不到（未授权或非 HTTPS）时用本页复制的内容。 */
  const pasteCells = async (side: SideName, columns: ContactColumn[]) => {
    let text = lastCopied()
    try {
      const system = await navigator.clipboard?.readText?.()
      if (system) text = system
    } catch { /* 浏览器不允许读剪贴板 */ }
    if (!text) { Message.info('请先复制单元格，或用 Ctrl+V 粘贴'); return }
    pasteText(side, columns, text)
  }
  const pasteInto = (event: ClipboardEvent<HTMLDivElement>, side: SideName, columns: ContactColumn[]) => {
    if (event.target instanceof HTMLTextAreaElement || event.target instanceof HTMLInputElement) return
    event.stopPropagation()
    if (!range || range.side !== side) return
    event.preventDefault()
    pasteText(side, columns, event.clipboardData.getData('text/plain'))
  }
  const pasteText = (side: SideName, columns: ContactColumn[], text: string) => {
    if (!range || range.side !== side) return
    const matrix = parseClipboardText(text)
    const targets: TextTarget[] = []
    // 只复制了一格时铺满整个选区（和 Excel 一样），方便把同一个人填到多个项目。
    if (matrix.length === 1 && matrix[0].length === 1) {
      for (let rowIndex = range.r0; rowIndex <= range.r1; rowIndex += 1) {
        for (let columnIndex = range.c0; columnIndex <= range.c1; columnIndex += 1) {
          const column = columns[columnIndex]
          if (column && editable(column)) targets.push({ rowIndex, column, text: matrix[0][0] })
        }
      }
      writeText(targets)
      return
    }
    if (matrix.length + range.r0 > department.rows.length || matrix.some(line => line.length + range.c0 > columns.length)) {
      Message.warning('粘贴内容超出当前表格，请缩小范围后重试')
      return
    }
    matrix.forEach((line, rowOffset) => {
      const row = department.rows[range.r0 + rowOffset]
      if (!row) return
      line.forEach((value, columnOffset) => {
        const column = columns[range.c0 + columnOffset]
        if (!column || !editable(column)) return
        targets.push({ rowIndex: range.r0 + rowOffset, column, text: value })
      })
    })
    writeText(targets)
  }

  const selectCell = (pos: CellPos, extend: boolean) => {
    if (!extend || anchor?.side !== pos.side) setAnchor(pos)
    setFocus(pos)
  }
  const onGridKeyDown = (event: KeyboardEvent<HTMLDivElement>, side: SideName, columns: ContactColumn[]) => {
    if (event.target instanceof HTMLTextAreaElement || event.target instanceof HTMLInputElement) return
    if (!focus || focus.side !== side || event.altKey || event.ctrlKey || event.metaKey) return
    const move = (rowDelta: number, columnDelta: number, extend: boolean) => {
      const block = blockAt(grids[side], focus.r, focus.c)
      let rowIndex = focus.r
      let columnIndex = focus.c
      if (rowDelta > 0) rowIndex = block.r + block.rows
      else if (rowDelta < 0) rowIndex = block.r - 1
      if (columnDelta > 0) columnIndex = block.c + block.cols
      else if (columnDelta < 0) columnIndex = block.c - 1
      if (rowIndex < 0 || rowIndex >= department.rows.length || columnIndex < 0 || columnIndex >= columns.length) return
      const target = blockAt(grids[side], rowIndex, columnIndex)
      selectCell({ side, r: target.r, c: target.c }, extend)
    }
    const focusBlock = blockAt(grids[side], focus.r, focus.c)
    const column = columns[focusBlock.c]
    const beginEdit = (seed?: string) => {
      if (!column || !editable(column)) return
      const row = department.rows[focusBlock.r]
      if (!row) return
      if (column.kind === 'people') setPeopleEdit({ rowIndex: focusBlock.r, column, text: textOf(row, column.id), seed })
      else setDraft({ key: `edit:${row.id}:${column.id}`, value: seed ?? textOf(row, column.id) })
    }
    switch (event.key) {
      case 'ArrowDown': event.preventDefault(); move(1, 0, event.shiftKey); return
      case 'ArrowUp': event.preventDefault(); move(-1, 0, event.shiftKey); return
      case 'ArrowLeft': event.preventDefault(); move(0, -1, event.shiftKey); return
      case 'ArrowRight': event.preventDefault(); move(0, 1, event.shiftKey); return
      case 'Tab': event.preventDefault(); move(0, event.shiftKey ? -1 : 1, false); return
      case 'Enter': case 'F2': event.preventDefault(); beginEdit(); return
      case 'Delete': case 'Backspace': event.preventDefault(); clearRange(side); return
      case 'Escape': setMenu(null); return
      default: if (event.key.length === 1) { event.preventDefault(); beginEdit(event.key) }
    }
  }
  const openMenu = (event: MouseEvent<HTMLTableCellElement>, side: SideName, pos: CellPos) => {
    if (!manage) return
    event.preventDefault()
    const inside = range?.side === side && pos.r >= range.r0 && pos.r <= range.r1 && pos.c >= range.c0 && pos.c <= range.c1
    if (!inside) selectCell(pos, false)
    setMenu({ x: event.clientX, y: event.clientY, side })
  }

  const moveColumn = (side: SideName, index: number, delta: number) => {
    const columns = side === 'INTERNAL' ? department.internalColumns : department.vendorColumns
    const next = index + delta
    if (next < 0 || next >= columns.length) return
    const columnIds = columns.map((column) => column.id)
    ;[columnIds[index], columnIds[next]] = [columnIds[next], columnIds[index]]
    record({ kind: 'orderColumns', departmentId: department.id, side, order: columnIds })
  }
  const renameColumn = (columns: ContactColumn[], column: ContactColumn, raw: string) => {
    const name = raw.trim()
    if (!name || name === column.name) return
    if (name.length > MAX_COLUMN_NAME_LENGTH) { Message.warning(`列名需为 1 到 ${MAX_COLUMN_NAME_LENGTH} 个字`); return }
    if (columns.some((item) => item.id !== column.id && item.name === name)) { Message.warning('已有同名列'); return }
    record({ kind: 'renameColumn', columnId: column.id, name })
  }
  const saveTitle = (side: SideName, raw: string, title: string) => {
    const value = raw.trim()
    if (!value || value === title) return
    if (value.length > 64) { Message.warning('表头需为 1 到 64 个字'); return }
    updateDepartment(side === 'INTERNAL' ? { internalTitle: value } : { vendorTitle: value })
  }
  const addColumn = (side: SideName) => {
    if (sideColumns(side).length >= MAX_COLUMNS_PER_SIDE) { Message.warning(`每一侧最多 ${MAX_COLUMNS_PER_SIDE} 列`); return }
    record({ kind: 'addColumn', departmentId: department.id, side, newId: newId() })
  }
  const addRow = (raw: string) => {
    const name = validProject(raw)
    if (!name) { Message.warning(PROJECT_RULE); return false }
    if (departments.reduce((count, item) => count + item.rows.length, 0) >= MAX_ROWS_PER_SHEET) {
      Message.warning(`每家厂商最多 ${MAX_ROWS_PER_SHEET} 行联络行`)
      return false
    }
    return record({ kind: 'addRow', departmentId: department.id, project: name, newId: newId() })
  }
  const moveDepartment = (index: number, delta: number) => {
    const ids = departments.map((entry) => entry.id)
    ;[ids[index + delta], ids[index]] = [ids[index], ids[index + delta]]
    record({ kind: 'orderDepartments', order: ids })
  }

  const sideTable = (side: SideName) => {
    const columns = side === 'INTERNAL' ? department.internalColumns : department.vendorColumns
    const title = side === 'INTERNAL' ? department.internalTitle : department.vendorTitle
    const note = side === 'INTERNAL' ? department.headerNote : department.vendorHeaderNote
    const noteKey = `note:${side}`
    const showAdd = manage
    return (
      <div key={side} className="contact-sheet-scroll" tabIndex={0}
        onKeyDown={(event) => onGridKeyDown(event, side, columns)}
        onCopy={(event) => copySelection(event, side)}
        onCut={(event) => { copySelection(event, side); if (event.defaultPrevented) clearRange(side) }}
        onPaste={(event) => pasteInto(event, side, columns)}>
        <table className="contact-sheet is-side" aria-label={side === 'INTERNAL' ? '迅得联络表' : '外包联络表'}>
          <thead>
            <tr data-align-row="title">
              <th colSpan={columns.length + (showAdd ? 1 : 0)} className={side === 'INTERNAL' ? 'contact-sheet-group-internal' : 'contact-sheet-group-vendor'}
                onDoubleClick={() => { if (manage) setDraft({ key: `title:${side}`, value: title }); else hintEdit() }}>
                {draft?.key === `title:${side}` ? (
                  <input className="contact-sheet-new-input" aria-label="侧标题" value={draft.value} autoFocus
                    onChange={(event) => setDraft({ key: draft.key, value: event.target.value })}
                    onBlur={() => { const value = draft.value; setDraft(null); saveTitle(side, value, title) }} />
                ) : (title || (side === 'INTERNAL' ? `迅得${department.name}窗口` : `${vendorName}窗口`))}
              </th>
            </tr>
            <tr className="contact-sheet-note-row" data-align-row="note">
              <td colSpan={columns.length + (showAdd ? 1 : 0)}
                onDoubleClick={() => {
                  if (vendorMode ? side === 'VENDOR' : manage) setDraft({ key: noteKey, value: note })
                  else hintEdit()
                }}>
                {draft?.key === noteKey ? (
                  <textarea className="contact-sheet-editor" ref={growToContent} aria-label="表头说明" value={draft.value} autoFocus rows={3}
                    onChange={(event) => { growToContent(event.target); setDraft({ key: noteKey, value: event.target.value }) }}
                    onBlur={() => {
                      const value = stripExcelQuotes(draft.value).trim()
                      setDraft(null)
                      if (value === note.trim()) return
                      if (vendorMode) { void onSaveVendorNote?.(department.id, department.version, value); return }
                      updateDepartment(side === 'INTERNAL' ? { headerNote: value } : { vendorHeaderNote: value })
                    }} />
                ) : (note || ((vendorMode ? side === 'VENDOR' : manage) ? <span className="contact-sheet-muted-inline">双击填写（如网址、部门主管）</span> : null))}
              </td>
            </tr>
            <tr className="contact-sheet-head-row" data-align-row="head">
              {columns.map((column, columnIndex) => (
                <th key={column.id} className={column.kind === 'people' ? 'is-people' : column.kind === 'project' || column.kind === 'vendorProject' ? 'is-project' : undefined}
                  style={widths[column.id] ? { width: widths[column.id], minWidth: widths[column.id], maxWidth: widths[column.id] } : undefined}
                  onDoubleClick={() => { if (manage) setDraft({ key: `column:${column.id}`, value: column.name }) }}>
                  {draft?.key === `column:${column.id}` ? (
                    <input className="contact-sheet-new-input" aria-label="列名" value={draft.value} autoFocus
                      onChange={(event) => setDraft({ key: draft.key, value: event.target.value })}
                      onBlur={() => { const value = draft.value; setDraft(null); renameColumn(columns, column, value) }} />
                  ) : column.name}
                  {manage && (
                    <Dropdown trigger="click" droplist={(
                      <Menu>
                        <Menu.Item key="rename" onClick={() => setDraft({ key: `column:${column.id}`, value: column.name })}>改名</Menu.Item>
                        <Menu.Item key="left" disabled={columnIndex === 0} onClick={() => moveColumn(side, columnIndex, -1)}>左移</Menu.Item>
                        <Menu.Item key="right" disabled={columnIndex === columns.length - 1} onClick={() => moveColumn(side, columnIndex, 1)}>右移</Menu.Item>
                        <Menu.Item key="delete" disabled={column.kind === 'project'} onClick={() => record({ kind: 'deleteColumn', columnId: column.id })}>删除</Menu.Item>
                      </Menu>
                    )}>
                      <button type="button" className="contact-sheet-icon-button" aria-label={`${column.name}列操作`}>···</button>
                    </Dropdown>
                  )}
                  <span className="contact-sheet-resizer" role="separator" aria-orientation="vertical" aria-label={`调整${column.name}列宽`} title="拖动调整列宽，双击恢复默认"
                    onMouseDown={(event) => startResize(event, column.id)}
                    onDoubleClick={(event) => {
                      event.stopPropagation()
                      const { [column.id]: _removed, ...rest } = widths
                      saveWidths(rest)
                    }} />
                </th>
              ))}
              {showAdd && (
                <th className="contact-sheet-add-col">
                  <button type="button" aria-label="新增列" onClick={() => addColumn(side)}>+</button>
                </th>
              )}
            </tr>
          </thead>
          <tbody>
            {department.rows.map((row, index) => (
              <tr key={row.id} data-align-row={`row:${row.id}`}>
                {columns.map((column, columnIndex) => {
                  if (isCovered(grids[side], index, columnIndex)) return null
                  const { rows: span, cols: columnSpan } = blockAt(grids[side], index, columnIndex)
                  const text = textOf(row, column.id)
                  const selected = range?.side === side && columnIndex + columnSpan - 1 >= range.c0 && columnIndex <= range.c1 && index <= range.r1 && index + span - 1 >= range.r0
                  const focusBlock = focus?.side === side ? blockAt(grids[side], focus.r, focus.c) : null
                  const active = focusBlock !== null && focusBlock.r === index && focusBlock.c === columnIndex
                  return (
                    <td key={column.id} rowSpan={span} colSpan={columnSpan} className={`${column.kind === 'people' ? 'contact-sheet-people' : 'contact-sheet-text'}${selected ? ' is-in-range' : ''}${active ? ' is-active' : ''}`}
                      onMouseDown={(event) => {
                        const target = event.target
                        if (event.button !== 0) return
                        if (target instanceof HTMLTextAreaElement || target instanceof HTMLInputElement || (target instanceof Element && target.closest('button'))) return
                        if (event.shiftKey) event.preventDefault()
                        event.currentTarget.closest<HTMLDivElement>('.contact-sheet-scroll')?.focus()
                        selectCell({ side, r: index, c: columnIndex }, event.shiftKey)
                      }}
                      onMouseEnter={(event) => {
                        if (event.buttons !== 1 || !anchor) return
                        // 拖进别的格子（含另一侧的表）就是在框选，整块区域都不让浏览器划选文字
                        if (anchor.side !== side || anchor.r !== index || anchor.c !== columnIndex) lockTextSelectionWhileRangeDragging(event.currentTarget.closest<HTMLElement>('.contact-sheet-departments'))
                        if (anchor.side === side) setFocus({ side, r: index, c: columnIndex })
                      }}
                      onDoubleClick={() => {
                        if (!editable(column)) { hintEdit(); return }
                        if (column.kind === 'people') setPeopleEdit({ rowIndex: index, column, text })
                        else setDraft({ key: `edit:${row.id}:${column.id}`, value: text })
                      }}
                      onContextMenu={(event) => openMenu(event, side, { side, r: index, c: columnIndex })}>
                      {draft?.key === `edit:${row.id}:${column.id}` ? (
                        <textarea className="contact-sheet-editor" ref={growToContent} aria-label={column.name} value={draft.value} autoFocus
                          onChange={(event) => { growToContent(event.target); setDraft({ key: draft.key, value: event.target.value }) }}
                          onKeyDown={(event) => event.stopPropagation()}
                          onBlur={() => { setDraft(null); writeText([{ rowIndex: index, column, text: draft.value }]) }} />
                      ) : column.kind === 'people' ? <People text={text} /> : text}
                    </td>
                  )
                })}
              </tr>
            ))}
            {manage && side === 'INTERNAL' && (
              <tr className="contact-sheet-new-row">
                <td colSpan={columns.length + 1}>
                  <input className="contact-sheet-new-input" aria-label="新增项目" value={project} placeholder="输入项目名后回车"
                    onChange={(event) => setProject(event.target.value)}
                    onKeyDown={(event) => {
                      if (event.key !== 'Enter' || !project.trim()) return
                      if (addRow(project)) setProject('')
                    }} />
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
    )
  }

  return (
    <div className="contact-sheet-departments">
      {notice}
      {peopleEdit && (
        <PeopleEditDialog title={peopleEdit.column.name} value={peopleEdit.text} seed={peopleEdit.seed} onCancel={() => setPeopleEdit(null)}
          onSave={(text) => { const target = peopleEdit; setPeopleEdit(null); writeText([{ rowIndex: target.rowIndex, column: target.column, text }]) }} />
      )}
      <div className="contact-sheet-tabs" role="tablist" aria-label="部门">
        {departments.map((item, index) => (
          <span key={item.id} className="contact-sheet-tab">
            <button type="button" role="tab" aria-selected={item.id === department.id} onClick={() => selectDepartment(item)}
              >
              {item.name}
            </button>
            {editSheet && departments.some((entry) => entry.canManage) && departments.length > 1 && item.id === department.id && (
              <span className="contact-sheet-tab-actions">
                <button type="button" aria-label="部门上移" title="部门前移一位" disabled={index === 0} onClick={() => moveDepartment(index, -1)}>←</button>
                <button type="button" aria-label="部门下移" title="部门后移一位" disabled={index === departments.length - 1} onClick={() => moveDepartment(index, 1)}>→</button>
              </span>
            )}
          </span>
        ))}
        {editSheet && <AddDepartment existing={departments} onAdd={addDepartment} />}
        <span className="contact-sheet-tab-tools">
          <span className="contact-sheet-layout-switch" role="group" aria-label="迅得与外包的排列">
            <button type="button" aria-pressed={layout === 'row'} title="左右排列" onClick={() => setLayout('row')}>左右</button>
            <button type="button" aria-pressed={layout === 'column'} title="上下排列" onClick={() => setLayout('column')}>上下</button>
          </span>
          {manage && (
            <Button size="mini" type="text" status="danger" onClick={() => record({ kind: 'deleteDepartment', departmentId: department.id })}>删除部门</Button>
          )}
          {editBar}
        </span>
      </div>
      <div ref={pairRef} className={`contact-sheet-pair${layout === 'column' ? ' is-stacked' : ''}`}>
        {sideTable('INTERNAL')}
        {sideTable('VENDOR')}
      </div>
      {menu && range?.side === menu.side && (
        <div ref={menuRef} className="contact-sheet-menu" role="menu" style={{ left: menu.x, top: menu.y }}>
          {menuEntries(menu.side).map((item) => (
            <button key={item.key} type="button" role="menuitem" onClick={() => { setMenu(null); item.run() }}>{item.label}</button>
          ))}
        </div>
      )}
    </div>
  )

  function menuEntries(side: SideName) {
    if (!department || !manage || !range || range.side !== side) return []
    const columns = side === 'INTERNAL' ? department.internalColumns : department.vendorColumns
    const items: { key: string; label: string; run: () => void }[] = [
      { key: 'copy', label: '复制单元格', run: () => copyCells(side) },
      { key: 'paste', label: '粘贴单元格', run: () => { void pasteCells(side, columns) } },
    ]
    // 合并/拆分按块进行：选区扩成整块后合成一个格子；跨列合并只在可横向合并的列上提供
    const grid = grids[side]
    const mergeable = range.c0 === range.c1 || columns.slice(range.c0, range.c1 + 1).every((column) => column.kind !== 'project' && column.kind !== 'vendorProject')
    if (mergeable && !isSingleBlock(grid, range)) items.push({ key: 'merge', label: '合并单元格', run: () => writeEdits(toCellEdits(side, mergeBlockEdits(grid, range))) })
    const splits = splitBlockEdits(grid, range)
    if (splits.length > 0) items.push({ key: 'split', label: '拆分单元格', run: () => writeEdits(toCellEdits(side, splits)) })
    items.push({ key: 'clear', label: '清空内容', run: () => clearRange(side) })
    const rowIds = department.rows.slice(range.r0, range.r1 + 1).map((row) => row.id)
    items.push({
      key: 'deleteRows', label: rowIds.length > 1 ? `删除这 ${rowIds.length} 行` : '删除此行',
      run: () => { if (record(...rowIds.map((rowId): SheetOp => ({ kind: 'deleteRow', rowId })))) { setAnchor(null); setFocus(null) } },
    })
    return items
  }
}
