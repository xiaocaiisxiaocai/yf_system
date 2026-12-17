import axios from 'axios'
import { QueryClientProvider } from '@tanstack/react-query'
import { fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createAppQueryClient } from '../api/queryClient'
import AnnouncementCenter from '../announcements/AnnouncementCenter'
import { managementApi } from '../announcements/managementApi'
import { OemProvider } from '../oem/OemContext'
import { OemApi } from '../oem/api/OemApi'
import type { Realm } from '../oem/api/types'
import { useAuth } from '../store/auth'

const draft = { id: 31, title: '待发布的草稿', departmentName: '研发部', publisherName: '', status: 'DRAFT', publishedAt: null,
  pinnedAt: null, canEdit: true, canPin: false, canWithdraw: false, canReadDetails: false }

function Where() {
  const { pathname, search } = useLocation()
  return <output aria-label="地址">{pathname}{search}</output>
}

function mount(realm: Realm, entry = '/announcements') {
  const http = axios.create()
  vi.spyOn(http, 'get').mockResolvedValue({ data: { list: [], total: 0, page: 1, pageSize: 100, unreadCount: 0 } })
  const list = vi.spyOn(managementApi, 'list').mockResolvedValue({ list: [draft], total: 1, page: 1, pageSize: 100 } as never)
  const value = { api: new OemApi(http), base: '', realm, permissions: new Set<string>(), userId: 1, queryScope: [realm, 1] }
  render(<QueryClientProvider client={createAppQueryClient()}><OemProvider value={value}>
    <MemoryRouter initialEntries={[entry]}>
      <Routes><Route path="/announcements" element={<AnnouncementCenter />} /></Routes>
      <Where />
    </MemoryRouter>
  </OemProvider></QueryClientProvider>)
  return { list, get: http.get }
}

afterEach(() => vi.restoreAllMocks())

describe('公告中心合并公告管理', () => {
  it('有管理权限的内部账号可在公告中心切到管理视图并新建公告', async () => {
    useAuth.setState({ permissions: ['announcement:view', 'announcement:publish'] })
    const { list } = mount('internal')
    expect(await screen.findByText('暂无公告')).toBeVisible()
    expect(list).not.toHaveBeenCalled()
    fireEvent.click(screen.getByRole('radio', { name: '管理' }))
    expect(await screen.findByText('待发布的草稿')).toBeVisible()
    expect(screen.getByRole('heading', { name: '公告中心' })).toBeVisible()
    expect(screen.getByRole('button', { name: '新建公告' })).toBeVisible()
    expect(screen.getByLabelText('地址')).toHaveTextContent('/announcements?view=manage')
    fireEvent.click(screen.getByRole('radio', { name: '公告' }))
    expect(await screen.findByText('暂无公告')).toBeVisible()
  })

  it('有发布权限的内部账号在公告视图直接看到发布入口，空状态里也有', async () => {
    useAuth.setState({ permissions: ['announcement:view', 'announcement:publish'] })
    vi.spyOn(managementApi, 'options').mockResolvedValue({ departmentId: 4, departmentName: '研发部', departments: [], companies: [] } as never)
    mount('internal')
    expect(await screen.findByText('暂无公告')).toBeVisible()
    expect(screen.getByRole('button', { name: '发布第一条公告' })).toBeVisible()
    fireEvent.click(screen.getByRole('button', { name: '发布公告' }))
    expect(await screen.findByText('新建公告')).toBeVisible()
  })

  it('只有读者权限的账号看不到发布入口', async () => {
    useAuth.setState({ permissions: ['announcement:view'] })
    mount('internal')
    expect(await screen.findByText('暂无公告')).toBeVisible()
    expect(screen.queryByRole('button', { name: '发布公告' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '发布第一条公告' })).not.toBeInTheDocument()
  })

  it.each([[], ['outsource:view'], ['announcement:external']].map(permissions => ({ permissions })))('无阅读和管理权限时不发起任何公告请求 $permissions', ({ permissions }) => {
    useAuth.setState({ permissions })
    const { get, list } = mount('internal', '/announcements?view=manage')
    expect(screen.getByText('无公告访问权限')).toBeVisible()
    expect(get).not.toHaveBeenCalled()
    expect(list).not.toHaveBeenCalled()
  })

  it.each(['announcement:publish', 'announcement:reads', 'announcement:delete'])('仅持有 %s 时可直接进入管理视图', async (permission) => {
    useAuth.setState({ permissions: [permission] })
    const { get } = mount('internal')
    expect(await screen.findByText('待发布的草稿')).toBeVisible()
    expect(get).not.toHaveBeenCalled()
    expect(screen.queryByRole('radio', { name: '公告' })).toBeNull()
  })

  it.each([
    ['internal', ['announcement:view']],
    ['oem', ['announcement:publish']],
  ] as const)('%s 账号没有管理入口，地址带 view=manage 也只看到读者视图', async (realm, grants) => {
    useAuth.setState({ permissions: [...grants] })
    const { list } = mount(realm as Realm, '/announcements?view=manage')
    expect(await screen.findByText('暂无公告')).toBeVisible()
    expect(screen.queryByRole('radio', { name: '管理' })).not.toBeInTheDocument()
    expect(list).not.toHaveBeenCalled()
  })
})
