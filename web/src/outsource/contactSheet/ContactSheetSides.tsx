import { useState, type ClipboardEvent } from 'react'
import { Button, Input, Modal, Space } from '@arco-design/web-react'
import { parseClipboardText, parsePeople, stripExcelQuotes } from './sheetMerge'
import {
  sheetApi,
  type ContactColumn, type ContactDepartment, type ContactDepartmentRow,
} from './sheetApi'

type SideName = 'INTERNAL' | 'VENDOR'
type ViewName = 'both' | 'internal' | 'vendor'

const cellOf = (row: ContactDepartmentRow, columnId: number) => row.cells.find((cell) => cell.columnId === columnId)
const textOf = (row: ContactDepartmentRow, columnId: number) => cellOf(row, columnId)?.text ?? ''

function spanOf(rows: ContactDepartmentRow[], columnId: number, index: number) {
  if (cellOf(rows[index], columnId)?.mergeUp) return 0
  let span = 1
  for (let next = index + 1; next < rows.length; next += 1) {
    if (!cellOf(rows[next], columnId)?.mergeUp) break
    span += 1
  }
  return span
}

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
            {person.phone && <div><span>电话：</span>{person.phone}</div>}
            {person.email && <div><span>邮箱：</span>{person.email}</div>}
            {person.wechat && <div><span>微信：</span>{person.wechat}</div>}
          </div>
        </div>
      ))}
    </>
  )
}

/** 一家厂商当前部门的联络表：上面是部门，下面是总表 / 迅得 / 外包，总表左右各一张表。 */
export default function ContactSheetSides({
  vendorId, vendorName, departments, sheetVersion, canManage = false, vendorMode = false, onReload,
  onSaveVendorNote, onEditVendorProject,
}: {
  vendorId?: number
  vendorName: string
  departments: ContactDepartment[]
  sheetVersion?: number
  canManage?: boolean
  /** 厂商门户：窗口格只读，只能改本侧说明和厂商项目名。 */
  vendorMode?: boolean
  onReload?: () => Promise<void>
  onSaveVendorNote?: (departmentId: number, expectedVersion: number, text: string) => Promise<void>
  onEditVendorProject?: (row: ContactDepartmentRow, columnId: number, text: string) => Promise<void>
}) {
  const [departmentId, setDepartmentId] = useState(departments[0]?.id)
  const [view, setView] = useState<ViewName>('both')
  const [newName, setNewName] = useState<string | null>(null)
  const [draft, setDraft] = useState<{ key: string; value: string } | null>(null)
  const [project, setProject] = useState('')
  const department = departments.find((item) => item.id === departmentId) ?? departments[0]
  if (!department) return null
  const manage = canManage && !vendorMode && vendorId !== undefined

  const reload = async (task: () => Promise<unknown>) => {
    try { await task() } finally { await onReload?.() }
  }
  const editable = (column: ContactColumn) => {
    if (vendorMode) return column.kind === 'vendorProject'
    return manage
  }

  const saveCell = async (row: ContactDepartmentRow, column: ContactColumn, value: string) => {
    const text = stripExcelQuotes(value).trim()
    if (text === textOf(row, column.id)) return
    if (vendorMode && column.kind === 'vendorProject') {
      await onEditVendorProject?.(row, column.id, text)
      return
    }
    if (vendorId === undefined) return
    await reload(() => sheetApi.saveColumnCells(vendorId, [{ rowId: row.id, columnId: column.id, expectedVersion: row.version, text }]))
  }

  const pasteInto = (event: ClipboardEvent<HTMLDivElement>, side: SideName, columns: ContactColumn[]) => {
    if (event.target instanceof HTMLTextAreaElement || event.target instanceof HTMLInputElement) return
    event.stopPropagation()
    if (!draft?.key.startsWith(`${side}:`)) return
    event.preventDefault()
    const [rowIndex, columnIndex] = draft.key.split(':').slice(1).map(Number)
    const matrix = parseClipboardText(event.clipboardData.getData('text/plain'))
    const edits: { rowId: number; columnId: number; expectedVersion: number; text: string }[] = []
    matrix.forEach((line, rowOffset) => {
      const row = department.rows[rowIndex + rowOffset]
      if (!row) return
      line.forEach((value, columnOffset) => {
        const column = columns[columnIndex + columnOffset]
        if (!column || !editable(column)) return
        edits.push({ rowId: row.id, columnId: column.id, expectedVersion: row.version, text: stripExcelQuotes(value).trim() })
      })
    })
    if (edits.length === 0) return
    if (vendorMode) {
      const first = edits[0]
      const column = columns.find((item) => item.id === first.columnId)
      const row = department.rows.find((item) => item.id === first.rowId)
      if (column && row) void onEditVendorProject?.(row, column.id, first.text)
      return
    }
    if (vendorId === undefined) return
    void reload(() => sheetApi.saveColumnCells(vendorId, edits))
  }

  const sideTable = (side: SideName) => {
    const columns = side === 'INTERNAL' ? department.internalColumns : department.vendorColumns
    const title = side === 'INTERNAL' ? department.internalTitle : department.vendorTitle
    const note = side === 'INTERNAL' ? department.headerNote : department.vendorHeaderNote
    const noteKey = `note:${side}`
    const showAdd = manage
    return (
      <div key={side} className="contact-sheet-scroll" onPaste={(event) => pasteInto(event, side, columns)}>
        <table className="contact-sheet is-side" aria-label={side === 'INTERNAL' ? '迅得联络表' : '外包联络表'}>
          <thead>
            <tr>
              <th colSpan={columns.length + (showAdd ? 1 : 0)} className={side === 'INTERNAL' ? 'contact-sheet-group-internal' : 'contact-sheet-group-vendor'}
                onDoubleClick={() => { if (manage) setDraft({ key: `title:${side}`, value: title }) }}>
                {draft?.key === `title:${side}` ? (
                  <input className="contact-sheet-new-input" aria-label="侧标题" value={draft.value} autoFocus
                    onChange={(event) => setDraft({ key: draft.key, value: event.target.value })}
                    onBlur={() => { const value = draft.value.trim(); setDraft(null); if (value && value !== title) void reload(() => sheetApi.updateDepartment(vendorId!, department, side === 'INTERNAL' ? { internalTitle: value } : { vendorTitle: value })) }} />
                ) : (title || (side === 'INTERNAL' ? '迅得研发窗口' : `${vendorName}窗口`))}
              </th>
            </tr>
            <tr>
              {columns.map((column) => (
                <th key={column.id} className={column.kind === 'people' ? 'is-people' : undefined}
                  onDoubleClick={() => { if (manage) setDraft({ key: `column:${column.id}`, value: column.name }) }}>
                  {draft?.key === `column:${column.id}` ? (
                    <input className="contact-sheet-new-input" aria-label="列名" value={draft.value} autoFocus
                      onChange={(event) => setDraft({ key: draft.key, value: event.target.value })}
                      onBlur={() => { const value = draft.value.trim(); setDraft(null); if (value && value !== column.name) void reload(() => sheetApi.renameColumn(vendorId!, column.id, value, department.version)) }} />
                  ) : column.name}
                  {manage && column.kind !== 'project' && (
                    <button type="button" className="contact-sheet-icon-button" aria-label={`删除${column.name}`} onClick={() => Modal.confirm({
                      title: `删除列「${column.name}」`, content: '这一列里的内容会一起删除。', okText: '删除', okButtonProps: { status: 'danger' },
                      onOk: () => sheetApi.deleteColumn(vendorId!, column.id, department.version).then(() => onReload?.()),
                    })}>×</button>
                  )}
                </th>
              ))}
              {showAdd && (
                <th className="contact-sheet-add-col">
                  <button type="button" aria-label="新增列" onClick={() => void reload(() => sheetApi.createColumn(vendorId!, department.id, side, department.version))}>+</button>
                </th>
              )}
            </tr>
          </thead>
          <tbody>
            <tr className="contact-sheet-note-row">
              <td colSpan={columns.length + (showAdd ? 1 : 0)}
                onDoubleClick={() => {
                  if (side === 'VENDOR' && (vendorMode || manage)) setDraft({ key: noteKey, value: note })
                  if (side === 'INTERNAL' && manage) setDraft({ key: noteKey, value: note })
                }}>
                {draft?.key === noteKey ? (
                  <textarea className="contact-sheet-editor" aria-label="表头说明" value={draft.value} autoFocus rows={3}
                    onChange={(event) => setDraft({ key: noteKey, value: event.target.value })}
                    onBlur={() => {
                      const value = stripExcelQuotes(draft.value).trim()
                      setDraft(null)
                      if (value === note.trim()) return
                      if (vendorMode) { void onSaveVendorNote?.(department.id, department.version, value); return }
                      void reload(() => sheetApi.updateDepartment(vendorId!, department, side === 'INTERNAL' ? { headerNote: value } : { vendorHeaderNote: value }))
                    }} />
                ) : (note ? `表头说明：${note}` : <span className="contact-sheet-muted-inline">表头说明：双击填写（如网址、部门主管）</span>)}
              </td>
            </tr>
            {department.rows.map((row, index) => (
              <tr key={row.id}>
                {columns.map((column, columnIndex) => {
                  const span = spanOf(department.rows, column.id, index)
                  if (span === 0) return null
                  const text = textOf(row, column.id)
                  const key = `${side}:${index}:${columnIndex}`
                  return (
                    <td key={column.id} rowSpan={span} className={column.kind === 'people' ? 'contact-sheet-people' : 'contact-sheet-text'}
                      onClick={() => setDraft((current) => current?.key.startsWith('note:') || current?.key.startsWith('column:') || current?.key.startsWith('title:') ? current : { key, value: text })}
                      onDoubleClick={() => { if (editable(column)) setDraft({ key: `edit:${row.id}:${column.id}`, value: text }) }}>
                      {draft?.key === `edit:${row.id}:${column.id}` ? (
                        <textarea className="contact-sheet-editor" aria-label={column.name} value={draft.value} autoFocus
                          onChange={(event) => setDraft({ key: draft.key, value: event.target.value })}
                          onBlur={() => { const value = draft.value; setDraft(null); void saveCell(row, column, value) }} />
                      ) : column.kind === 'people' ? <People text={text} /> : text}
                    </td>
                  )
                })}
              </tr>
            ))}
            {manage && side === (view === 'vendor' ? 'VENDOR' : 'INTERNAL') && (
              <tr className="contact-sheet-new-row">
                <td colSpan={columns.length + 1}>
                  <input className="contact-sheet-new-input" aria-label="新增项目" value={project} placeholder="输入项目名后回车"
                    onChange={(event) => setProject(event.target.value)}
                    onKeyDown={(event) => {
                      if (event.key !== 'Enter') return
                      const name = project.trim()
                      if (!name) return
                      setProject('')
                      void reload(() => sheetApi.createDepartmentRow(vendorId!, department.id, name))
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
      <div className="contact-sheet-tabs" role="tablist" aria-label="部门">
        {departments.map((item, index) => (
          <span key={item.id} className="contact-sheet-tab">
            <button type="button" role="tab" aria-selected={item.id === department.id} onClick={() => setDepartmentId(item.id)}
              onDoubleClick={() => { if (manage) setDraft({ key: `dept:${item.id}`, value: item.name }) }}>
              {draft?.key === `dept:${item.id}` ? (
                <input aria-label="部门名称" value={draft.value} autoFocus
                  onClick={(event) => event.stopPropagation()}
                  onChange={(event) => setDraft({ key: draft.key, value: event.target.value })}
                  onBlur={() => { const value = draft.value.trim(); setDraft(null); if (value && value !== item.name) void reload(() => sheetApi.updateDepartment(vendorId!, item, { name: value })) }} />
              ) : item.name}
            </button>
            {manage && departments.length > 1 && item.id === department.id && (
              <span className="contact-sheet-tab-actions">
                <button type="button" aria-label="部门上移" disabled={index === 0} onClick={() => {
                  const ids = departments.map((entry) => entry.id)
                  ;[ids[index - 1], ids[index]] = [ids[index], ids[index - 1]]
                  void reload(() => sheetApi.orderDepartments(vendorId!, ids))
                }}>←</button>
                <button type="button" aria-label="部门下移" disabled={index === departments.length - 1} onClick={() => {
                  const ids = departments.map((entry) => entry.id)
                  ;[ids[index + 1], ids[index]] = [ids[index], ids[index + 1]]
                  void reload(() => sheetApi.orderDepartments(vendorId!, ids))
                }}>→</button>
              </span>
            )}
          </span>
        ))}
        {manage && (newName === null ? (
          <Button size="mini" type="text" onClick={() => setNewName('')}>新增部门</Button>
        ) : (
          <Space size={4}>
            <Input size="mini" aria-label="新部门名称" value={newName} autoFocus onChange={setNewName} style={{ width: 120 }} />
            <Button size="mini" type="primary" onClick={() => { const name = newName.trim(); if (!name) return; setNewName(null); void reload(() => sheetApi.createDepartment(vendorId!, name, sheetVersion ?? 0)) }}>添加</Button>
          </Space>
        ))}
        {manage && departments.length > 1 && (
          <Button size="mini" type="text" status="danger" onClick={() => Modal.confirm({
            title: `删除部门「${department.name}」`,
            content: department.rows.length > 0 ? '该部门还有联络行，确认后会一并删除。' : '删除后不可恢复。',
            okText: '删除', okButtonProps: { status: 'danger' },
            onOk: () => sheetApi.deleteDepartment(vendorId!, department.id, department.version, department.rows.length > 0).then(() => onReload?.()),
          })}>删除部门</Button>
        )}
      </div>
      <div className="contact-sheet-tabs" role="tablist" aria-label="分侧">
        {([['both', '总表'], ['internal', '迅得'], ['vendor', '外包']] as const).map(([key, label]) => (
          <button key={key} type="button" role="tab" aria-selected={view === key} onClick={() => setView(key)}>{label}</button>
        ))}
      </div>
      <div className={view === 'both' ? 'contact-sheet-pair' : undefined}>
        {view !== 'vendor' && sideTable('INTERNAL')}
        {view !== 'internal' && sideTable('VENDOR')}
      </div>
    </div>
  )
}
