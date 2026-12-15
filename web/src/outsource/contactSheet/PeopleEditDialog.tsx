import { useState, type ClipboardEvent } from 'react'
import { Button, Input, Modal, Select } from '@arco-design/web-react'
import { IconDelete, IconPlus } from '@arco-design/web-react/icon'
import { stripExcelQuotes } from './sheetMerge'
import { LABEL_OPTIONS, draftToText, newDraftPerson, peopleToDraft, type DraftLine, type DraftPerson } from './peopleDraft'

/** 人员格的编辑框：每个人一张卡，左边姓名，右边按行添加电话 / 邮箱 / 微信等；保存时仍写回原来的文字格式。 */
type KeyedLine = DraftLine & { key: number }
type KeyedPerson = { key: number; name: string; lines: KeyedLine[] }

let lastKey = 0
const nextKey = () => { lastKey += 1; return lastKey }
const keyed = (person: DraftPerson): KeyedPerson => ({ key: nextKey(), name: person.name, lines: person.lines.map((line) => ({ ...line, key: nextKey() })) })

export default function PeopleEditDialog({ title, value, seed, onSave, onCancel }: {
  title: string
  value: string
  /** 在空格子上直接打字时带进来的第一个字符，作为姓名的开头。 */
  seed?: string
  onSave: (text: string) => void
  onCancel: () => void
}) {
  const [people, setPeople] = useState<KeyedPerson[]>(() => {
    const list = peopleToDraft(value).map(keyed)
    return seed && value.trim() === '' ? [{ ...list[0], name: seed }] : list
  })
  const patch = (index: number, change: Partial<KeyedPerson>) => setPeople((list) => list.map((person, at) => at === index ? { ...person, ...change } : person))
  const patchLine = (index: number, lineIndex: number, change: Partial<DraftLine>) =>
    setPeople((list) => list.map((person, at) => at === index ? { ...person, lines: person.lines.map((line, i) => i === lineIndex ? { ...line, ...change } : line) } : person))
  // 在姓名或内容框里粘贴多行文字（如从 Excel 复制的整个格子）：整段按格式拆成这张卡的内容，不再挤成一行。
  const pasteInto = (event: ClipboardEvent<HTMLDivElement>, index: number) => {
    const text = event.clipboardData.getData('text/plain')
    if (!/[\n\t]/.test(text.trim())) return
    const parsed = peopleToDraft(stripExcelQuotes(text)).map(keyed)
    if (parsed.length === 0) return
    event.preventDefault()
    setPeople((list) => [...list.slice(0, index), ...parsed, ...list.slice(index + 1)])
  }

  return (
    <Modal visible title={title} className="people-edit" unmountOnExit maskClosable={false} onCancel={onCancel} onOk={() => onSave(draftToText(people))} okText="保存" cancelText="取消"
      footer={(cancelButton, okButton) => (
        <div className="people-edit-footer">
          <Button type="text" icon={<IconPlus />} onClick={() => setPeople((list) => [...list, keyed(newDraftPerson())])}>添加人员</Button>
          <span>{cancelButton}{okButton}</span>
        </div>
      )}>
      {people.map((person, index) => (
        <div key={person.key} className="people-edit-person" onPaste={(event) => pasteInto(event, index)}>
          <div className="people-edit-name">
            <Input aria-label="姓名" placeholder="姓名" value={person.name} autoFocus={index === 0} onChange={(name) => patch(index, { name })} />
            {people.length > 1 && <Button size="mini" status="danger" type="text" onClick={() => setPeople((list) => list.filter((_, at) => at !== index))}>删除此人</Button>}
          </div>
          <div className="people-edit-lines">
            {person.lines.map((line, lineIndex) => (
              <div key={line.key} className="people-edit-line">
                <Select aria-label="类型" allowCreate size="small" value={line.label} options={LABEL_OPTIONS} onChange={(label) => patchLine(index, lineIndex, { label: String(label ?? '') })} />
                <Input aria-label="内容" size="small" value={line.value} onChange={(text) => patchLine(index, lineIndex, { value: text })} />
                <Button aria-label="删除这一行" size="mini" type="text" status="danger" icon={<IconDelete />} onClick={() => patch(index, { lines: person.lines.filter((_, i) => i !== lineIndex) })} />
              </div>
            ))}
            <Button size="mini" type="text" icon={<IconPlus />} onClick={() => patch(index, { lines: [...person.lines, { key: nextKey(), label: '电话', value: '' }] })}>添加一行</Button>
          </div>
        </div>
      ))}
    </Modal>
  )
}
