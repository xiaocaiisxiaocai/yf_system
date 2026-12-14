import { useState } from 'react'
import { Button, Checkbox, Input } from '@arco-design/web-react'
import './ColumnFilterPanel.css'

interface Props {
  label: string
  value: string
  words?: Record<string, string>
  onApply: (text: string) => void
}

/** The header filter of one column: a word list for coded fields, otherwise "contains" text. */
export default function ColumnFilterPanel({ label, value, words, onApply }: Props) {
  const [text, setText] = useState(value)
  const picked = text.split(/\s+/).filter(Boolean)
  return <div className="outsource-column-filter">
    {words
      // 选项固定且很少，直接列出勾选；下拉框的弹层会盖住下面的按钮。
      ? <div className="outsource-column-filter-options" role="group" aria-label={`筛选${label}`}>
        {Object.entries(words).map(([code, text]) => <Checkbox key={code} checked={picked.includes(code)}
          onChange={(checked) => setText((checked ? [...picked, code] : picked.filter((item) => item !== code)).join(' '))}>{text}</Checkbox>)}
      </div>
      : <Input.TextArea autoFocus autoSize={{ minRows: 1, maxRows: 6 }} placeholder={`筛选${label}，可粘贴多个`} value={text} onChange={setText}
        onPressEnter={(event) => { if (!event.shiftKey) { event.preventDefault(); onApply(text) } }} />}
    <div className="outsource-column-filter-actions">
      <Button size="mini" onClick={() => { setText(''); onApply('') }}>重置</Button>
      <Button size="mini" type="primary" onClick={() => onApply(text)}>筛选</Button>
    </div>
  </div>
}
