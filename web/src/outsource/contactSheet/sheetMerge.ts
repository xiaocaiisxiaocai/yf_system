/** 联络表单元格的文字处理：剪贴板文本与人员格格式（不依赖 React）。 */

/** 剪贴板文本（Excel 的制表符分隔，含换行的格子用引号包起来）。 */
export function toClipboardText(matrix: readonly (readonly string[])[]): string {
  return matrix.map((line) => line.map((cell) => /[\t\n\r"]/.test(cell) ? `"${cell.replace(/"/g, '""')}"` : cell).join('\t')).join('\n')
}

export interface ParsedPerson { name: string; notes: string[]; phone: string; email: string; wechat: string; /** 其他「标签：内容」形式的联系方式（如 QQ、座机），原样保留。 */ others: string[] }

const FIELD_LINE = /^(电话|邮箱|微信)\s*[:：]\s*(.*)$/
const OTHER_LINE = /^[^\s:：]{1,10}\s*[:：]\s*\S/

/**
 * 人员格的文字拆成一个个人：姓名一行，其后 电话：/邮箱：/微信：，多人之间空一行。
 * 一段里第一行只要不是 电话：/邮箱：/微信：，就是姓名（冒号不特殊处理，「运营总监：万庆」整行是姓名）。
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
      if (!match && current && OTHER_LINE.test(line)) {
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
