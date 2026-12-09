import { type ExcelWorkbookSheet } from '../../utils/excelWorkbook'
import { normalizePeopleText, stripExcelQuotes } from './sheetMerge'

/** 与「导出联络表」同一版式：每个部门一张工作表（表名即部门名），一行两侧标题、一行列名、一行表头说明，之后每行一个项目。 */
export const INTERNAL_HEADERS = ['项目', '窗口', '主管', '群聊名', '串接工作'] as const
export const VENDOR_HEADERS = ['厂商项目名', '窗口', '主管', '备注'] as const
export const MAX_ROWS = 200
const MAX_BYTES = 5 * 1024 * 1024
/** 导出文件里表头说明那一行的开头；导入时据此认出它。 */
export const HEADER_NOTE_PREFIX = '表头说明：'
const PEOPLE_HEADERS: ReadonlySet<string> = new Set(['窗口', '主管'])

/** 一个部门的导入内容，按 `POST …/import` 的 `sheets[]` 送出；列按位置对应，两侧之间留一列空白。 */
export interface ContactImportSheet {
  name: string
  headers: string[]
  headerNote: string
  vendorHeaderNote: string
  rows: string[][]
}

/** 模板里的示例行；导入时与它完全相同的行会被跳过，忘了删也不会导进去。 */
export const EXAMPLE_ROW = [
  '示例项目', '张三\n电话：13800000000\n邮箱：zhangsan@example.com', '李四\n电话：13800000001', '示例群', '1.先对图\n2.再确认',
  '', '厂商的项目叫法', '王五\n电话：13900000000', '赵六', '示例备注',
] as const

export const TEMPLATE: ExcelWorkbookSheet[] = [{
  name: '部门名称',
  headers: [...INTERNAL_HEADERS, '', ...VENDOR_HEADERS],
  rows: [[HEADER_NOTE_PREFIX, '', '', '', '', '', HEADER_NOTE_PREFIX, '', '', ''], [...EXAMPLE_ROW]],
}]

const cellText = (value: unknown) => typeof value === 'string' ? value.trim() : value == null ? '' : String(value).trim()
const noteOf = (value: unknown) => {
  const text = cellText(value).replace(/\r\n?/g, '\n')
  return text.startsWith(HEADER_NOTE_PREFIX) || text.startsWith('表头说明:') ? text.slice(HEADER_NOTE_PREFIX.length).trim() : null
}

/** 读取联络表 Excel：每张有「项目」表头的工作表是一个部门；没有表头的工作表（如说明页）跳过。 */
export async function readContactWorkbook(file: File): Promise<ContactImportSheet[]> {
  if (!file.name.toLowerCase().endsWith('.xlsx')) throw new Error('仅支持 .xlsx 文件')
  if (file.size === 0 || file.size > MAX_BYTES) throw new Error(`文件大小必须为 1–${MAX_BYTES / 1024 / 1024} MiB`)
  const XLSX = await import('xlsx')
  let workbook: ReturnType<typeof XLSX.read>
  try {
    workbook = XLSX.read(await file.arrayBuffer(), { type: 'array', cellDates: false, sheetRows: MAX_ROWS + 10 })
  } catch {
    throw new Error('Excel 文件损坏或格式不受支持')
  }
  const sheets: ContactImportSheet[] = []
  for (const name of workbook.SheetNames) {
    const sheet = workbook.Sheets[name]
    if (!sheet?.['!ref']) continue
    const range = XLSX.utils.decode_range(sheet['!ref'])
    const matrix = XLSX.utils.sheet_to_json<unknown[]>(sheet, { header: 1, raw: false, defval: '', blankrows: true })
    const headerAt = matrix.slice(0, 5).findIndex((row) => cellText(row[0]) === INTERNAL_HEADERS[0])
    if (headerAt < 0) continue

    // Excel 里纵向合并的格子只有第一格有值：导入时每行都写上同样的文字。
    for (const merge of sheet['!merges'] ?? []) {
      if (merge.s.c !== merge.e.c || merge.e.r <= merge.s.r || merge.s.r - range.s.r <= headerAt) continue
      const head = matrix[merge.s.r - range.s.r]?.[merge.s.c]
      for (let r = merge.s.r + 1; r <= merge.e.r; r++) {
        const line = matrix[r - range.s.r]
        if (line) line[merge.s.c] = head
      }
    }

    const headers = (matrix[headerAt] ?? []).map(cellText)
    while (headers.length > 0 && headers[headers.length - 1] === '') headers.pop()
    const gap = headers.indexOf('')
    let first = headerAt + 1
    let headerNote = ''
    let vendorHeaderNote = ''
    const internalNote = noteOf(matrix[first]?.[0])
    if (internalNote !== null) {
      headerNote = internalNote
      vendorHeaderNote = gap >= 0 ? noteOf(matrix[first]?.[gap + 1]) ?? '' : ''
      first++
    }
    const rows: string[][] = []
    for (let index = first; index < matrix.length; index++) {
      const cells = matrix[index] ?? []
      const values = headers.map((header, column) => {
        if (column === gap) return ''
        const text = stripExcelQuotes(String(cells[column] ?? '').replace(/\r\n?/g, '\n').trim())
        return PEOPLE_HEADERS.has(header) ? normalizePeopleText(text) : text
      })
      if (values.every((value) => value === '')) continue
      if (values.length === EXAMPLE_ROW.length && values.every((value, column) => value === EXAMPLE_ROW[column])) continue
      rows.push(values)
    }
    if (rows.length > MAX_ROWS) throw new Error(`工作表「${name}」超过 ${MAX_ROWS} 行`)
    sheets.push({ name: name.trim(), headers, headerNote, vendorHeaderNote, rows })
  }
  if (sheets.length === 0) throw new Error('找不到表头，请使用导出的联络表或本窗口的模板（每个部门一张工作表，第一列为「项目」）')
  return sheets
}
