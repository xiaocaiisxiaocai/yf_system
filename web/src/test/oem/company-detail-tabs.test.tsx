import { act, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { OemProvider } from '../../oem/OemContext'
import type { OemApi } from '../../oem/api/OemApi'
import type { Company } from '../../oem/api/types'
import CompaniesPage from '../../oem/pages/admin/CompaniesPage'
import { useAuth } from '../../store/auth'

// 联络表自己有大量测试；这里只关心它在详情页里的位置，用占位组件代替。
vi.mock('../../outsource/contactSheet/ContactSheetPanel', () => ({
  default: ({ embedded }: { embedded?: boolean }) => <section aria-label="对接联络表">联络表内容{embedded ? '（页签内）' : ''}</section>,
}))

const vendor: Company = {
  id: 7, version: 'company-v1', name: '甲厂商', remark: null, status: 'ACTIVE', allowElectricalHandoff: false,
  accountCount: 0, activeAccountCount: 0, contactCount: 0, createdAt: '2026-10-05T00:00:00Z', updatedAt: '2026-10-05T00:00:00Z',
}

function renderPage(authPermissions: string[]) {
  useAuth.setState({ permissions: authPermissions })
  const api = {
    companies: vi.fn().mockResolvedValue({ list: [vendor], total: 1, page: 1, pageSize: 100 }),
    accounts: vi.fn().mockResolvedValue([]),
    contacts: vi.fn().mockResolvedValue([]),
    allInternalRecipients: vi.fn().mockResolvedValue([]),
  } as unknown as OemApi
  render(
    <OemProvider value={{ api, realm: 'internal', base: '/oem', permissions: new Set(['oem:company_manage', 'oem:account_manage']), userId: 1, queryScope: ['test'] }}>
      <MemoryRouter><CompaniesPage /></MemoryRouter>
    </OemProvider>,
  )
}

afterEach(() => act(() => { useAuth.setState({ permissions: [] }) }))

describe('厂商详情页签', () => {
  it('有联络表和账号两块权限时用页签，联络表默认显示，可切到账号与联络人', async () => {
    const user = userEvent.setup()
    renderPage(['outsource:contact_view'])

    const sheetTab = await screen.findByRole('tab', { name: '对接联络表' })
    expect(sheetTab).toHaveAttribute('aria-selected', 'true')
    expect(screen.getByRole('region', { name: '对接联络表' })).toBeVisible()
    expect(screen.getByText('联络表内容（页签内）')).toBeVisible()
    expect(screen.queryByRole('region', { name: '账号与联络人' })).toBeNull()

    await user.click(screen.getByRole('tab', { name: '账号与联络人' }))
    expect(await screen.findByRole('region', { name: '账号与联络人' })).toBeVisible()
    expect(screen.queryByRole('region', { name: '对接联络表' })).toBeNull()
  })

  it.each([[], ['outsource:view'], ['outsource:contact_manage']].map(permissions => ({ permissions })))('没有联络表查看权限时不出页签 $permissions', async ({ permissions }) => {
    renderPage(permissions)
    expect(await screen.findByRole('region', { name: '账号与联络人' })).toBeVisible()
    await waitFor(() => expect(screen.queryByRole('tab', { name: '对接联络表' })).toBeNull())
    expect(within(screen.getByRole('region', { name: '厂商信息' })).getByRole('heading', { name: '甲厂商' })).toBeVisible()
  })
})
