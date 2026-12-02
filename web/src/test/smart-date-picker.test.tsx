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
})
