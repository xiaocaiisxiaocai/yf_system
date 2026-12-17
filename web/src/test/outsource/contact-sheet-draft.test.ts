import { describe, expect, it } from 'vitest'
import type { ContactDepartment } from '../../outsource/contactSheet/sheetApi'
import { deletionSummary, replayOps, saveRequestOf, validProject, type SheetOp } from '../../outsource/contactSheet/sheetDraft'

const cell = (columnId: number, text: string, mergeUp = false) => ({ columnId, text, mergeUp, mergeLeft: false })

function base(): ContactDepartment[] {
  return [{
    id: 3, orgId: 30, canManage: true, name: '电控', version: 4, internalTitle: '迅得电控窗口', vendorTitle: '甲厂商窗口', headerNote: '', vendorHeaderNote: '',
    internalColumns: [
      { id: 1, name: '项目', kind: 'project', sortNo: 10 },
      { id: 2, name: '窗口', kind: 'people', sortNo: 20 },
      { id: 3, name: '群聊名', kind: 'text', sortNo: 30 },
    ],
    vendorColumns: [{ id: 9, name: '厂商项目名', kind: 'vendorProject', sortNo: 10 }],
    rows: [
      { id: 11, version: 3, cells: [cell(1, 'BOM'), cell(2, '张三'), cell(3, '甲群'), cell(9, '')] },
      { id: 12, version: 7, cells: [cell(1, '机构'), cell(2, ''), cell(3, '乙群'), cell(9, '')] },
    ],
  }, {
    id: 5, orgId: 50, canManage: false, name: '采购', version: 2, internalTitle: '迅得采购窗口', vendorTitle: '甲厂商窗口', headerNote: '', vendorHeaderNote: '',
    internalColumns: [{ id: 21, name: '项目', kind: 'project', sortNo: 10 }], vendorColumns: [], rows: [],
  }]
}

const textAt = (department: ContactDepartment, rowId: number, columnId: number) =>
  department.rows.find((row) => row.id === rowId)?.cells.find((item) => item.columnId === columnId)

describe('contact sheet draft', () => {
  it('replays new departments, columns and rows by their temporary ids without touching the loaded sheet', () => {
    const loaded = base()
    const ops: SheetOp[] = [
      { kind: 'addDepartment', orgId: 60, name: '生管', newId: -1, newColumnIds: [-2, -3, -4, -5, -6, -7, -8, -9, -10] },
      { kind: 'addRow', departmentId: -1, project: 'PLC', newId: -11 },
      { kind: 'cells', cells: [{ rowId: -11, columnId: -3, text: '李四' }] },
      { kind: 'addColumn', departmentId: 3, side: 'INTERNAL', newId: -12 },
      { kind: 'renameColumn', columnId: 3, name: '群名' },
      { kind: 'orderDepartments', order: [-1, 3, 5] },
    ]
    const { departments, ops: applied } = replayOps(loaded, ops, '甲厂商')
    expect(applied).toEqual(ops)
    expect(departments.map((item) => item.name)).toEqual(['生管', '电控', '采购'])
    const added = departments[0]
    expect(added).toMatchObject({ internalTitle: '迅得生管窗口', vendorTitle: '甲厂商窗口', canManage: true })
    expect(added.internalColumns.map((column) => column.name)).toEqual(['项目', '窗口', '主管', '群聊名', '串接工作'])
    expect(added.vendorColumns.map((column) => column.id)).toEqual([-7, -8, -9, -10])
    expect(textAt(added, -11, -2)?.text).toBe('PLC')
    expect(textAt(added, -11, -3)?.text).toBe('李四')
    expect(departments[1].internalColumns.map((column) => column.name)).toEqual(['项目', '窗口', '群名', '窗口2'])
    expect(loaded[0].internalColumns.map((column) => column.name)).toEqual(['项目', '窗口', '群聊名'])
  })

  it('merges a text cell with the one above when the text matches, like the server', () => {
    const { departments } = replayOps(base(), [
      { kind: 'cells', cells: [{ rowId: 12, columnId: 3, text: '甲群' }, { rowId: 12, columnId: 2, text: '张三' }] },
    ], '甲厂商')
    expect(textAt(departments[0], 12, 3)?.mergeUp).toBe(true)
    // 人员格不自动合并
    expect(textAt(departments[0], 12, 2)?.mergeUp).toBe(false)
    const split = replayOps(base(), [{ kind: 'cells', cells: [{ rowId: 12, columnId: 3, text: '甲群', merge: false }] }], '甲厂商')
    expect(textAt(split.departments[0], 12, 3)?.mergeUp).toBe(false)
  })

  it('drops what no longer exists after a reload and completes reorders with new items', () => {
    const ops: SheetOp[] = [
      { kind: 'cells', cells: [{ rowId: 11, columnId: 3, text: '新群' }, { rowId: 99, columnId: 3, text: '已删行' }] },
      { kind: 'deleteRow', rowId: 98 },
      { kind: 'orderColumns', departmentId: 3, side: 'INTERNAL', order: [3, 1, 2] },
      { kind: 'orderDepartments', order: [5, 3] },
      { kind: 'renameColumn', columnId: 77, name: '不存在' },
    ]
    const reloaded = base()
    reloaded[0].internalColumns.push({ id: 4, name: '别人加的列', kind: 'people', sortNo: 40 })
    reloaded.push({ ...reloaded[1], id: 6, orgId: 70, name: '别人加的部门' })
    const { departments, ops: applied } = replayOps(reloaded, ops, '甲厂商')
    expect(applied).toEqual([
      { kind: 'cells', cells: [{ rowId: 11, columnId: 3, text: '新群' }] },
      { kind: 'orderColumns', departmentId: 3, side: 'INTERNAL', order: [3, 1, 2, 4] },
      { kind: 'orderDepartments', order: [5, 3, 6] },
    ])
    expect(departments.map((item) => item.id)).toEqual([5, 3, 6])
  })

  it('sends the versions of the existing departments and rows it changes, and nothing for new ones', () => {
    const ops: SheetOp[] = [
      { kind: 'addDepartment', orgId: 60, name: '生管', newId: -1, newColumnIds: [-2, -3, -4, -5, -6, -7, -8, -9, -10] },
      { kind: 'addRow', departmentId: -1, project: 'PLC', newId: -11 },
      { kind: 'cells', cells: [{ rowId: 12, columnId: 3, text: '新群' }, { rowId: -11, columnId: -3, text: '李四' }] },
      { kind: 'deleteColumn', columnId: 2 },
      { kind: 'orderDepartments', order: [-1, 3, 5] },
    ]
    const request = saveRequestOf(base(), ops, 9)
    expect(request.expectedSheetVersion).toBe(9)
    expect(request.departments).toEqual([{ id: 3, version: 4 }])
    expect(request.rows).toEqual([{ id: 12, version: 7 }])
    expect(request.operations[0]).toEqual({ kind: 'addDepartment', orgId: 60, newId: -1, newColumnIds: [-2, -3, -4, -5, -6, -7, -8, -9, -10] })
  })

  it('summarizes what a save deletes', () => {
    const loaded = base()
    const { departments } = replayOps(loaded, [
      { kind: 'deleteRow', rowId: 11 },
      { kind: 'deleteColumn', columnId: 3 },
      { kind: 'deleteDepartment', departmentId: 5 },
      { kind: 'deleteColumn', columnId: 1 },
    ], '甲厂商')
    expect(deletionSummary(loaded, departments)).toBe('将删除：部门「采购」、1 列、1 行。保存后不可恢复。')
    expect(deletionSummary(loaded, loaded)).toBeNull()
  })

  it('accepts project names of 1 to 64 characters only', () => {
    expect(validProject('  BOM ')).toBe('BOM')
    expect(validProject('   ')).toBeNull()
    expect(validProject('项'.repeat(64))).toBe('项'.repeat(64))
    expect(validProject('项'.repeat(65))).toBeNull()
  })
})
