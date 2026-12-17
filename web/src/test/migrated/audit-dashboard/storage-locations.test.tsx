import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }))

vi.mock('../../../api/client', () => ({ default: { get: mocks.get, post: mocks.post } }))

import StorageLocationsPanel from '../../../pages/system/components/StorageLocationsPanel'
import { useAuth } from '../../../store/auth'

function location(overrides: Record<string, unknown>) {
  return {
    kind: 'COLLAB', label: '协作文件存储', path: 'D:\\YfData\\storage', previousPath: null, pendingPath: null,
    status: 'IDLE', phase: null, totalFiles: 0, totalBytes: 0, copiedFiles: 0, copiedBytes: 0, deletedFiles: 0,
    skippedFiles: 0, lastError: null, startedAt: null, completedAt: null, freeBytes: 1024 * 1024 * 1024,
    ...overrides,
  }
}

const idle = [
  location({}),
  location({ kind: 'OEM', label: 'ODM/OEMA 文件存储', path: '', freeBytes: null }),
  location({ kind: 'LOG', label: '日志目录', path: 'D:\\YfData\\logs' }),
]

describe('StorageLocationsPanel', () => {
  beforeEach(() => {
    useAuth.setState({ permissions: ['storage:view', 'storage:manage'] })
    mocks.get.mockReset()
    mocks.post.mockReset()
  })

  it('存储只读账号能看路径，但没有迁移、取消和重试操作', async () => {
    useAuth.setState({ permissions: ['storage:view'] })
    mocks.get.mockResolvedValue({ data: { items: idle } })
    render(<StorageLocationsPanel />)
    expect(await screen.findByText('协作文件存储')).toBeVisible()
    expect(screen.queryByRole('button', { name: /更换路径|设置路径|重试|取消迁移/ })).toBeNull()
    expect(mocks.post).not.toHaveBeenCalled()
  })

  it('starts a migration with the typed path and shows its progress', async () => {
    const migrating = [
      location({
        path: 'E:\\YfData\\storage', previousPath: 'D:\\YfData\\storage', status: 'MIGRATING', phase: 'COPYING',
        totalFiles: 10, totalBytes: 1000, copiedFiles: 4, copiedBytes: 400,
      }),
      idle[1], idle[2],
    ]
    mocks.get.mockResolvedValueOnce({ data: { items: idle } }).mockResolvedValue({ data: { items: migrating } })
    mocks.post.mockResolvedValue({ data: migrating[0] })
    const user = userEvent.setup()
    render(<StorageLocationsPanel />)

    const row = (await screen.findByText('协作文件存储')).closest('tr')!
    expect(within(row).getByText('正常')).toBeInTheDocument()
    expect(within(screen.getByText('ODM/OEMA 文件存储').closest('tr')!).getByText('未配置')).toBeInTheDocument()
    await user.click(within(row).getByRole('button', { name: '更换路径' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByRole('button', { name: '开始迁移' })).toBeDisabled()
    fireEvent.change(within(dialog).getByLabelText('新目录路径'), { target: { value: ' E:\\YfData\\storage ' } })
    await user.click(within(dialog).getByRole('button', { name: '开始迁移' }))

    await waitFor(() => expect(mocks.post).toHaveBeenCalledWith(
      '/admin/storage-locations/COLLAB/migrate', { path: 'E:\\YfData\\storage' }))
    const updated = (await screen.findByText('复制校验中')).closest('tr')!
    expect(within(updated).getByText('原目录：D:\\YfData\\storage')).toBeInTheDocument()
    expect(within(updated).getByText(/4\/10 个文件/)).toBeInTheDocument()
    expect(within(updated).getByRole('button', { name: '取消迁移' })).toBeInTheDocument()
    // Another location cannot start while one migrates.
    expect(within(screen.getByText('日志目录').closest('tr')!).getByRole('button', { name: '更换路径' })).toBeDisabled()
  })

  it('offers a retry for a failed migration and shows the failure reason', async () => {
    mocks.get.mockResolvedValue({
      data: {
        items: [
          location({ previousPath: 'C:\\old', status: 'FAILED', phase: 'COPYING', lastError: '目标磁盘空间不足' }),
          idle[1], idle[2],
        ],
      },
    })
    mocks.post.mockResolvedValue({ data: {} })
    const user = userEvent.setup()
    render(<StorageLocationsPanel />)

    expect(await screen.findByText('协作文件存储：目标磁盘空间不足')).toBeInTheDocument()
    const failed = screen.getByText('协作文件存储').closest('tr')!
    expect(within(screen.getByText('日志目录').closest('tr')!).getByRole('button', { name: '重试' })).toBeDisabled()
    await user.click(within(failed).getByRole('button', { name: '重试' }))
    await waitFor(() => expect(mocks.post).toHaveBeenCalledWith('/admin/storage-locations/COLLAB/retry'))
  })

  it('keeps the OEM storage key stable while showing the ODM/OEMA label', async () => {
    mocks.get.mockResolvedValue({ data: { items: idle } })
    mocks.post.mockResolvedValue({ data: idle[1] })
    const user = userEvent.setup()
    render(<StorageLocationsPanel />)

    const row = (await screen.findByText('ODM/OEMA 文件存储')).closest('tr')!
    await user.click(within(row).getByRole('button', { name: '设置路径' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('首次设置 ODM/OEMA 文件存储需重启站点后生效。')).toBeVisible()
    fireEvent.change(within(dialog).getByLabelText('新目录路径'), { target: { value: 'D:\\YfData\\oem' } })
    await user.click(within(dialog).getByRole('button', { name: '保存' }))

    await waitFor(() => expect(mocks.post).toHaveBeenCalledWith(
      '/admin/storage-locations/OEM/migrate', { path: 'D:\\YfData\\oem' }))
  })

  it('spins only the clicked retry or cancel button while disabling the sibling action', async () => {
    let resolvePost!: (value: { data: Record<string, unknown> }) => void
    mocks.get.mockResolvedValue({
      data: {
        items: [
          location({ previousPath: 'C:\\old', status: 'FAILED', phase: 'COPYING', lastError: '目标磁盘空间不足' }),
          idle[1], idle[2],
        ],
      },
    })
    mocks.post.mockImplementation(() => new Promise<{ data: Record<string, unknown> }>((resolve) => {
      resolvePost = resolve
    }))
    const user = userEvent.setup()
    render(<StorageLocationsPanel />)

    const failedRow = (await screen.findByText('协作文件存储')).closest('tr')!
    const getRetryBtn = () => within(failedRow).getByRole('button', { name: '重试' })
    const getCancelBtn = () => within(failedRow).getByRole('button', { name: '取消迁移' })

    await user.click(getRetryBtn())
    await waitFor(() => expect(getRetryBtn()).toHaveClass('arco-btn-loading'))
    expect(getCancelBtn()).not.toHaveClass('arco-btn-loading')
    expect(getCancelBtn()).toBeDisabled()

    resolvePost({ data: {} })
    await waitFor(() => expect(getRetryBtn()).not.toHaveClass('arco-btn-loading'))
    expect(getCancelBtn()).toBeEnabled()

    await user.click(getCancelBtn())
    const popup = await screen.findByRole('tooltip')
    fireEvent.click(within(popup).getByRole('button', { name: '确定' }))
    await waitFor(() => expect(getCancelBtn()).toHaveClass('arco-btn-loading'))
    expect(getRetryBtn()).not.toHaveClass('arco-btn-loading')
    expect(getRetryBtn()).toBeDisabled()

    resolvePost({ data: {} })
    await waitFor(() => expect(getCancelBtn()).not.toHaveClass('arco-btn-loading'))
  })
})
