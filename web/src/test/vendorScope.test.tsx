import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import { it, expect, vi, afterEach } from 'vitest'
import http from '../api/client'
import VendorScopeDialog from '../pages/org/users/VendorScopeDialog'
import BatchVendorScopeDialog from '../pages/org/users/BatchVendorScopeDialog'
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

it('批量设置默认不选择范围，确认覆盖及版本后才提交', async () => {
  const post = vi.spyOn(http, 'post').mockResolvedValue({ data: {
    users: [{ userId: 32, version: 3, all: true, vendorIds: [] }, { userId: 41, version: 7, all: false, vendorIds: [2] }],
    vendors: [{ id: 2, name: '厂商甲', status: 'ACTIVE' }],
    canGrantAll: true,
  } })
  const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} })
  const saved = vi.fn()
  render(<BatchVendorScopeDialog userIds={[32, 41]} onSaved={saved} onClose={vi.fn()} />)

  const none = await screen.findByRole('radio', { name: '无可查看厂商' })
  expect(screen.getByRole('button', { name: '下一步' })).toBeDisabled()
  expect(screen.getAllByRole('radio').every(radio => !(radio as HTMLInputElement).checked)).toBe(true)
  fireEvent.click(none)
  fireEvent.click(screen.getByRole('button', { name: '下一步' }))
  expect(await screen.findByText('将覆盖 2 个账号原有的厂商范围。')).toBeVisible()
  expect(put).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: '返回修改' }))
  expect(none).not.toBeInTheDocument()
  expect(screen.getByRole('radio', { name: '无可查看厂商' })).toBeChecked()
  fireEvent.click(screen.getByRole('button', { name: '下一步' }))
  fireEvent.click(screen.getByRole('button', { name: '确认覆盖' }))
  await waitFor(() => expect(saved).toHaveBeenCalledTimes(1))
  expect(post).toHaveBeenCalledWith('/admin/users/vendor-scope/batch/preview', { userIds: [32, 41] }, expect.anything())
  expect(put).toHaveBeenCalledWith('/admin/users/vendor-scope/batch', {
    users: [{ userId: 32, expectedVersion: 3 }, { userId: 41, expectedVersion: 7 }],
    all: false,
    vendorIds: [],
  })
})

it('委派范围有限时禁选全部，指定模式必须勾选厂商才能确认', async () => {
  vi.spyOn(http, 'post').mockResolvedValue({ data: {
    users: [{ userId: 32, version: 7, all: false, vendorIds: [2] }],
    vendors: [{ id: 2, name: '厂商甲', status: 'ACTIVE' }],
    canGrantAll: false,
  } })
  const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} })
  render(<BatchVendorScopeDialog userIds={[32]} onSaved={vi.fn()} onClose={vi.fn()} />)
  expect(await screen.findByRole('radio', { name: '全部厂商' })).toBeDisabled()
  fireEvent.click(screen.getByRole('radio', { name: '指定厂商' }))
  expect(screen.getByRole('button', { name: '下一步' })).toBeDisabled()
  fireEvent.click(screen.getByRole('combobox'))
  fireEvent.click(await screen.findByText('厂商甲', { selector: '.arco-select-option' }))
  fireEvent.click(screen.getByRole('button', { name: '下一步' }))
  expect(await screen.findByText('将覆盖 1 个账号原有的厂商范围。')).toBeVisible()
  expect(put).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: '确认覆盖' }))
  await waitFor(() => expect(put).toHaveBeenCalledWith('/admin/users/vendor-scope/batch', {
    users: [{ userId: 32, expectedVersion: 7 }], all: false, vendorIds: [2],
  }))
})
