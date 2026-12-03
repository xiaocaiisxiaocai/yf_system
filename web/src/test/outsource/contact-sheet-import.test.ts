import { describe, expect, it } from 'vitest'
import { createExcelWorkbook } from '../../utils/excelWorkbook'
import * as XLSX from 'xlsx'
import { SHEET_HEADERS, handoffOf, headerNoteOf, readContactSheetTable } from '../../outsource/contactSheet/sheetImportReader'

const file = async (rows: string[][], headers: readonly string[] = SHEET_HEADERS, name = '联络表.xlsx') => {
  const buffer = await createExcelWorkbook([{ name: '厂商甲', headers, rows }])
  return new File([buffer], name, { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' })
}

describe('readContactSheetTable', () => {
  it('maps the columns by position even though 窗口 and 主管 repeat', async () => {
    const rows = await readContactSheetTable(await file([
      ['机台A', '王小明\n电话：13800000001', '电控课', '专案群', '1.先对图', '厂商窗口\n电话：13900000001', '', '备注', '内部'],
      ['机台B', '', '', '', '', '', '', '', ''],
    ]))
    expect(rows).toHaveLength(2)
    expect(rows[0].rowNumber).toBe(2)
    expect(rows[0].values).toMatchObject({
      项目: '机台A', 内部窗口: '王小明\n电话：13800000001', 内部主管: '电控课', 群聊名: '专案群', 串接工作: '1.先对图',
      厂商窗口: '厂商窗口\n电话：13900000001', 厂商主管: '', 备注: '备注', 内部备注: '内部',
    })
    expect(handoffOf(rows)).toBe('1.先对图')
  })

  it('takes a file without the optional 内部备注 column and skips empty rows', async () => {
    const rows = await readContactSheetTable(await file(
      [['机台A', '', '', '', '', '', '', '备注'], ['', '', '', '', '', '', '', ''], ['机台C', '', '', '', '', '', '', '']],
      SHEET_HEADERS.slice(0, 8)))
    expect(rows.map((row) => row.values['项目'])).toEqual(['机台A', '机台C'])
    expect(rows[0].values['内部备注']).toBe('')
  })

  it('rejects a workbook without the expected header or with no data', async () => {
    await expect(readContactSheetTable(await file([['x']], ['别的', '表']))).rejects.toThrow('找不到表头')
    await expect(readContactSheetTable(await file([]))).rejects.toThrow('没有可导入的数据行')
    await expect(readContactSheetTable(new File(['x'], '联络表.csv'))).rejects.toThrow('仅支持 .xlsx')
  })

  it('reads the 表头说明 row under the header and skips it as a data row', async () => {
    const rows = await readContactSheetTable(await file([
      ['表头说明：网址：http://example.invalid\n部门主管：周', '', '', '', '', '', '', '', ''],
      ['机台A', '', '', '', '', '', '', '', ''],
    ]))
    expect(rows.map((row) => row.values['项目'])).toEqual(['机台A'])
    expect(headerNoteOf(rows)).toBe('网址：http://example.invalid\n部门主管：周')
  })

  it('fills merged cells down and records which cells merge with the row above', async () => {
    const sheet = XLSX.utils.aoa_to_sheet([
      [...SHEET_HEADERS],
      ['机台A', '', '', '同一个群', '1.先对图', '', '', '', ''],
      ['机台B', '', '', '', '', '', '', '', ''],
      ['机台C', '', '', '', '', '', '', '', ''],
    ])
    // 群聊名 merged over the first two data rows; 串接工作 over all three (it never counts as a row merge).
    sheet['!merges'] = [{ s: { r: 1, c: 3 }, e: { r: 2, c: 3 } }, { s: { r: 1, c: 4 }, e: { r: 3, c: 4 } }]
    const workbook = XLSX.utils.book_new()
    XLSX.utils.book_append_sheet(workbook, sheet, '厂商甲')
    const buffer = XLSX.write(workbook, { type: 'array', bookType: 'xlsx' }) as ArrayBuffer
    const rows = await readContactSheetTable(new File([buffer], '合并.xlsx'))
    expect(rows.map((row) => row.values['群聊名'])).toEqual(['同一个群', '同一个群', ''])
    expect(rows.map((row) => row.values['合并标记'])).toEqual(['0', '8', '0'])
    expect(handoffOf(rows)).toBe('1.先对图')
  })

  it('merges handoff text from several rows without repeating it', () => {
    const row = (text: string) => ({ rowNumber: 1, values: { 串接工作: text }, numericCells: new Set<string>() })
    expect(handoffOf([row('A'), row(''), row('A'), row('B')])).toBe('A\nB')
  })
})
