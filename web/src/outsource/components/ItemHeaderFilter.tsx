import { useState } from 'react'
import { AutoComplete, Button, Checkbox, Input, Radio, Select } from '@arco-design/web-react'
import { SmartDatePicker, SmartRangePicker } from '../../components/SmartDatePicker'
import './ColumnFilterPanel.css'

export type FilterControl = 'text' | 'number' | 'date' | 'range' | 'choice' | 'multi' | 'customer' | 'workOrders'
export type FilterOption = { label: string; value: string }
export interface HeaderFilterProps {
  label: string
  control: FilterControl
  values: string[]
  options?: FilterOption[]
  onApply: (values: string[]) => void
}

// Keep nested pickers inside the filter popup so choosing an option does not dismiss the column filter.
const popupParent = (node: HTMLElement) => node.parentElement ?? node

/** 超过这个数量的单选项改用带搜索的下拉框。 */
const LISTED_OPTIONS = 8

export default function ItemHeaderFilter({ label, control, values, options = [], onApply }: HeaderFilterProps) {
  const [draft, setDraft] = useState(values)
  const [optionSearch, setOptionSearch] = useState('')
  const value = draft[0] ?? ''
  const setValue = (next?: string) => setDraft(next ? [next] : [])
  // A single pick (option, date, finished range) is the whole filter, so it applies at once.
  const pick = (next?: string) => { const values = next ? [next] : []; setDraft(values); onApply(values) }
  const name = `筛选${label}`
  const apply = () => onApply(draft)
  let input
  if (control === 'workOrders') {
    const syncStatus = draft[1] ?? ''
    input = <>
      <Input.TextArea autoFocus autoSize={{ minRows: 1, maxRows: 6 }} placeholder={`筛选${label}，可粘贴多个`}
        value={value} onChange={text => setDraft([text, syncStatus])}
        onPressEnter={event => { if (!event.shiftKey) { event.preventDefault(); apply() } }} />
      {/* 只有一个取值：用复选框，下拉框的弹层会盖住下面的按钮。 */}
      <Checkbox checked={syncStatus === 'unsynced'}
        onChange={checked => { const next = [value, checked ? 'unsynced' : '']; setDraft(next); onApply(next) }}>只看尚未同步</Checkbox>
    </>
  } else if (control === 'choice' && options.length <= LISTED_OPTIONS) {
    // 选项少时直接列出；下拉框的弹层会盖住下面的按钮。
    input = <Radio.Group className="outsource-column-filter-options" aria-label={name} direction="vertical"
      value={value} onChange={pick}>
      {options.map(option => <Radio key={option.value} value={option.value}>{option.label}</Radio>)}
    </Radio.Group>
  } else if (control === 'choice') {
    input = <Select aria-label={name} placeholder="全部" allowClear showSearch options={options}
      value={value || undefined} onChange={pick} getPopupContainer={popupParent} />
  } else if (control === 'multi') {
    const keyword = optionSearch.trim().toLocaleLowerCase()
    const matches = options.filter(option => option.label.toLocaleLowerCase().includes(keyword))
    input = <>
      {options.length > 8 && <Input aria-label={`搜索${label}`} placeholder={`搜索${label}`} allowClear value={optionSearch} onChange={setOptionSearch} />}
      <div className="outsource-column-filter-options" role="group" aria-label={name}>
        {matches.length === 0 && <span>没有可选项</span>}
        {matches.map(option => <Checkbox key={option.value} checked={draft.includes(option.value)} onChange={checked => {
          setDraft(current => checked ? [...current, option.value] : current.filter(value => value !== option.value))
        }}>{option.label}</Checkbox>)}
      </div>
    </>
  } else if (control === 'customer') {
    input = <AutoComplete inputProps={{ 'aria-label': name }} placeholder="输入或选择客户" allowClear value={value}
      data={options.map(option => ({ name: option.label, value: option.value }))}
      filterOption={(text, option) => String(option.props.children).toLowerCase().includes(text.toLowerCase())}
      onChange={setValue} onSelect={pick} onPressEnter={apply} getPopupContainer={popupParent} />
  } else if (control === 'range') {
    input = <SmartRangePicker kind="any" shortcutsPlacementLeft={false} aria-label={name} placeholder={['开始日期', '结束日期']} getPopupContainer={popupParent}
      value={draft.length === 2 ? [draft[0], draft[1]] : undefined} onChange={next => { const values = next ?? []; setDraft(values); if (values.length === 2) onApply(values) }} />
  } else if (control === 'date') {
    // pick 会立即筛选并关闭弹层：键入的日期等按 Enter 再生效，否则只改到一半就被应用。
    input = <SmartDatePicker commitTyped={false} aria-label={name} placeholder="选择日期" value={value || undefined}
      onChange={pick} getPopupContainer={popupParent} />
  } else {
    input = <Input aria-label={name} autoFocus allowClear placeholder={control === 'number' ? '输入数值' : '输入关键字'}
      type={control === 'number' ? 'number' : 'text'} value={value} onChange={setValue} onPressEnter={apply} />
  }
  return <div className={`outsource-column-filter${control === 'range' ? ' outsource-column-filter--range' : ''}`}>
    {input}
    <div className="outsource-column-filter-actions">
      <Button size="mini" onClick={() => onApply([])}>重置</Button>
      <Button size="mini" type="primary" onClick={apply}>筛选</Button>
    </div>
  </div>
}
