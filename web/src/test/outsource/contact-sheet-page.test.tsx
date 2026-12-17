import { render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import http from '../../api/client'
import ContactSheetPage from '../../outsource/contactSheet/ContactSheetPage'
import { useAuth } from '../../store/auth'

const sheet = (vendorId: number, vendorName: string) => ({
  vendorId, vendorName, version: 1, headerNote: '', departments: [], rows: [], internalColumns: [], vendorColumns: [], columns: [],
})

describe('对接联络表只读入口', () => {
  beforeEach(() => {
    useAuth.setState({
      user: { id: 9, employeeNo: 'E09', realName: '查看员', email: 'v@example.test', userType: 'INTERNAL', supplierId: null, isSystemAdmin: false },
      token: 't', permissions: ['outsource:contact_view'],
    })
    vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
      if (url === '/outsource/contacts/vendors') {
        return { data: [{ id: 1, name: '停用厂商', status: 'DISABLED' }, { id: 2, name: '厂商乙', status: 'ACTIVE' }, { id: 3, name: '厂商丙', status: 'ACTIVE' }] }
      }
      const id = Number(/vendors\/(\d+)\/sheet/.exec(url)?.[1])
      return { data: sheet(id, id === 3 ? '厂商丙' : '厂商乙') }
    })
  })
  afterEach(() => { vi.restoreAllMocks() })

  it('只有查看权限时也能按厂商打开联络表，且不出现修改入口', async () => {
    render(<MemoryRouter initialEntries={['/outsource/contacts?vendor=3']}><ContactSheetPage /></MemoryRouter>)
    expect(await screen.findByText('厂商丙')).toBeVisible()
    // 厂商名称在父页面先显示，部门栏要等子面板完成第二次请求才出现。
    expect(await screen.findByRole('tablist', { name: '部门' })).toBeVisible()
    expect(http.get).toHaveBeenCalledWith('/outsource/contacts/vendors/3/sheet', expect.anything())
    expect(screen.queryByRole('button', { name: '导出联络表' })).toBeNull()
    expect(screen.queryByRole('button', { name: '导入联络表' })).toBeNull()
    expect(screen.queryByText('停用厂商')).toBeNull()
  })

  it('网址没有指定厂商时打开第一家启用的厂商', async () => {
    render(<MemoryRouter initialEntries={['/outsource/contacts']}><ContactSheetPage /></MemoryRouter>)
    expect(await screen.findByText('厂商乙')).toBeVisible()
    expect(await screen.findByRole('tablist', { name: '部门' })).toBeVisible()
    expect(http.get).toHaveBeenCalledWith('/outsource/contacts/vendors/2/sheet', expect.anything())
  })
})
