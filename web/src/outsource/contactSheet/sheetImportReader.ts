import { type ExcelImportRow, type ExcelWorkbookSheet } from '../../utils/excelWorkbook'
import { FIELD_BITS, normalizePeopleText, stripExcelQuotes, type CellField } from './sheetMerge'

/** 与「导出联络表」同一版式：第 1 行表头，之后每行一个项目；窗口/主管格里多人之间空一行。 */
export const SHEET_HEADERS = ['项目', '窗口', '主管', '群聊名', '串接工作', '窗口', '主管', '备注', '内部备注', '厂商项目名'] as const
export const FIELD_KEYS = ['项目', '内部窗口', '内部主管', '群聊名', '串接工作', '厂商窗口', '厂商主管', '备注', '内部备注', '厂商项目名'] as const
export const MAX_ROWS = 200
const PEOPLE_KEYS: ReadonlySet<string> = new Set(['内部窗口', '内部主管', '厂商窗口', '厂商主管'])
const MAX_BYTES = 5 * 1024 * 1024
/** 导出文件里表头说明那一行的开头；导入时据此认出它。 */
export const HEADER_NOTE_PREFIX = '表头说明：'
const NOTE_KEY = '表头说明'
const MERGE_KEY = '合并标记'
/** 每个数据列（按位置）对应的字段；第 5 列是整张表共用的串接工作，不参与行间合并。 */
const COLUMN_FIELDS: (CellField | null)[] = ['project', 'internalWindow', 'internalManager', 'groupChat', 'handoff', 'vendorWindow', 'vendorManager', 'remark', 'internalNote', 'vendorProject']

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
  vendorProject: string
  handoff: string
  mergeUp: number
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
  if (headerAt < 0) throw new Error('找不到表头，请使用导出的联络表或本窗口的模板（第一列项目、第五列串接工作）')

  // Excel 里纵向合并的格子只有第一格有值：向下补齐，并记下哪些格与上一行合并。
  const mergeBits = new Map<number, number>()
  for (const merge of sheet['!merges'] ?? []) {
    const field = merge.s.c === merge.e.c ? COLUMN_FIELDS[merge.s.c] : null
    if (!field || merge.e.r <= merge.s.r) continue
    const head = matrix[merge.s.r - range.s.r]?.[merge.s.c]
    for (let r = merge.s.r + 1; r <= merge.e.r; r++) {
      const line = matrix[r - range.s.r]
      if (!line) continue
      line[merge.s.c] = head
      mergeBits.set(r - range.s.r, (mergeBits.get(r - range.s.r) ?? 0) | FIELD_BITS[field])
    }
  }

  let first = headerAt + 1
  let note = ''
  const firstCell = cellText(matrix[first]?.[0])
  if (firstCell.startsWith(HEADER_NOTE_PREFIX) || firstCell.startsWith('表头说明:')) {
    note = String(matrix[first][0] ?? '').replace(/\r\n?/g, '\n').trim().slice(HEADER_NOTE_PREFIX.length).trim()
    first++
  }
  const rows: ExcelImportRow[] = []
  for (let index = first; index < matrix.length; index++) {
    const cells = matrix[index] ?? []
    if (FIELD_KEYS.every((_, column) => cellText(cells[column]) === '')) continue
    const values: Record<string, string> = Object.create(null)
    FIELD_KEYS.forEach((key, column) => {
      const text = stripExcelQuotes(String(cells[column] ?? '').replace(/\r\n?/g, '\n').trim())
      values[key] = PEOPLE_KEYS.has(key) ? normalizePeopleText(text) : text
    })
    values[MERGE_KEY] = String(mergeBits.get(index) ?? 0)
    if (rows.length === 0 && note) values[NOTE_KEY] = note
    rows.push({ rowNumber: range.s.r + index + 1, values, numericCells: new Set() })
  }
  if (rows.length === 0) throw new Error('没有可导入的数据行')
  if (rows.length > MAX_ROWS) throw new Error(`一次最多导入 ${MAX_ROWS} 行`)
  return rows
}

/** 表头说明只有一份，随首行带过来。 */
export const headerNoteOf = (rows: readonly ExcelImportRow[]): string => rows.find((row) => row.values[NOTE_KEY])?.values[NOTE_KEY] ?? ''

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
  vendorProject: row.values['厂商项目名'],
  handoff: row.values['串接工作'],
  mergeUp: Number(row.values[MERGE_KEY] ?? 0) || 0,
})

