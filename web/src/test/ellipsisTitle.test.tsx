import { fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { describe, expect, it } from 'vitest'
import ResizableTable from '../components/ResizableTable'

describe('截断列的悬浮全文', () => {
  it('渲染成非字符串节点的截断单元格，鼠标移入后补上 title', () => {
    render(<MemoryRouter><ResizableTable tableId="ellipsis-title" rowKey="id" pagination={false}
      columns={[{ title: '备注', dataIndex: 'note', width: 120, ellipsis: true, render: (value: string) => <span>{value}</span> }]}
      data={[{ id: 1, note: '一段很长很长的备注内容' }]} /></MemoryRouter>)
    const text = screen.getByText('一段很长很长的备注内容')
    const cell = text.closest('.arco-table-cell-text-ellipsis') as HTMLElement
    expect(cell).not.toBeNull()
    Object.defineProperty(cell, 'scrollWidth', { configurable: true, value: 300 })
    Object.defineProperty(cell, 'clientWidth', { configurable: true, value: 100 })
    fireEvent.mouseOver(text)
    expect(cell.title).toBe('一段很长很长的备注内容')
  })
})
