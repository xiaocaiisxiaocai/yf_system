import { render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ResizableTable from '../components/ResizableTable'

const columns = [
  { title: '名称', dataIndex: 'name' },
  { title: '状态', dataIndex: 'status', render: (value: string) => <b>{value}</b> },
  { title: '操作', render: (_: unknown, record: { name: string }) => <button type="button">编辑{record.name}</button> },
]
const data = [{ id: 1, name: '甲', status: '启用' }, { id: 2, name: '乙', status: '' }]

function mockPhone(matches: boolean) {
  vi.stubGlobal('matchMedia', (query: string) => ({
    matches, media: query, addEventListener: () => {}, removeEventListener: () => {},
  }))
}

afterEach(() => vi.unstubAllGlobals())

function renderTable(mobileCards: boolean) {
  return render(
    <MemoryRouter>
      <ResizableTable tableId="mobile-cards-test" rowKey="id" mobileCards={mobileCards} columns={columns} data={data} />
    </MemoryRouter>,
  )
}

describe('ResizableTable mobileCards', () => {
  it('手机宽度下渲染成卡片：首列作标题，其余列带标签，操作在底部', () => {
    mockPhone(true)
    const view = renderTable(true)
    expect(view.container.querySelectorAll('.mobile-card')).toHaveLength(2)
    expect(view.container.querySelector('table')).toBeNull()
    expect(screen.getAllByText('状态')).toHaveLength(2)
    expect(screen.getByRole('button', { name: '编辑甲' })).toBeInTheDocument()
    expect(view.container.querySelectorAll('.mobile-card-actions')).toHaveLength(2)
  })

  it('宽屏或未开启时仍是表格', () => {
    mockPhone(false)
    expect(renderTable(true).container.querySelector('.mobile-card')).toBeNull()
    mockPhone(true)
    const off = renderTable(false)
    expect(off.container.querySelector('.mobile-card')).toBeNull()
  })
})
