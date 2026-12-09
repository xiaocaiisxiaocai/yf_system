import { describe, expect, it } from 'vitest'
import * as XLSX from 'xlsx'
import { createExcelWorkbook } from '../../utils/excelWorkbook'
import { EXAMPLE_ROW, TEMPLATE, readContactWorkbook } from '../../outsource/contactSheet/sheetImportReader'

const HEADERS = ['项目', '窗口', '主管', '群聊名', '串接工作', '', '厂商项目名', '窗口', '主管', '备注']

/** A sheet laid out like 「导出联络表」: side titles, column names, the 表头说明 row, then the data. */
const departmentSheet = (rows: string[][], headers: string[] = HEADERS) => XLSX.utils.aoa_to_sheet([
  ['迅得电控窗口', '', '', '', '', '', '厂商甲窗口', '', '', ''],
  headers,
  ['表头说明：网址：http://example.invalid', '', '', '', '', '', '表头说明：厂商说明', '', '', ''],
  ...rows,
])

const file = (sheets: Record<string, XLSX.WorkSheet>, name = '对接联络表.xlsx') => {
  const workbook = XLSX.utils.book_new()
  for (const [sheetName, sheet] of Object.entries(sheets)) XLSX.utils.book_append_sheet(workbook, sheet, sheetName)
  const buffer = XLSX.write(workbook, { type: 'array', bookType: 'xlsx' }) as ArrayBuffer
  return new File([buffer], name, { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' })
}

describe('readContactWorkbook', () => {
  it('reads every department sheet of an exported workbook with both header notes and the rows by position', async () => {
    const sheets = await readContactWorkbook(file({
      电控: departmentSheet([
        ['机台A', '王小明\n电话：13800000001', '电控课', '专案群', '1.先对图', '', 'A机', '厂商窗口\n电话：13900000001', '', '备注'],
        ['', '', '', '', '', '', '', '', '', ''],
        ['机台B', '', '', '', '', '', '', '', '', ''],
      ]),
      说明: XLSX.utils.aoa_to_sheet([['这张不是部门表']]),
      机构: departmentSheet([['机构项目', '', '', '', '', '', '', '', '', '']]),
    }))
    expect(sheets.map((sheet) => sheet.name)).toEqual(['电控', '机构'])
    const [electric] = sheets
    expect(electric.headers).toEqual(HEADERS)
    expect(electric.headerNote).toBe('网址：http://example.invalid')
    expect(electric.vendorHeaderNote).toBe('厂商说明')
    expect(electric.rows).toEqual([
      ['机台A', '王小明\n电话：13800000001', '电控课', '专案群', '1.先对图', '', 'A机', '厂商窗口\n电话：13900000001', '', '备注'],
      ['机台B', '', '', '', '', '', '', '', '', ''],
    ])
  })

  it('takes a sheet without the 表头说明 row and drops the trailing blank header of a sheet without vendor columns', async () => {
    const sheet = XLSX.utils.aoa_to_sheet([['项目', '窗口', '主管', '群聊名', '串接工作', ''], ['机台A', '', '', '', '', '']])
    const [read] = await readContactWorkbook(file({ 电控: sheet }))
    expect(read.headers).toEqual(['项目', '窗口', '主管', '群聊名', '串接工作'])
    expect(read.headerNote).toBe('')
    expect(read.rows).toEqual([['机台A', '', '', '', '']])
  })

  it('writes the text of a vertically merged cell into every row it covers', async () => {
    const sheet = departmentSheet([
      ['机台A', '', '', '同一个群', '1.先对图', '', '', '', '', ''],
      ['机台B', '', '', '', '', '', '', '', '', ''],
    ])
    sheet['!merges'] = [{ s: { r: 3, c: 3 }, e: { r: 4, c: 3 } }]
    const [read] = await readContactWorkbook(file({ 电控: sheet }))
    expect(read.rows.map((row) => row[3])).toEqual(['同一个群', '同一个群'])
  })

  it('reads the downloaded template and skips its example row', async () => {
    const [template] = TEMPLATE
    expect(template.rows).toContainEqual([...EXAMPLE_ROW])
    const own = ['机台A', '', '', '', '', '', '', '', '', '']
    const buffer = await createExcelWorkbook([{ ...template, name: '电控', rows: [...template.rows, own] }])
    const [read] = await readContactWorkbook(new File([buffer], '对接联络表导入模板.xlsx'))
    expect(read.name).toBe('电控')
    expect(read.headers).toEqual(HEADERS)
    expect(read.headerNote).toBe('')
    expect(read.rows).toEqual([own])
  })

  it('rejects a workbook without any department sheet, other formats and oversize sheets', async () => {
    await expect(readContactWorkbook(file({ 别的: XLSX.utils.aoa_to_sheet([['别的', '表']]) }))).rejects.toThrow('找不到表头')
    await expect(readContactWorkbook(new File(['x'], '联络表.csv'))).rejects.toThrow('仅支持 .xlsx')
    const many = Array.from({ length: 201 }, (_, index) => [`机台${index}`, '', '', '', '', '', '', '', '', ''])
    await expect(readContactWorkbook(file({ 电控: departmentSheet(many) }))).rejects.toThrow('超过 200 行')
  })
})
