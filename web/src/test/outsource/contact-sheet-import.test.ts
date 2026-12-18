import { describe, expect, it } from 'vitest'
import * as XLSX from 'xlsx'
import { createExcelWorkbook } from '../../utils/excelWorkbook'
import { EXAMPLE_ROW, TEMPLATE, readContactWorkbook } from '../../outsource/contactSheet/sheetImportReader'

const HEADERS = ['项目', '窗口', '主管', '群聊名', '串接工作', '', '厂商项目名', '窗口', '主管', '备注']

/** A sheet in the older export layout: side titles, column names, the 表头说明 row, then one project per row with whole people cells. */
const departmentSheet = (rows: string[][], headers: string[] = HEADERS) => XLSX.utils.aoa_to_sheet([
  ['迅得电控窗口', '', '', '', '', '', '厂商甲窗口', '', '', ''],
  headers,
  ['表头说明：网址：http://example.invalid', '', '', '', '', '', '表头说明：厂商说明', '', '', ''],
  ...rows,
])

const NAMES = ['项目', '窗口', '', '主管', '', '群聊名', '串接工作', '', '厂商项目名', '窗口', '', '主管', '', '备注']
const SUBTITLES = ['', '姓名', '联系方式', '姓名', '联系方式', '', '', '', '', '姓名', '联系方式', '姓名', '联系方式', '']
const blank = (count: number) => Array.from({ length: count }, () => '')
const span = (r1: number, c1: number, r2: number, c2: number) => ({ s: { r: r1, c: c1 }, e: { r: r2, c: c2 } })

/** A sheet laid out like 「导出联络表」 today: people columns split into 姓名 | 联系方式, data from the fifth row (index 4). */
const peopleSheet = (rows: string[][], merges: ReturnType<typeof span>[] = []) => {
  const sheet = XLSX.utils.aoa_to_sheet([
    ['迅得采购部窗口', ...blank(7), '厂商甲窗口', ...blank(5)],
    NAMES, SUBTITLES,
    ['表头说明：内部说明', ...blank(7), '表头说明：厂商说明', ...blank(5)],
    ...rows,
  ])
  sheet['!merges'] = [span(1, 1, 1, 2), span(1, 3, 1, 4), span(1, 9, 1, 10), span(1, 11, 1, 12), ...merges]
  return sheet
}

const file = (sheets: Record<string, XLSX.WorkSheet>, name = '对接联络表.xlsx') => {
  const workbook = XLSX.utils.book_new()
  for (const [sheetName, sheet] of Object.entries(sheets)) XLSX.utils.book_append_sheet(workbook, sheet, sheetName)
  const buffer = XLSX.write(workbook, { type: 'array', bookType: 'xlsx' }) as ArrayBuffer
  return new File([buffer], name, { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' })
}

describe('readContactWorkbook', () => {
  it('reads the 姓名 | 联系方式 layout back into one people cell per project, one person per name', async () => {
    const sheets = await readContactWorkbook(file({
      采购部: peopleSheet([
        ['项目A', '李明', '电话：13800000001', '王建国', '电话：13800000003', '同一个群', '下单', '', 'A机', '陈晓', '微信：cx-dingya', '', '', '每周三对交期'],
        ['', '', '邮箱：liming@example.invalid', '', '', '', '交期跟催', '', '', '', '', '', '', ''],
        ['', '张伟', '电话：13900000002', '', '', '', '', '', '', '', '', '', '', ''],
        ['项目B', '刘芳', '', '', '', '', '验收', '', '', '', '', '', '', ''],
        blank(14),
      ], [span(4, 0, 6, 0), span(4, 3, 6, 3), span(4, 5, 7, 5), span(4, 1, 5, 1)]),
    }))
    expect(sheets).toHaveLength(1)
    const [purchase] = sheets
    expect(purchase.name).toBe('采购部')
    expect(purchase.headers).toEqual(HEADERS)
    expect(purchase.headerNote).toBe('内部说明')
    expect(purchase.vendorHeaderNote).toBe('厂商说明')
    expect(purchase.rows).toEqual([
      // 群聊名 is merged across both projects; 串接工作 typed into two rows of one project becomes two lines.
      ['项目A', '李明\n电话：13800000001\n邮箱：liming@example.invalid\n\n张伟\n电话：13900000002', '王建国\n电话：13800000003', '同一个群', '下单\n交期跟催',
        '', 'A机', '陈晓\n微信：cx-dingya', '', '每周三对交期'],
      ['项目B', '刘芳', '', '同一个群', '验收', '', '', '', '', ''],
    ])
  })

  it('counts projects rather than Excel rows, so a project spread over several rows does not hit the limit', async () => {
    const rows = Array.from({ length: 150 }, (_, index) => [
      [`项目${index}`, '李明', '电话：13800000001', ...blank(11)],
      ['', '', '邮箱：liming@example.invalid', ...blank(11)],
      ['', '', '微信：liming_cg', ...blank(11)],
    ]).flat()
    const [read] = await readContactWorkbook(file({ 采购部: peopleSheet(rows) }))
    expect(read.rows).toHaveLength(150)
    expect(read.rows[149][1]).toBe('李明\n电话：13800000001\n邮箱：liming@example.invalid\n微信：liming_cg')
    const many = Array.from({ length: 201 }, (_, index) => [`项目${index}`, ...blank(13)])
    await expect(readContactWorkbook(file({ 采购部: peopleSheet(many) }))).rejects.toThrow('超过 200 个项目')
  })

  it('keeps lines typed above the first project as a project without a name, so the server refuses it instead of losing it', async () => {
    const [read] = await readContactWorkbook(file({
      采购部: peopleSheet([['', '李明', '', ...blank(11)], ['项目A', '', '', ...blank(11)]]),
    }))
    expect(read.rows.map((row) => [row[0], row[1]])).toEqual([['', '李明'], ['项目A', '']])
  })

  it('still reads an older export with whole people cells and both header notes', async () => {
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

  it('reads the downloaded template, which uses the export layout, and skips its example project', async () => {
    const [template] = TEMPLATE
    const own = [['机台A', '王小明', '电话：13800000009', ...blank(11)], ['', '', '邮箱：wxm@example.invalid', ...blank(11)]]
    const buffer = await createExcelWorkbook([{ ...template, name: '电控', rows: [...template.rows, ...own] }])
    const [read] = await readContactWorkbook(new File([buffer], '对接联络表导入模板.xlsx'))
    expect(read.name).toBe('电控')
    expect(read.headers).toEqual(HEADERS)
    expect(read.headerNote).toBe('')
    expect(read.rows).toEqual([['机台A', '王小明\n电话：13800000009\n邮箱：wxm@example.invalid', '', '', '', '', '', '', '', '']])

    // The example project itself reads back as EXAMPLE_ROW, which is why it is skipped.
    const exampleOnly = await createExcelWorkbook([{ ...template, name: '电控', rows: [...template.rows, ['机台B', ...blank(13)]] }])
    const [example] = await readContactWorkbook(new File([exampleOnly], '模板.xlsx'))
    expect(example.rows.map((row) => row[0])).toEqual(['机台B'])
    const XLSXRead = XLSX.read(exampleOnly, { type: 'array' })
    expect(XLSXRead.Sheets['电控']['!merges']?.length).toBeGreaterThan(0)
    expect([...EXAMPLE_ROW][1]).toContain('邮箱：')
  })

  it('rejects a workbook without any department sheet, other formats and oversize sheets', async () => {
    await expect(readContactWorkbook(file({ 别的: XLSX.utils.aoa_to_sheet([['别的', '表']]) }))).rejects.toThrow('找不到表头')
    await expect(readContactWorkbook(new File(['x'], '联络表.csv'))).rejects.toThrow('仅支持 .xlsx')
    const many = Array.from({ length: 201 }, (_, index) => [`机台${index}`, '', '', '', '', '', '', '', '', ''])
    await expect(readContactWorkbook(file({ 电控: departmentSheet(many) }))).rejects.toThrow('超过 200 个项目')
  })
})
