import { fireEvent, render, screen } from '@testing-library/react'
import dayjs from 'dayjs'
import { describe, expect, it, vi } from 'vitest'
import { SmartDatePicker, SmartRangePicker } from '../components/SmartDatePicker'

const open = (container: HTMLElement) => fireEvent.click(container.querySelector('.arco-picker input') as HTMLElement)

describe('智能日期选择器', () => {
  it('历史范围提供快捷范围，选「近 7 天」得到截止今天的七天', () => {
    const change = vi.fn()
    const { container } = render(<SmartRangePicker format="YYYY-MM-DD" onChange={change} />)
    open(container)
    for (const text of ['今天', '近 7 天', '近 30 天', '本月', '上月', '今年', '去年']) expect(screen.getByText(text)).toBeInTheDocument()
    expect(screen.queryByText('下月')).not.toBeInTheDocument()
    fireEvent.click(screen.getByText('近 7 天'))
    expect(change).toHaveBeenCalledOnce()
    expect(change.mock.calls[0][0]).toEqual([dayjs().subtract(6, 'day').format('YYYY-MM-DD'), dayjs().format('YYYY-MM-DD')])
  })

  it('「去年」覆盖去年全年，「今年」只到今天', () => {
    const change = vi.fn()
    const { container } = render(<SmartRangePicker format="YYYY-MM-DD" onChange={change} />)
    open(container)
    fireEvent.click(screen.getByText('去年'))
    const last = dayjs().subtract(1, 'year').year()
    expect(change.mock.calls[0][0]).toEqual([`${last}-01-01`, `${last}-12-31`])
    open(container)
    fireEvent.click(screen.getByText('今年'))
    expect(change.mock.calls[1][0]).toEqual([`${dayjs().year()}-01-01`, dayjs().format('YYYY-MM-DD')])
  })

  it('历史范围不能选未来日期，可含未来的范围多一个「下月」', () => {
    const past = render(<SmartRangePicker format="YYYY-MM-DD" />)
    open(past.container)
    // Days after today are greyed out; on the last day of a month there is nothing ahead to grey out in view.
    if (dayjs().add(1, 'day').month() === dayjs().month()) {
      expect(document.querySelectorAll('.arco-picker-cell-in-view.arco-picker-cell-disabled').length).toBeGreaterThan(0)
    }
    past.unmount()
    const any = render(<SmartRangePicker kind="any" format="YYYY-MM-DD" />)
    open(any.container)
    expect(screen.getByText('下月')).toBeInTheDocument()
  })

  it('需求完成时间一类向后的日期提供「一周后」「一个月后」', () => {
    const change = vi.fn()
    const { container } = render(<SmartDatePicker kind="future" format="YYYY-MM-DD" onChange={change} />)
    open(container)
    expect(screen.getByText('一个月后')).toBeInTheDocument()
    fireEvent.click(screen.getByText('一周后'))
    expect(change.mock.calls[0][0]).toBe(dayjs().add(7, 'day').format('YYYY-MM-DD'))
  })

  const type = (container: HTMLElement, value: string) =>
    fireEvent.change(container.querySelector('.arco-picker input') as HTMLElement, { target: { value } })

  it('键入完整有效的日期不按 Enter 就生效，未输完或不存在的日期不提交', () => {
    const change = vi.fn()
    const { container } = render(<SmartDatePicker value="2026-12-20" onChange={change} />)
    open(container)
    for (const text of ['2026-12-', '2026-12-2', '2026-02-31', '2026/12/25']) type(container, text)
    expect(change).not.toHaveBeenCalled()
    type(container, '2026-12-25')
    expect(change).toHaveBeenCalledOnce()
    expect(change.mock.calls[0][0]).toBe('2026-12-25')
  })

  it('键入不可选的日期不提交：past 的未来日期，以及调用方自己禁用的日期', () => {
    const change = vi.fn()
    const past = render(<SmartDatePicker kind="past" onChange={change} />)
    open(past.container)
    type(past.container, dayjs().add(1, 'day').format('YYYY-MM-DD'))
    expect(change).not.toHaveBeenCalled()
    type(past.container, dayjs().format('YYYY-MM-DD'))
    expect(change).toHaveBeenCalledOnce()
    past.unmount()
    const custom = render(<SmartDatePicker disabledDate={(day) => day.year() < 2026} onChange={change} />)
    open(custom.container)
    type(custom.container, '2025-12-31')
    expect(change).toHaveBeenCalledOnce()
  })
})
