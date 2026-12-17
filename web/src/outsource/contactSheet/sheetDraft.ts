import type { ContactColumn, ContactDepartment, ContactDepartmentRow } from './sheetApi'

/**
 * 编辑 → 保存：编辑期间的每一步修改都记成一条操作，页面把操作依次套在最近一次读到的联络表上显示；
 * 保存时一次提交全部操作，服务端在一个事务里按同样的规则重放。新建的部门、列和行用负数临时编号，
 * 后面的操作可以引用它们。别人先保存导致冲突时，重新读取的联络表会成为新的底稿，操作照样重放，
 * 已经不存在的目标被丢弃，所以用户的修改不会丢。
 */
export type SideName = 'INTERNAL' | 'VENDOR'
export interface DraftCell { rowId: number; columnId: number; text?: string; merge?: boolean; mergeLeft?: boolean }
export type SheetOp =
  | { kind: 'addDepartment'; orgId: number; name: string; newId: number; newColumnIds: number[] }
  | { kind: 'updateDepartment'; departmentId: number; internalTitle: string; vendorTitle: string; headerNote: string; vendorHeaderNote: string }
  | { kind: 'orderDepartments'; order: number[] }
  | { kind: 'deleteDepartment'; departmentId: number }
  | { kind: 'addColumn'; departmentId: number; side: SideName; newId: number }
  | { kind: 'renameColumn'; columnId: number; name: string }
  | { kind: 'orderColumns'; departmentId: number; side: SideName; order: number[] }
  | { kind: 'deleteColumn'; columnId: number }
  | { kind: 'addRow'; departmentId: number; project: string; newId: number }
  | { kind: 'deleteRow'; rowId: number }
  | { kind: 'cells'; cells: DraftCell[] }

/** 与服务端 StandardColumns 同序：新部门的列编号按这个顺序一一对应。 */
export const STANDARD_COLUMNS: { side: SideName; name: string; kind: string; sortNo: number }[] = [
  { side: 'INTERNAL', name: '项目', kind: 'project', sortNo: 10 },
  { side: 'INTERNAL', name: '窗口', kind: 'people', sortNo: 20 },
  { side: 'INTERNAL', name: '主管', kind: 'people', sortNo: 30 },
  { side: 'INTERNAL', name: '群聊名', kind: 'text', sortNo: 40 },
  { side: 'INTERNAL', name: '串接工作', kind: 'text', sortNo: 50 },
  { side: 'VENDOR', name: '厂商项目名', kind: 'vendorProject', sortNo: 10 },
  { side: 'VENDOR', name: '窗口', kind: 'people', sortNo: 20 },
  { side: 'VENDOR', name: '主管', kind: 'people', sortNo: 30 },
  { side: 'VENDOR', name: '备注', kind: 'text', sortNo: 40 },
]
export const MAX_SAVE_OPERATIONS = 500
export const MAX_ROWS_PER_SHEET = 200
export const MAX_DEPARTMENTS = 20
export const MAX_COLUMNS_PER_SIDE = 20
export const MAX_COLUMN_NAME_LENGTH = 32
export const PROJECT_RULE = '项目名不能为空且不超过 64 个字符'
export const PROJECT_CLEAR_HINT = '项目名不能清空；要删除这一行，请右键「删除此行」'

/** 与服务端 ValidateProject 一致：去掉首尾空白后 1–64 个字符（按 Unicode 字符计）。 */
export const validProject = (text: string) => {
  const project = text.trim()
  return project.length > 0 && [...project].length <= 64 ? project : null
}

const clip = (text: string) => text.length <= 64 ? text : text.slice(0, 64)
export const defaultInternalTitle = (departmentName: string) => clip(`迅得${departmentName}窗口`)
export const defaultVendorTitle = (vendorName: string) => clip(`${vendorName}窗口`)
export const sideColumnsOf = (department: ContactDepartment, side: SideName) =>
  side === 'INTERNAL' ? department.internalColumns : department.vendorColumns

const cloneDepartment = (department: ContactDepartment): ContactDepartment => ({
  ...department,
  internalColumns: department.internalColumns.map((column) => ({ ...column })),
  vendorColumns: department.vendorColumns.map((column) => ({ ...column })),
  rows: department.rows.map((row) => ({ ...row, cells: row.cells.map((cell) => ({ ...cell })) })),
})

/** 按给定顺序排，缺的（别人新加的）按原顺序补在后面，多的（已删的）去掉；顺序没变时返回 null。 */
function normalizeOrder(current: number[], requested: number[]) {
  const known = new Set(current)
  const order: number[] = []
  for (const id of requested) if (known.has(id) && !order.includes(id)) order.push(id)
  for (const id of current) if (!order.includes(id)) order.push(id)
  return order.every((id, index) => id === current[index]) ? null : order
}

const reorder = <T extends { id: number }>(items: T[], order: number[]) =>
  order.map((id) => items.find((item) => item.id === id)!)

/**
 * 把操作依次套在 base 上。返回显示用的联络表和实际可提交的操作：目标已不存在的操作被丢弃，
 * 顺序类操作按当前的部门/列补齐。不修改 base。
 */
export function replayOps(base: ContactDepartment[], ops: SheetOp[], vendorName: string) {
  let departments = base.map(cloneDepartment)
  const applied: SheetOp[] = []
  const departmentOf = (id: number) => departments.find((item) => item.id === id)
  const columnOwner = (columnId: number) => {
    for (const department of departments) {
      for (const side of ['INTERNAL', 'VENDOR'] as const) {
        const columns = sideColumnsOf(department, side)
        const index = columns.findIndex((column) => column.id === columnId)
        if (index >= 0) return { department, side, columns, index, column: columns[index] }
      }
    }
    return null
  }
  const rowOwner = (rowId: number) => {
    for (const department of departments) {
      const index = department.rows.findIndex((row) => row.id === rowId)
      if (index >= 0) return { department, index, row: department.rows[index] }
    }
    return null
  }

  for (const op of ops) {
    switch (op.kind) {
      case 'addDepartment': {
        if (op.newColumnIds.length !== STANDARD_COLUMNS.length || departments.some((item) => item.orgId === op.orgId || item.name === op.name)) continue
        const columns = STANDARD_COLUMNS.map((column, index): ContactColumn & { side: SideName } =>
          ({ id: op.newColumnIds[index], name: column.name, kind: column.kind, sortNo: column.sortNo, side: column.side }))
        const strip = ({ side: _side, ...column }: ContactColumn & { side: SideName }): ContactColumn => column
        departments = [...departments, {
          id: op.newId, name: op.name, orgId: op.orgId, version: 0, canManage: true,
          internalTitle: defaultInternalTitle(op.name), vendorTitle: defaultVendorTitle(vendorName), headerNote: '', vendorHeaderNote: '',
          internalColumns: columns.filter((column) => column.side === 'INTERNAL').map(strip),
          vendorColumns: columns.filter((column) => column.side === 'VENDOR').map(strip),
          rows: [],
        }]
        break
      }
      case 'updateDepartment': {
        const department = departmentOf(op.departmentId)
        if (!department) continue
        Object.assign(department, { internalTitle: op.internalTitle, vendorTitle: op.vendorTitle, headerNote: op.headerNote, vendorHeaderNote: op.vendorHeaderNote })
        break
      }
      case 'orderDepartments': {
        const order = normalizeOrder(departments.map((item) => item.id), op.order)
        if (!order) continue
        departments = reorder(departments, order)
        applied.push({ kind: 'orderDepartments', order })
        continue
      }
      case 'deleteDepartment': {
        if (!departmentOf(op.departmentId)) continue
        departments = departments.filter((item) => item.id !== op.departmentId)
        break
      }
      case 'addColumn': {
        const department = departmentOf(op.departmentId)
        if (!department) continue
        const columns = sideColumnsOf(department, op.side)
        const names = new Set(columns.map((column) => column.name))
        let name = '窗口'
        for (let n = 2; names.has(name); n += 1) name = `窗口${n}`
        columns.push({ id: op.newId, name, kind: 'people', sortNo: Math.max(0, ...columns.map((column) => column.sortNo)) + 10 })
        break
      }
      case 'renameColumn': {
        const owner = columnOwner(op.columnId)
        if (!owner || owner.column.name === op.name) continue
        owner.column.name = op.name
        break
      }
      case 'orderColumns': {
        const department = departmentOf(op.departmentId)
        if (!department) continue
        const columns = sideColumnsOf(department, op.side)
        const order = normalizeOrder(columns.map((column) => column.id), op.order)
        if (!order) continue
        const sorted = reorder(columns, order)
        if (op.side === 'INTERNAL') department.internalColumns = sorted
        else department.vendorColumns = sorted
        applied.push({ ...op, order })
        continue
      }
      case 'deleteColumn': {
        const owner = columnOwner(op.columnId)
        if (!owner || owner.column.kind === 'project') continue
        owner.columns.splice(owner.index, 1)
        for (const row of owner.department.rows) row.cells = row.cells.filter((cell) => cell.columnId !== op.columnId)
        break
      }
      case 'addRow': {
        const department = departmentOf(op.departmentId)
        if (!department) continue
        department.rows.push({
          id: op.newId, version: 0,
          cells: [...department.internalColumns, ...department.vendorColumns].map((column) =>
            ({ columnId: column.id, text: column.kind === 'project' ? op.project : '', mergeUp: false, mergeLeft: false })),
        })
        break
      }
      case 'deleteRow': {
        const owner = rowOwner(op.rowId)
        if (!owner) continue
        owner.department.rows.splice(owner.index, 1)
        break
      }
      case 'cells': {
        const cells = op.cells.flatMap((edit) => {
          const column = columnOwner(edit.columnId)
          const row = rowOwner(edit.rowId)
          return column && row && column.department === row.department ? [{ edit, column, row: row.row }] : []
        })
        if (cells.length === 0) continue
        applyCells(cells)
        applied.push({ kind: 'cells', cells: cells.map((item) => item.edit) })
        continue
      }
    }
    applied.push(op)
  }
  return { departments, ops: applied }
}

type CellTarget = {
  edit: DraftCell
  column: { department: ContactDepartment; columns: ContactColumn[]; index: number; column: ContactColumn }
  row: ContactDepartmentRow
}

/** 与服务端 ApplyCellsCoreAsync 相同：先写全部文字和左右合并，再按上一行的最终文字决定上下合并。 */
function applyCells(targets: CellTarget[]) {
  const cellAt = (row: ContactDepartmentRow, columnId: number) => {
    let cell = row.cells.find((item) => item.columnId === columnId)
    if (!cell) {
      cell = { columnId, text: '', mergeUp: false, mergeLeft: false }
      row.cells.push(cell)
    }
    return cell
  }
  for (const { edit, column, row } of targets) {
    const cell = cellAt(row, column.column.id)
    if (edit.mergeLeft !== undefined) cell.mergeLeft = edit.mergeLeft
    if (edit.text !== undefined) cell.text = edit.text
  }
  for (const { edit, column, row } of targets) {
    const rows = column.department.rows
    const index = rows.indexOf(row)
    const cell = cellAt(row, column.column.id)
    if (edit.merge !== undefined) {
      cell.mergeUp = edit.merge && index > 0
      continue
    }
    if (edit.text === undefined || !['text', 'project', 'vendorProject'].includes(column.column.kind)) continue
    const right = column.columns[column.index + 1]
    if (cell.mergeLeft || (right && row.cells.find((item) => item.columnId === right.id)?.mergeLeft)) continue
    const above = index > 0 ? rows[index - 1].cells.find((item) => item.columnId === column.column.id)?.text ?? '' : ''
    cell.mergeUp = cell.text.length > 0 && cell.text === above
  }
}

/** 保存请求：操作原样提交，另附被改到的既有部门和行在编辑开始时的版本（别人改过就整体冲突）。 */
export function saveRequestOf(base: ContactDepartment[], ops: SheetOp[], sheetVersion: number) {
  const departmentById = new Map(base.map((department) => [department.id, department]))
  const departmentOfColumn = new Map<number, ContactDepartment>()
  const rowById = new Map<number, ContactDepartmentRow>()
  for (const department of base) {
    for (const column of [...department.internalColumns, ...department.vendorColumns]) departmentOfColumn.set(column.id, department)
    for (const row of department.rows) rowById.set(row.id, row)
  }
  const departments = new Map<number, number>()
  const rows = new Map<number, number>()
  const touchDepartment = (department: ContactDepartment | undefined) => { if (department) departments.set(department.id, department.version) }
  const touchRow = (id: number) => { const row = rowById.get(id); if (row) rows.set(row.id, row.version) }
  for (const op of ops) {
    switch (op.kind) {
      case 'updateDepartment': case 'deleteDepartment': case 'addColumn': case 'orderColumns': case 'addRow':
        touchDepartment(departmentById.get(op.departmentId)); break
      case 'renameColumn': case 'deleteColumn':
        touchDepartment(departmentOfColumn.get(op.columnId)); break
      case 'deleteRow':
        touchRow(op.rowId); break
      case 'cells':
        for (const cell of op.cells) touchRow(cell.rowId)
        break
      default: break
    }
  }
  return {
    expectedSheetVersion: sheetVersion,
    departments: [...departments].map(([id, version]) => ({ id, version })),
    rows: [...rows].map(([id, version]) => ({ id, version })),
    operations: ops.map((op) => {
      if (op.kind !== 'addDepartment') return op
      const { name: _name, ...wire } = op
      return wire
    }),
  }
}

/** 保存前提示会删掉什么：已保存的部门、列、行里，草稿中不再存在的那些。没有删除时返回 null。 */
export function deletionSummary(base: ContactDepartment[], draft: ContactDepartment[]) {
  const draftById = new Map(draft.map((department) => [department.id, department]))
  const removedDepartments: string[] = []
  let removedColumns = 0
  let removedRows = 0
  for (const department of base) {
    const kept = draftById.get(department.id)
    if (!kept) { removedDepartments.push(department.name); continue }
    const columns = new Set([...kept.internalColumns, ...kept.vendorColumns].map((column) => column.id))
    removedColumns += [...department.internalColumns, ...department.vendorColumns].filter((column) => !columns.has(column.id)).length
    const rows = new Set(kept.rows.map((row) => row.id))
    removedRows += department.rows.filter((row) => !rows.has(row.id)).length
  }
  const parts = [
    ...removedDepartments.map((name) => `部门「${name}」`),
    ...(removedColumns > 0 ? [`${removedColumns} 列`] : []),
    ...(removedRows > 0 ? [`${removedRows} 行`] : []),
  ]
  return parts.length === 0 ? null : `将删除：${parts.join('、')}。保存后不可恢复。`
}
