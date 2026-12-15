/** 联络表的表格视图：合并单元格、剪贴板文本和单元格修改的纯逻辑（不依赖 React）。 */

export type CellField = 'project' | 'internalWindow' | 'internalManager' | 'groupChat' | 'vendorWindow' | 'vendorManager' | 'remark' | 'internalNote' | 'vendorProject' | 'handoff'

/** 与后端 `ContactCells` 一致：merge_up 里每列一位，表示该格与上一行同列的格合并。 */
export const FIELD_BITS: Record<CellField, number> = {
  project: 1, internalWindow: 2, internalManager: 4, groupChat: 8, vendorWindow: 16, vendorManager: 32, remark: 64, internalNote: 128, vendorProject: 256, handoff: 512,
}
export const PEOPLE_FIELDS: ReadonlySet<CellField> = new Set(['internalWindow', 'internalManager', 'vendorWindow', 'vendorManager'])
export const isPeopleField = (field: CellField) => PEOPLE_FIELDS.has(field)

export interface MergeRow {
  id: number
  version?: number
  mergeUp?: number
  project: string
  groupChat: string
  remark: string
  internalNote?: string
  vendorProject?: string
  handoff?: string
  internalWindow: string
  internalManager: string
  vendorWindow: string
  vendorManager: string
}

export function cellText(row: MergeRow, field: CellField): string {
  return field === 'internalNote' || field === 'vendorProject' || field === 'handoff' ? row[field] ?? '' : row[field]
}

/** 第 index 行的该列格是否与上一行合并：已标记合并，且两格内容仍然相同。 */
export function mergesWithAbove(rows: readonly MergeRow[], field: CellField, index: number): boolean {
  if (index <= 0) return false
  const row = rows[index]
  if (((row.mergeUp ?? 0) & FIELD_BITS[field]) === 0) return false
  return cellText(rows[index - 1], field) === cellText(row, field)
}

/** 合并组：包含 index 的、上下相连的合并格，返回起止行（含）。 */
export function mergeGroup(rows: readonly MergeRow[], field: CellField, index: number): { start: number; end: number } {
  let start = index
  while (start > 0 && mergesWithAbove(rows, field, start)) start--
  let end = index
  while (end + 1 < rows.length && mergesWithAbove(rows, field, end + 1)) end++
  return { start, end }
}

/** 每行该列的 rowSpan：合并组的第一行是组长度，被合并的行是 0（不渲染）。 */
export function rowSpans(rows: readonly MergeRow[], field: CellField): number[] {
  const spans = rows.map(() => 1)
  for (let index = rows.length - 1; index > 0; index--) {
    if (mergesWithAbove(rows, field, index)) { spans[index - 1] += spans[index]; spans[index] = 0 }
  }
  return spans
}

export interface CellEdit {
  rowId: number
  expectedVersion: number
  field: CellField
  text?: string | null
  merge?: boolean | null
}

/** 把一个单元格（含它所在的合并组）改成 text：组内每行都写入同一内容，除第一行外都标记为合并。 */
export function editsForCell(rows: readonly MergeRow[], field: CellField, index: number, text: string): CellEdit[] {
  const { start, end } = mergeGroup(rows, field, index)
  const edits: CellEdit[] = []
  for (let i = start; i <= end; i++) {
    edits.push({ rowId: rows[i].id, expectedVersion: rows[i].version ?? 0, field, text, merge: i === start ? undefined : true })
  }
  return edits
}

/** 合并 from..to 行的该列：先扩到完整的合并组，再把首行内容填进其余行并标记合并。 */
export function mergeEdits(rows: readonly MergeRow[], field: CellField, from: number, to: number): CellEdit[] {
  const start = mergeGroup(rows, field, Math.min(from, to)).start
  const end = mergeGroup(rows, field, Math.max(from, to)).end
  if (end <= start) return []
  const head = rows[start]
  const edits: CellEdit[] = []
  for (let i = start + 1; i <= end; i++) {
    edits.push({ rowId: rows[i].id, expectedVersion: rows[i].version ?? 0, field, text: cellText(head, field), merge: true as const })
  }
  return edits
}

export interface ColumnMergeRow { id: number; version: number; text: string; mergeUp: boolean }

/** 按列的合并组。mergeUp 表示这一格并进上一行。 */
export function columnGroup(rows: readonly { mergeUp: boolean }[], index: number): { start: number; end: number } {
  let start = index
  while (start > 0 && rows[start]?.mergeUp) start -= 1
  let end = index
  while (end + 1 < rows.length && rows[end + 1]?.mergeUp) end += 1
  return { start, end }
}

/** 合并 from..to 行的同一列：其余行写成首行的文字并标记合并。 */
export function columnMergeEdits(rows: readonly ColumnMergeRow[], from: number, to: number): { rowId: number; expectedVersion: number; text: string; merge: true }[] {
  const start = columnGroup(rows, Math.min(from, to)).start
  const end = columnGroup(rows, Math.max(from, to)).end
  if (end <= start) return []
  const head = rows[start]?.text ?? ''
  const edits: { rowId: number; expectedVersion: number; text: string; merge: true }[] = []
  for (let index = start + 1; index <= end; index += 1) edits.push({ rowId: rows[index].id, expectedVersion: rows[index].version, text: head, merge: true })
  return edits
}

/** 拆分：去掉组内第二行起的合并标记，文字原样写回。 */
export function columnSplitEdits(rows: readonly ColumnMergeRow[], index: number): { rowId: number; expectedVersion: number; text: string; merge: false }[] {
  const { start, end } = columnGroup(rows, index)
  const edits: { rowId: number; expectedVersion: number; text: string; merge: false }[] = []
  for (let row = start + 1; row <= end; row += 1) edits.push({ rowId: rows[row].id, expectedVersion: rows[row].version, text: rows[row].text, merge: false })
  return edits
}

/** 拆分：去掉组内第二行起的合并标记，内容保留。 */
export function splitEdits(rows: readonly MergeRow[], field: CellField, index: number): CellEdit[] {
  const { start, end } = mergeGroup(rows, field, index)
  const edits: CellEdit[] = []
  for (let i = start + 1; i <= end; i++) edits.push({ rowId: rows[i].id, expectedVersion: rows[i].version ?? 0, field, merge: false })
  return edits
}

/** 剪贴板文本（Excel 的制表符分隔，含换行的格子用引号包起来）。 */
export function toClipboardText(matrix: readonly (readonly string[])[]): string {
  return matrix.map((line) => line.map((cell) => /[\t\n\r"]/.test(cell) ? `"${cell.replace(/"/g, '""')}"` : cell).join('\t')).join('\n')
}

export interface ParsedPerson { name: string; notes: string[]; phone: string; email: string; wechat: string; /** 其他「标签：内容」形式的联系方式（如 QQ、座机），原样保留。 */ others: string[] }

const FIELD_LINE = /^(电话|邮箱|微信)\s*[:：]\s*(.*)$/
const OTHER_LINE = /^[^\s:：]{1,10}\s*[:：]\s*\S/
/** 一段的第一行带冒号时（「运营总监：万庆」），除非冒号前是这些联系方式，否则它就是姓名，不能当成一行联系方式。 */
const CONTACT_LABEL = /^(QQ|qq|座机|手机|传真|分机|地址|电话号码)\s*[:：]/

/**
 * 人员格的文字拆成一个个人：姓名一行，其后 电话：/邮箱：/微信：，多人之间空一行。
 * 宽松解析：Excel 粘贴来的「姓名<制表符>电话：…」同行、多人之间没有空行、空的「电话：」行都能识别；
 * 已有电话/邮箱/微信的人后面再出现的无标签行视为下一个人的姓名。
 */
export function parsePeople(text: string): ParsedPerson[] {
  const people: ParsedPerson[] = []
  let current: ParsedPerson | null = null
  let hasDetail = false
  const blocks = text.replace(/\r\n?/g, '\n').split(/\n\s*\n/)
  for (const block of blocks) {
    current = null
    hasDetail = false
    for (const line of block.split('\n').flatMap((part) => part.split('\t')).map((part) => part.trim()).filter((part) => part !== '')) {
      const match = FIELD_LINE.exec(line)
      if (!match && OTHER_LINE.test(line) && (current || CONTACT_LABEL.test(line))) {
        if (!current) { current = { name: '', notes: [], phone: '', email: '', wechat: '', others: [] }; people.push(current) }
        hasDetail = true
        current.others.push(line)
        continue
      }
      if (!match) {
        if (current && !hasDetail) { current.notes.push(line); continue }
        current = { name: line, notes: [], phone: '', email: '', wechat: '', others: [] }
        people.push(current)
        hasDetail = false
        continue
      }
      if (!current) { current = { name: '', notes: [], phone: '', email: '', wechat: '', others: [] }; people.push(current) }
      hasDetail = true
      const value = match[2].trim()
      const slot = match[1] === '电话' ? 'phone' : match[1] === '邮箱' ? 'email' : 'wechat'
      // 同一种联系方式写了多行（两个电话）：第一行进固定位置，其余原样保留在 others 里，不互相覆盖
      if (current[slot] === '') current[slot] = value
      else if (value !== '') current.others.push(`${match[1]}：${value}`)
    }
  }
  return people
}

/** 存成统一格式：姓名、备注行，其后只写有内容的 电话：/邮箱：/微信：；人与人之间空一行。已经是这个格式的文字原样返回。 */
export function normalizePeopleText(text: string): string {
  return parsePeople(text).map((person) => {
    const lines = [person.name, ...person.notes].filter((line) => line !== '')
    if (person.phone) lines.push(`电话：${person.phone}`)
    if (person.email) lines.push(`邮箱：${person.email}`)
    if (person.wechat) lines.push(`微信：${person.wechat}`)
    lines.push(...person.others)
    return lines.join('\n')
  }).join('\n\n')
}

/** Excel 复制含换行的格子时会在外面加一层引号；存下来的文本不该带它。只处理「整段被一对引号包住、里面没有别的引号、且有换行」的情形。 */
export function stripExcelQuotes(text: string): string {
  const trimmed = text.trim()
  const inner = trimmed.slice(1, -1)
  if (trimmed.length >= 2 && trimmed.startsWith('"') && trimmed.endsWith('"') && inner.includes('\n') && !inner.includes('"')) return inner
  return text
}

export function parseClipboardText(text: string): string[][] {
  const normalized = text.replace(/\r\n?/g, '\n')
  const table: string[][] = []
  let line: string[] = []
  let cell = ''
  let quoted = false
  let cellStart = true
  for (let i = 0; i < normalized.length; i++) {
    const ch = normalized[i]
    if (quoted) {
      if (ch === '"') {
        if (normalized[i + 1] === '"') { cell += '"'; i++ } else quoted = false
      } else cell += ch
      continue
    }
    if (ch === '"' && cellStart) { quoted = true; cellStart = false; continue }
    if (ch === '\t') { line.push(cell); cell = ''; cellStart = true; continue }
    if (ch === '\n') { line.push(cell); table.push(line); line = []; cell = ''; cellStart = true; continue }
    cell += ch
    cellStart = false
  }
  if (cell !== '' || line.length > 0) { line.push(cell); table.push(line) }
  return table
}

const DETAIL_LINE = /^(电话|邮箱|微信)\s*[:：]\s*(.*)$/
const hasDetail = (cell: string) => cell.split('\n').some((line) => DETAIL_LINE.test(line.trim()))

/**
 * 识别从原 Excel 联络表直接复制的版式：项目｜姓名｜电话/邮箱/微信（各占一行）｜姓名｜电话/邮箱/微信｜群聊名｜串接工作…，
 * 每个项目占若干行（合并格只有第一行有值）。识别成功时转成本表的 项目｜窗口｜主管｜群聊名 四列；否则返回 null。
 */
export function parseExcelBlock(matrix: readonly (readonly string[])[]): string[][] | null {
  const at = (line: readonly string[], c: number) => (line[c] ?? '').trim()
  if (!matrix.some((line) => line.length >= 6 && hasDetail(at(line, 2)))) return null
  const projectColumnUsed = matrix.some((line) => at(line, 0) !== '' && at(line, 0) !== '项目')
  const startsBlock = (line: readonly string[]) => projectColumnUsed ? at(line, 0) !== '' && at(line, 0) !== '项目' : at(line, 1) !== ''
  const blocks: (readonly string[])[][] = []
  for (const line of matrix) {
    if (startsBlock(line)) blocks.push([line])
    else if (blocks.length > 0) blocks[blocks.length - 1].push(line)
  }
  const person = (block: readonly (readonly string[])[], nameColumn: number) => {
    const name = block.map((line) => at(line, nameColumn)).find((text) => text !== '') ?? ''
    const details: string[] = []
    for (const line of block) {
      for (const part of at(line, nameColumn + 1).split('\n')) {
        const match = DETAIL_LINE.exec(part.trim())
        if (match && match[2].trim() !== '') details.push(`${match[1]}：${match[2].trim()}`)
      }
    }
    return name === '' ? '' : [name, ...details].join('\n')
  }
  const result: string[][] = []
  for (const block of blocks) {
    // 没有任何电话/邮箱/微信行的块是标题或网址那类说明行，不当作项目。
    if (!block.some((line) => hasDetail(at(line, 2)) || hasDetail(at(line, 4)))) continue
    const project = projectColumnUsed ? at(block[0], 0) : ''
    const chat = block.map((line) => at(line, 5)).filter(Boolean).join('\n')
    result.push([project, person(block, 1), person(block, 3), chat])
  }
  return result.length > 0 ? result : null
}
