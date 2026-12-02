import { type ExcelImportRow, type ExcelWorkbookSheet } from '../../utils/excelWorkbook'

/** 与「导出联络表」同一版式：第 1 行表头，之后每行一个项目；窗口/主管格里多人之间空一行。 */
export const SHEET_HEADERS = ['项目', '窗口', '主管', '群聊名', '串接工作', '窗口', '主管', '备注', '内部备注'] as const
export const FIELD_KEYS = ['项目', '内部窗口', '内部主管', '群聊名', '串接工作', '厂商窗口', '厂商主管', '备注', '内部备注'] as const
export const MAX_ROWS = 200
const MAX_BYTES = 5 * 1024 * 1024

export interface SheetImportRow {
  rowNumber: number
  project: string
  internalWindow: string
  internalManager: string
  groupChat: string
  remark: string
  internalNote: string
  vendorWindow: string
  vendorManager: string
}

export const TEMPLATE: ExcelWorkbookSheet[] = [{
  name: '对接联络表',
  headers: SHEET_HEADERS,
  rows: [],
}]

const cellText = (value: unknown) => typeof value === 'string' ? value.trim() : value == null ? '' : String(value).trim()

/** 读取联络表 Excel：表头里「窗口」「主管」各出现两次，所以按列位置对应，而不是按表头名。 */
export async function readContactSheetTable(file: File): Promise<ExcelImportRow[]> {
  if (!file.name.toLowerCase().endsWith('.xlsx')) throw new Error('仅支持 .xlsx 文件')
  if (file.size === 0 || file.size > MAX_BYTES) throw new Error(`文件大小必须为 1–${MAX_BYTES / 1024 / 1024} MiB`)
  const XLSX = await import('xlsx')
  let workbook: ReturnType<typeof XLSX.read>
  try {
    workbook = XLSX.read(await file.arrayBuffer(), { type: 'array', cellDates: false, sheetRows: MAX_ROWS + 10 })
  } catch {
    throw new Error('Excel 文件损坏或格式不受支持')
  }
  const sheet = workbook.Sheets[workbook.SheetNames[0] ?? '']
  if (!sheet?.['!ref']) throw new Error('工作表为空')
  const range = XLSX.utils.decode_range(sheet['!ref'])
  const matrix = XLSX.utils.sheet_to_json<unknown[]>(sheet, { header: 1, raw: false, defval: '' })
  const headerAt = matrix.slice(0, 5).findIndex((row) => cellText(row[0]) === '项目' && cellText(row[4]) === '串接工作')
  if (headerAt < 0) throw new Error('找不到表头，请使用「导出联络表」或本窗口的模板（第一列项目、第五列串接工作）')

  const rows: ExcelImportRow[] = []
  for (let index = headerAt + 1; index < matrix.length; index++) {
    const cells = matrix[index] ?? []
    if (FIELD_KEYS.every((_, column) => cellText(cells[column]) === '')) continue
    const values: Record<string, string> = Object.create(null)
    FIELD_KEYS.forEach((key, column) => { values[key] = String(cells[column] ?? '').replace(/\r\n?/g, '\n').trim() })
    rows.push({ rowNumber: range.s.r + index + 1, values, numericCells: new Set() })
  }
  if (rows.length === 0) throw new Error('没有可导入的数据行')
  if (rows.length > MAX_ROWS) throw new Error(`一次最多导入 ${MAX_ROWS} 行`)
  return rows
}

/** 同一张表的串接工作只有一份（Excel 里是合并单元格）；各行填的不同时按顺序合并。 */
export function handoffOf(rows: readonly ExcelImportRow[]): string {
  const texts = rows.map((row) => row.values['串接工作']).filter(Boolean)
  return [...new Set(texts)].join('\n')
}

export const toPayload = (row: ExcelImportRow): SheetImportRow => ({
  rowNumber: row.rowNumber,
  project: row.values['项目'],
  internalWindow: row.values['内部窗口'],
  internalManager: row.values['内部主管'],
  groupChat: row.values['群聊名'],
  remark: row.values['备注'],
  internalNote: row.values['内部备注'],
  vendorWindow: row.values['厂商窗口'],
  vendorManager: row.values['厂商主管'],
})

