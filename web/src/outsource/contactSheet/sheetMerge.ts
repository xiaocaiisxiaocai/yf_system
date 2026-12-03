/** 联络表的表格视图：合并单元格、剪贴板文本和单元格修改的纯逻辑（不依赖 React）。 */

export type CellField = 'project' | 'internalWindow' | 'internalManager' | 'groupChat' | 'vendorWindow' | 'vendorManager' | 'remark' | 'internalNote'

/** 与后端 `ContactCells` 一致：merge_up 里每列一位，表示该格与上一行同列的格合并。 */
export const FIELD_BITS: Record<CellField, number> = {
  project: 1, internalWindow: 2, internalManager: 4, groupChat: 8, vendorWindow: 16, vendorManager: 32, remark: 64, internalNote: 128,
}
export const PEOPLE_FIELDS: ReadonlySet<CellField> = new Set(['internalWindow', 'internalManager', 'vendorWindow', 'vendorManager'])
export const isPeopleField = (field: CellField) => PEOPLE_FIELDS.has(field)

export interface MergePerson {
  personId?: number
  name: string
  phone: string
  email?: string | null
  wechat?: string | null
}

export interface MergeRow {
  id: number
  version?: number
  mergeUp?: number
  project: string
  groupChat: string
  remark: string
  internalNote?: string
  internalWindow: MergePerson[]
  internalManager: MergePerson[]
  vendorWindow: MergePerson[]
  vendorManager: MergePerson[]
}

/** 与导出、导入同一格式：姓名一行，其后 电话：/邮箱：/微信：，多人之间空一行。 */
export function peopleText(people: readonly MergePerson[]): string {
  return people.map((person) => {
    const lines = [person.name]
    if (person.phone) lines.push(`电话：${person.phone}`)
    if (person.email) lines.push(`邮箱：${person.email}`)
    if (person.wechat) lines.push(`微信：${person.wechat}`)
    return lines.join('\n')
  }).join('\n\n')
}

export function cellText(row: MergeRow, field: CellField): string {
  switch (field) {
    case 'project': return row.project
    case 'groupChat': return row.groupChat
    case 'remark': return row.remark
    case 'internalNote': return row.internalNote ?? ''
    default: return peopleText(row[field])
  }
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
  personIds?: number[] | null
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
    const base = { rowId: rows[i].id, expectedVersion: rows[i].version ?? 0, field, merge: true as const }
    edits.push(isPeopleField(field)
      ? { ...base, personIds: head[field as 'internalWindow'].map((person) => person.personId ?? 0) }
      : { ...base, text: cellText(head, field) })
  }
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
