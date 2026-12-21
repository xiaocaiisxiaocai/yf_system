import { describe, expect, it } from 'vitest'
import { alignSideRows } from '../../outsource/contactSheet/alignRows'

function side(rows: Array<[string, number]>, top = 0) {
  const scroll = document.createElement('div')
  scroll.className = 'contact-sheet-scroll'
  scroll.getBoundingClientRect = () => ({ top, bottom: top + 500 } as DOMRect)
  const table = document.createElement('table')
  const body = document.createElement('tbody')
  for (const [key, height] of rows) {
    const row = document.createElement('tr')
    row.setAttribute('data-align-row', key)
    // jsdom 不排版：设了高度就报设定值，否则报“自然高度”。
    row.getBoundingClientRect = () => ({ height: row.style.height ? parseFloat(row.style.height) : height } as DOMRect)
    body.append(row)
  }
  table.append(body)
  scroll.append(table)
  return scroll
}

const heights = (container: HTMLElement) =>
  Array.from(container.querySelectorAll<HTMLTableRowElement>('tr')).map((row) => row.style.height)

describe('对接联络表左右两侧行高对齐', () => {
  it('同键的行取两侧较高者', () => {
    const container = document.createElement('div')
    container.append(side([['note', 40], ['row:1', 60], ['row:2', 31]]), side([['note', 100], ['row:1', 90], ['row:2', 31]]))
    alignSideRows(container, true)
    expect(heights(container)).toEqual(['100px', '90px', '31px', '100px', '90px', '31px'])
  })

  it('跨三行的联系人在前两行撑高后仍保留末行的分配高度', () => {
    const container = document.createElement('div')
    const left = side([['row:1', 211], ['row:2', 191], ['row:3', 50]])
    const right = side([['row:1', 68.328125], ['row:2', 112.421875], ['row:3', 110.25]])
    const rows = right.querySelectorAll('tr')
    rows[0].insertCell().rowSpan = 3
    // 模拟浏览器重分配：前两行已足够容纳合并内容时，未指定高度的末行会缩回 50px。
    const natural = rows[2].getBoundingClientRect
    rows[2].getBoundingClientRect = () =>
      rows[0].style.height && !rows[2].style.height ? { height: 50 } as DOMRect : natural()
    container.append(left, right)
    alignSideRows(container, true)
    const boundaries = (scroll: HTMLElement) => {
      let bottom = 0
      return Array.from(scroll.querySelectorAll('tr'), (row) => (bottom += row.getBoundingClientRect().height))
    }
    expect(boundaries(left)).toEqual([211, 402, 512.25])
    expect(boundaries(right)).toEqual(boundaries(left))
  })

  it('内容变少后重新量，上下排列时清掉高度', () => {
    const container = document.createElement('div')
    container.append(side([['note', 40]]), side([['note', 100]]))
    alignSideRows(container, true)
    expect(heights(container)).toEqual(['100px', '100px'])
    alignSideRows(container, false)
    expect(heights(container)).toEqual(['', ''])
  })

  it('窄屏折成上下两行时不对齐', () => {
    const container = document.createElement('div')
    container.append(side([['note', 40]]), side([['note', 100]], 520))
    alignSideRows(container, true)
    expect(heights(container)).toEqual(['', ''])
  })
})
