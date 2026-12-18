import { type ExcelWorkbookSheet } from '../../utils/excelWorkbook'
import { normalizePeopleText, stripExcelQuotes } from './sheetMerge'

/**
 * 与「导出联络表」同一版式：每个部门一张工作表（表名即部门名）。前几行依次是两侧标题、列名、人员列下的「姓名｜联系方式」、
 * 表头说明；之后每个项目占若干行：人员列拆成姓名和联系方式两列，每条联系方式一行，新项目从填了「项目」的那一行开始。
 * 旧版文件（一格写一个人员格、每行一个项目）也照样能读。
 */
export const INTERNAL_HEADERS = ['项目', '窗口', '主管', '群聊名', '串接工作'] as const
export const VENDOR_HEADERS = ['厂商项目名', '窗口', '主管', '备注'] as const
export const MAX_ROWS = 200
const MAX_BYTES = 5 * 1024 * 1024
/** 一个项目按联系方式拆成多行，读取的 Excel 行数要比项目数多得多；文件大小另有上限。 */
const MAX_SHEET_LINES = 20000
/** 导出文件里表头说明那一行的开头；导入时据此认出它。 */
export const HEADER_NOTE_PREFIX = '表头说明：'
/** 人员列在 Excel 里拆成两列，列名下一行写这两个小标题；导入时据此认出人员列。 */
export const PEOPLE_NAME_HEADER = '姓名'
export const PEOPLE_CONTACT_HEADER = '联系方式'
/** 旧版文件没有「姓名｜联系方式」小标题，按列名认人员列。 */
const PEOPLE_HEADERS: ReadonlySet<string> = new Set(['窗口', '主管'])

/** 一个部门的导入内容，按 `POST …/import` 的 `sheets[]` 送出；列按位置对应，两侧之间留一列空白。 */
export interface ContactImportSheet {
  name: string
  headers: string[]
  headerNote: string
  vendorHeaderNote: string
  rows: string[][]
}

/** 模板里的示例项目；导入时与它完全相同的项目会被跳过，忘了删也不会导进去。 */
export const EXAMPLE_ROW = [
  '示例项目', '张三\n电话：13800000000\n邮箱：zhangsan@example.com', '李四\n电话：13800000001', '示例群', '1.先对图\n2.再确认',
  '', '厂商的项目叫法', '王五\n电话：13900000000', '赵六', '示例备注',
] as const

const at = (r: number, c: number) => ({ r, c })
/** 下载的模板：标准列，与导出同一版式，带一个占两行的示例项目（张三有电话、邮箱两行）。 */
export const TEMPLATE: ExcelWorkbookSheet[] = [{
  name: '部门名称',
  headers: ['项目', '窗口', '', '主管', '', '群聊名', '串接工作', '', '厂商项目名', '窗口', '', '主管', '', '备注'],
  rows: [
    ['', PEOPLE_NAME_HEADER, PEOPLE_CONTACT_HEADER, PEOPLE_NAME_HEADER, PEOPLE_CONTACT_HEADER, '', '', '', '', PEOPLE_NAME_HEADER, PEOPLE_CONTACT_HEADER, PEOPLE_NAME_HEADER, PEOPLE_CONTACT_HEADER, ''],
    [HEADER_NOTE_PREFIX, '', '', '', '', '', '', '', HEADER_NOTE_PREFIX, '', '', '', '', ''],
    ['示例项目', '张三', '电话：13800000000', '李四', '电话：13800000001', '示例群', '1.先对图\n2.再确认', '', '厂商的项目叫法', '王五', '电话：13900000000', '赵六', '', '示例备注'],
    ['', '', '邮箱：zhangsan@example.com', '', '', '', '', '', '', '', '', '', '', ''],
  ],
  merges: [
    ...[0, 5, 6, 8, 13].map((c) => ({ s: at(0, c), e: at(1, c) })),
    ...[1, 3, 9, 11].map((c) => ({ s: at(0, c), e: at(0, c + 1) })),
    { s: at(2, 0), e: at(2, 6) }, { s: at(2, 8), e: at(2, 13) },
    ...[0, 1, 3, 5, 6, 8, 9, 11, 13].map((c) => ({ s: at(3, c), e: at(4, c) })),
  ],
  widths: [30, 12, 30, 12, 30, 22, 22, 3, 30, 12, 30, 12, 30, 22],
}]

const cellText = (value: unknown) => typeof value === 'string' ? value.trim() : value == null ? '' : String(value).trim()
const cleanText = (value: unknown) => stripExcelQuotes(String(value ?? '').replace(/\r\n?/g, '\n').trim())
const noteOf = (value: unknown) => {
  const text = cellText(value).replace(/\r\n?/g, '\n')
  return text.startsWith(HEADER_NOTE_PREFIX) || text.startsWith('表头说明:') ? text.slice(HEADER_NOTE_PREFIX.length).trim() : null
}

/** 新版式里一列联络表在 Excel 里的位置：人员列占姓名、联系方式两列，其他列一列。 */
type SheetColumn = { people: false; at: number } | { people: true; name: number; contact: number }

/** 列名那一行与其下的「姓名｜联系方式」小标题拼回联络表的列；没有小标题就是旧版文件，返回 null。 */
function peopleLayout(names: readonly unknown[], subtitles: readonly unknown[]): { headers: string[]; columns: SheetColumn[] } | null {
  const isPair = (c: number) => cellText(subtitles[c]) === PEOPLE_NAME_HEADER && cellText(subtitles[c + 1]) === PEOPLE_CONTACT_HEADER
  if (!subtitles.some((_, c) => isPair(c))) return null
  const headers: string[] = []
  const columns: SheetColumn[] = []
  for (let c = 0; c < Math.max(names.length, subtitles.length); c++) {
    headers.push(cellText(names[c]))
    if (isPair(c)) { columns.push({ people: true, name: c, contact: c + 1 }); c++ }
    else columns.push({ people: false, at: c })
  }
  while (headers.length > 0 && headers[headers.length - 1] === '') { headers.pop(); columns.pop() }
  return { headers, columns }
}

/** 读取联络表 Excel：每张有「项目」表头的工作表是一个部门；没有表头的工作表（如说明页）跳过。 */
export async function readContactWorkbook(file: File): Promise<ContactImportSheet[]> {
  if (!file.name.toLowerCase().endsWith('.xlsx')) throw new Error('仅支持 .xlsx 文件')
  if (file.size === 0 || file.size > MAX_BYTES) throw new Error(`文件大小必须为 1–${MAX_BYTES / 1024 / 1024} MiB`)
  const XLSX = await import('xlsx')
  let workbook: ReturnType<typeof XLSX.read>
  try {
    workbook = XLSX.read(await file.arrayBuffer(), { type: 'array', cellDates: false, sheetRows: MAX_SHEET_LINES + 10 })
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
    const raw = matrix.map((row) => [...row])

    // Excel 里纵向合并的格子只有第一格有值：导入时每行都写上同样的文字。
    for (const merge of sheet['!merges'] ?? []) {
      if (merge.s.c !== merge.e.c || merge.e.r <= merge.s.r || merge.s.r - range.s.r <= headerAt) continue
      const head = matrix[merge.s.r - range.s.r]?.[merge.s.c]
      for (let r = merge.s.r + 1; r <= merge.e.r; r++) {
        const line = matrix[r - range.s.r]
        if (line) line[merge.s.c] = head
      }
    }

    const layout = peopleLayout(matrix[headerAt] ?? [], matrix[headerAt + 1] ?? [])
    const headers = layout?.headers ?? (matrix[headerAt] ?? []).map(cellText)
    while (headers.length > 0 && headers[headers.length - 1] === '') headers.pop()
    const gap = headers.indexOf('')
    let first = headerAt + (layout ? 2 : 1)
    let headerNote = ''
    let vendorHeaderNote = ''
    const internalNote = noteOf(matrix[first]?.[0])
    if (internalNote !== null) {
      headerNote = internalNote
      const vendorFirst = layout ? layout.columns[gap + 1] : undefined
      const vendorAt = vendorFirst ? (vendorFirst.people ? vendorFirst.name : vendorFirst.at) : gap + 1
      vendorHeaderNote = gap >= 0 ? noteOf(matrix[first]?.[vendorAt]) ?? '' : ''
      first++
    }

    const rows = layout ? readBlocks(matrix, raw, first, headers, layout.columns) : readLines(matrix, first, headers, gap)
    const projects = rows.filter((values) => values.some((value) => value !== '')
      && !(values.length === EXAMPLE_ROW.length && values.every((value, column) => value === EXAMPLE_ROW[column])))
    if (projects.length > MAX_ROWS) throw new Error(`工作表「${name}」超过 ${MAX_ROWS} 个项目`)
    sheets.push({ name: name.trim(), headers, headerNote, vendorHeaderNote, rows: projects })
  }
  if (sheets.length === 0) throw new Error('找不到表头，请使用导出的联络表或本窗口的模板（每个部门一张工作表，第一列为「项目」）')
  return sheets
}

/** 旧版：每行一个项目，人员格整段写在一格里。 */
function readLines(matrix: unknown[][], first: number, headers: string[], gap: number): string[][] {
  const rows: string[][] = []
  for (let index = first; index < matrix.length; index++) {
    const cells = matrix[index] ?? []
    rows.push(headers.map((header, column) => {
      if (column === gap) return ''
      const text = cleanText(cells[column])
      return PEOPLE_HEADERS.has(header) ? normalizePeopleText(text) : text
    }))
  }
  return rows
}

/**
 * 新版：填了「项目」的行开始一个项目，直到下一个填了「项目」的行。文字列取这一块里的内容（合并格只有第一行有值，
 * 跨项目合并的已在上面补齐）；人员列每个姓名开始一个人，其后的联系方式行都归这个人，拼回「姓名、电话：…」一段一人的格式。
 */
function readBlocks(matrix: unknown[][], raw: unknown[][], first: number, headers: string[], columns: SheetColumn[]): string[][] {
  const project = columns[0]
  const projectAt = project && !project.people ? project.at : 0
  const blocks: [number, number][] = []
  for (let r = first; r < matrix.length; r++) {
    const starts = cleanText(raw[r]?.[projectAt]) !== ''
    if (starts || (blocks.length === 0 && (raw[r] ?? []).some((value) => cleanText(value) !== ''))) blocks.push([r, r])
    else if (blocks.length > 0) blocks[blocks.length - 1][1] = r
  }
  return blocks.map(([start, end]) => headers.map((header, index) => {
    const column = columns[index]
    if (header === '' || !column) return ''
    if (!column.people) {
      const parts: string[] = []
      for (let r = start; r <= end; r++) {
        const text = cleanText((r === start ? matrix : raw)[r]?.[column.at])
        if (text !== '' && parts[parts.length - 1] !== text) parts.push(text)
      }
      return parts.join('\n')
    }
    const people: string[][] = []
    for (let r = start; r <= end; r++) {
      const name = cleanText(raw[r]?.[column.name])
      const contacts = cleanText(raw[r]?.[column.contact])
      if (name !== '') people.push(name.split('\n'))
      if (contacts !== '') {
        if (people.length === 0) people.push([])
        people[people.length - 1].push(...contacts.split('\n'))
      }
    }
    return normalizePeopleText(people.map((lines) => lines.join('\n')).join('\n\n'))
  }))
}
