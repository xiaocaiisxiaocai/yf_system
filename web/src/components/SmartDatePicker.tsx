import { useState } from 'react'
import dayjs, { type Dayjs } from 'dayjs'
import { DatePicker, type DatePickerProps, type RangePickerProps } from '@arco-design/web-react'

/**
 * past: history filters (logs, submit time) — future days are disabled and the two panels open on last month and this month.
 * any: filters over dates that may lie ahead (due dates), nothing disabled.
 * future: form dates that point forward (需求完成时间), earlier days stay selectable but quick picks look ahead.
 */
export type DateMode = 'past' | 'any' | 'future'

type Shortcut = { text: string; value: () => Dayjs | Dayjs[] }

const today = () => dayjs()
const span = (from: () => Dayjs, to: () => Dayjs): (() => Dayjs[]) => () => [from().startOf('day'), to().endOf('day')]

function rangeShortcuts(mode: DateMode): Shortcut[] {
  const common: Shortcut[] = [
    { text: '今天', value: span(today, today) },
    { text: '近 7 天', value: span(() => today().subtract(6, 'day'), today) },
    { text: '近 30 天', value: span(() => today().subtract(29, 'day'), today) },
    { text: '本月', value: span(() => today().startOf('month'), mode === 'past' ? today : () => today().endOf('month')) },
    { text: '上月', value: span(() => today().subtract(1, 'month').startOf('month'), () => today().subtract(1, 'month').endOf('month')) },
  ]
  const ahead: Shortcut[] = mode === 'past' ? [] : [
    { text: '下月', value: span(() => today().add(1, 'month').startOf('month'), () => today().add(1, 'month').endOf('month')) },
  ]
  const years: Shortcut[] = [
    { text: '今年', value: span(() => today().startOf('year'), mode === 'past' ? today : () => today().endOf('year')) },
    { text: '去年', value: span(() => today().subtract(1, 'year').startOf('year'), () => today().subtract(1, 'year').endOf('year')) },
  ]
  return [...common, ...ahead, ...years]
}

function singleShortcuts(mode: DateMode): Shortcut[] {
  const at = (days: number) => () => today().add(days, 'day')
  const months = (count: number) => () => today().add(count, 'month')
  if (mode === 'future') {
    return [
      { text: '今天', value: at(0) }, { text: '明天', value: at(1) }, { text: '一周后', value: at(7) },
      { text: '两周后', value: at(14) }, { text: '一个月后', value: months(1) }, { text: '三个月后', value: months(3) },
    ]
  }
  return [
    { text: '今天', value: at(0) }, { text: '昨天', value: at(-1) }, { text: '一周前', value: at(-7) },
    { text: '一个月前', value: months(-1) }, { text: '三个月前', value: months(-3) },
  ]
}

const notFuture = (current: Dayjs) => current.isAfter(dayjs(), 'day')

/**
 * Range picker with quick ranges (today, last 7/30 days, this/last month, this/last year). The year and month in the panel
 * header are clickable, so any year is two clicks away.
 */
export function SmartRangePicker({ kind = 'past', ...props }: RangePickerProps & { kind?: DateMode }) {
  // Arco re-centres the panels on today when it opens, which leaves a fully greyed-out future month on the right.
  // For history filters the panels open on last month and this month until the user pages away or picks a range.
  const [panels, setPanels] = useState<Dayjs[]>()
  const empty = !props.value || props.value.every(item => !item)
  const lead = kind === 'past' && empty
  return <DatePicker.RangePicker
    allowClear
    shortcuts={rangeShortcuts(kind)}
    shortcutsPlacementLeft
    disabledDate={kind === 'past' ? notFuture : undefined}
    pickerValue={lead ? (panels ?? [today().subtract(1, 'month'), today()]) : undefined}
    {...props}
    onPickerValueChange={(strings, values) => { setPanels(values); props.onPickerValueChange?.(strings, values) }}
    onVisibleChange={visible => { if (!visible) setPanels(undefined); props.onVisibleChange?.(visible) }} />
}

/** Single date picker with quick picks; the footer's 此刻/今天 button stays. */
export function SmartDatePicker({ kind = 'any', ...props }: DatePickerProps & { kind?: DateMode }) {
  return <DatePicker
    allowClear
    shortcuts={singleShortcuts(kind)}
    disabledDate={kind === 'past' ? notFuture : undefined}
    {...props} />
}
