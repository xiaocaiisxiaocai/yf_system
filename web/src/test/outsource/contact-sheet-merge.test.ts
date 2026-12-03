import { describe, expect, it } from 'vitest'
import {
  FIELD_BITS, editsForCell, mergeEdits, mergeGroup, mergesWithAbove, parseClipboardText, normalizePeopleText, parseExcelBlock, parsePeople, rowSpans, splitEdits, stripExcelQuotes, toClipboardText,
  type MergeRow,
} from '../../outsource/contactSheet/sheetMerge'

const row = (id: number, project: string, patch: Partial<MergeRow> = {}): MergeRow => ({
  id, version: id * 10, mergeUp: 0, project, groupChat: '', remark: '', internalNote: '',
  internalWindow: '', internalManager: '', vendorWindow: '', vendorManager: '', ...patch,
})

describe('merged cells', () => {
  const rows = [
    row(1, '甲', { groupChat: '群' }),
    row(2, '乙', { groupChat: '群', mergeUp: FIELD_BITS.groupChat }),
    row(3, '丙', { groupChat: '群', mergeUp: FIELD_BITS.groupChat }),
    row(4, '丁', { groupChat: '别的群', mergeUp: FIELD_BITS.groupChat }),
  ]

  it('merges only marked cells whose content still equals the cell above', () => {
    expect(mergesWithAbove(rows, 'groupChat', 1)).toBe(true)
    expect(mergesWithAbove(rows, 'groupChat', 3)).toBe(false)
    expect(mergesWithAbove(rows, 'project', 1)).toBe(false)
    expect(mergesWithAbove(rows, 'groupChat', 0)).toBe(false)
    expect(rowSpans(rows, 'groupChat')).toEqual([3, 0, 0, 1])
    expect(mergeGroup(rows, 'groupChat', 2)).toEqual({ start: 0, end: 2 })
  })

  it('writes a merged cell into every row of its group, only the lower rows marked as merged', () => {
    expect(editsForCell(rows, 'groupChat', 1, '新群')).toEqual([
      { rowId: 1, expectedVersion: 10, field: 'groupChat', text: '新群', merge: undefined },
      { rowId: 2, expectedVersion: 20, field: 'groupChat', text: '新群', merge: true },
      { rowId: 3, expectedVersion: 30, field: 'groupChat', text: '新群', merge: true },
    ])
    expect(editsForCell(rows, 'project', 3, '新')).toEqual([{ rowId: 4, expectedVersion: 40, field: 'project', text: '新', merge: undefined }])
  })

  it('merges a selection by filling the top cell down and splits by clearing the marks', () => {
    const people = [
      row(1, '甲', { internalWindow: '窗口' }),
      row(2, '乙'),
    ]
    expect(mergeEdits(people, 'internalWindow', 0, 1)).toEqual([
      { rowId: 2, expectedVersion: 20, field: 'internalWindow', text: '窗口', merge: true },
    ])
    expect(mergeEdits(rows, 'remark', 1, 2)).toEqual([
      { rowId: 3, expectedVersion: 30, field: 'remark', text: '', merge: true },
    ])
    // A selection that touches an existing merged cell grows to cover the whole group.
    expect(mergeEdits(rows, 'groupChat', 2, 3).map((edit) => edit.rowId)).toEqual([2, 3, 4])
    expect(splitEdits(rows, 'groupChat', 0)).toEqual([
      { rowId: 2, expectedVersion: 20, field: 'groupChat', merge: false },
      { rowId: 3, expectedVersion: 30, field: 'groupChat', merge: false },
    ])
    expect(splitEdits(rows, 'project', 0)).toEqual([])
  })
})

describe('people text', () => {
  it('splits people into name and detail lines and writes the canonical format back', () => {
    expect(parsePeople('王小明\n电话：1\n邮箱：a@b.c\n\n电控课')).toEqual([
      { name: '王小明', notes: [], phone: '1', email: 'a@b.c', wechat: '', others: [] },
      { name: '电控课', notes: [], phone: '', email: '', wechat: '', others: [] },
    ])
    expect(normalizePeopleText('王小明\n电话：1\n邮箱：a@b.c\n\n电控课')).toBe('王小明\n电话：1\n邮箱：a@b.c\n\n电控课')
  })

  it('keeps other contact methods (QQ, landline…) with the person instead of starting a new one', () => {
    const text = ['王小明', '电话：1', '微信：wx', 'QQ：12345', '座机：0755-1234'].join('\n')
    expect(parsePeople(text)).toEqual([{ name: '王小明', notes: [], phone: '1', email: '', wechat: 'wx', others: ['QQ：12345', '座机：0755-1234'] }])
    expect(normalizePeopleText(text)).toBe(text)
  })

  it('accepts cells pasted straight from Excel (name and phone on one line, no blank line between people, empty detail lines)', () => {
    const pasted = '黄玉兰\t电话：15928334696\n\t邮箱：yulan@example.com\n\t微信：\n李飞\t电话：1832784327\n\t邮箱：\n\t微信：'
    expect(normalizePeopleText(pasted)).toBe('黄玉兰\n电话：15928334696\n邮箱：yulan@example.com\n\n李飞\n电话：1832784327')
  })

  it('strips the quotes Excel wraps around multi-line cells, and only those', () => {
    expect(stripExcelQuotes('"甲\n乙"')).toBe('甲\n乙')
    expect(stripExcelQuotes('"单行"')).toBe('"单行"')
    expect(stripExcelQuotes('"甲\n"乙"\n丙"')).toBe('"甲\n"乙"\n丙"')
  })
})

describe('clipboard text', () => {
  it('round-trips cells with tabs, quotes and line breaks', () => {
    const matrix = [['项目', '多行\n文字', '带"引号"'], ['', 'a\tb', '末尾']]
    expect(parseClipboardText(toClipboardText(matrix))).toEqual(matrix)
  })

  it('reads what Excel puts on the clipboard', () => {
    expect(parseClipboardText('a\tb\r\nc\td\r\n')).toEqual([['a', 'b'], ['c', 'd']])
    expect(parseClipboardText('"x\r\ny"\tz')).toEqual([['x\ny', 'z']])
    expect(parseClipboardText('单个')).toEqual([['单个']])
    expect(parseClipboardText('')).toEqual([])
  })
})

describe('parseExcelBlock', () => {
  const sheet = [
    ['迅得研发电控窗口', '', '', '', '', '', ''],
    ['项目', '窗口', '', '主管', '', '群聊名', '串接工作'],
    ['EPVC2.0', '网址： http://x', '', '', '', '部门主管：周', ''],
    ['BOM', '黄玉兰', '电话: 15928334696', '谢海涛', '电话: 17802088994', '微信：沃特邦群', '工令BOM'],
    ['', '', '邮箱: yulan@x.com', '', '邮箱: ', '', ''],
    ['', '', '微信: ', '', '微信: ', '', ''],
    ['ROBOV PC程式', '刘一凡', '电话: 15862380182', '', '', '', ''],
    ['', '', '邮箱: ', '', '', '', ''],
    ['', '', '微信: YDJ178179', '', '', '', ''],
  ]
  it('turns the original three-lines-per-project layout into project/window/manager/chat columns', () => {
    expect(parseExcelBlock(sheet)).toEqual([
      ['BOM', '黄玉兰\n电话：15928334696\n邮箱：yulan@x.com', '谢海涛\n电话：17802088994', '微信：沃特邦群'],
      ['ROBOV PC程式', '刘一凡\n电话：15862380182\n微信：YDJ178179', '', ''],
    ])
  })
  it('leaves ordinary pasted cells alone', () => {
    expect(parseExcelBlock([['机构二', '新群']])).toBeNull()
  })
})
