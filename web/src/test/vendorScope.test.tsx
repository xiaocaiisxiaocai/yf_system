import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import { it, expect, vi, afterEach } from 'vitest'
import http from '../api/client'
import VendorScopeDialog from '../pages/org/users/VendorScopeDialog'
import type { UserRow } from '../pages/org/users/shared'

const user = { id: 32, realName: '测试查看员' } as UserRow
afterEach(() => { vi.restoreAllMocks() })

it('从全部切换到空厂商集合时按空集合保存，并携带读取版本', async () => {
  vi.spyOn(http, 'get').mockResolvedValue({ data: {
    all: true, vendorIds: [], version: 7, vendors: [{ id: 2, name: '厂商甲', status: 'ACTIVE' }], canGrantAll: true,
  } })
  const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} })
  const close = vi.fn()
  render(<VendorScopeDialog user={user} onClose={close} />)
  const all = await screen.findByRole('checkbox')
  expect(all).toBeChecked()
  fireEvent.click(all)
  expect(all).not.toBeChecked()
  fireEvent.click(screen.getByRole('button', { name: '确定' }))
  await waitFor(() => expect(close).toHaveBeenCalledTimes(1))
  expect(put).toHaveBeenCalledWith('/admin/users/32/vendor-scope', { all: false, expectedVersion: 7, vendorIds: [] })
})

it('限定范围的委派人不能选择全部，加载失败不会提交默认值', async () => {
  vi.spyOn(http, 'get').mockResolvedValueOnce({ data: {
    all: false, vendorIds: [], version: 4, vendors: [], canGrantAll: false,
  } }).mockRejectedValueOnce(new Error('failed'))
  const put = vi.spyOn(http, 'put')
  const first = render(<VendorScopeDialog user={user} onClose={vi.fn()} />)
  expect(await screen.findByRole('checkbox')).toBeDisabled()
  first.unmount()
  render(<VendorScopeDialog user={user} onClose={vi.fn()} />)
  await screen.findByText(/厂商范围加载失败|failed/)
  expect(screen.getByRole('button', { name: '确定' })).toBeDisabled()
  expect(put).not.toHaveBeenCalled()
})
