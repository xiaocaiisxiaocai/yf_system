import { normalizePeopleText, parsePeople } from './sheetMerge'

/** 人员编辑框里的一行：左边的类型（电话/邮箱/微信/备注/自定义标签）和右边的内容。 */
export interface DraftLine { label: string; value: string }
export interface DraftPerson { name: string; lines: DraftLine[] }

export const NOTE_LABEL = '备注'
export const LABEL_OPTIONS = ['电话', '邮箱', '微信']

const blankPerson = (): DraftPerson => ({ name: '', lines: [{ label: '电话', value: '' }, { label: '邮箱', value: '' }] })
export const newDraftPerson = blankPerson

/** 格子里的文字 → 编辑框的数据（一个人一张卡，右侧每行一个联系方式）。 */
export function peopleToDraft(text: string): DraftPerson[] {
  const people = parsePeople(text).map((person): DraftPerson => {
    const lines: DraftLine[] = person.notes.map((note) => ({ label: NOTE_LABEL, value: note }))
    if (person.phone) lines.push({ label: '电话', value: person.phone })
    if (person.email) lines.push({ label: '邮箱', value: person.email })
    if (person.wechat) lines.push({ label: '微信', value: person.wechat })
    for (const other of person.others) {
      const at = other.search(/[:：]/)
      lines.push(at < 0 ? { label: NOTE_LABEL, value: other } : { label: other.slice(0, at).trim(), value: other.slice(at + 1).trim() })
    }
    return { name: person.name, lines }
  })
  return people.length > 0 ? people : [blankPerson()]
}

/** 编辑框的数据 → 存回格子的统一文字格式；空行、空人员丢掉。 */
export function draftToText(people: readonly DraftPerson[]): string {
  const blocks: string[] = []
  for (const person of people) {
    const lines = person.lines
      .map((line) => ({ label: line.label.trim(), value: line.value.replace(/\s*\n\s*/g, ' ').trim() }))
      .filter((line) => line.value !== '')
      .map((line) => line.label === '' || line.label === NOTE_LABEL ? line.value : `${line.label}：${line.value}`)
    const name = person.name.replace(/\s*\n\s*/g, ' ').trim()
    if (name === '' && lines.length === 0) continue
    blocks.push([name, ...lines].filter((line) => line !== '').join('\n'))
  }
  return normalizePeopleText(blocks.join('\n\n'))
}
