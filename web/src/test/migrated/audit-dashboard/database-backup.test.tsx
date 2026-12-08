import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({ get: vi.fn(), put: vi.fn(), post: vi.fn() }))

vi.mock('../../../api/client', () => ({ default: { get: mocks.get, put: mocks.put, post: mocks.post } }))

import DatabaseBackupPanel from '../../../pages/system/components/DatabaseBackupPanel'

const settings = { enabled: false, backupTime: '02:00', backupDirectory: null, retentionCount: 14, mysqldumpPath: null }
const status = (overrides: Record<string, unknown> = {}) => ({ settings, running: false, nextRunAt: null, runs: [], ...overrides })

describe('DatabaseBackupPanel', () => {
  beforeEach(() => {
    mocks.get.mockReset()
    mocks.put.mockReset()
    mocks.post.mockReset()
  })

  it('saves the typed settings and only then allows an immediate backup', async () => {
    const saved = { ...settings, enabled: true, backupDirectory: 'D:\\YfBackup\\db' }
    mocks.get.mockResolvedValue({ data: status() })
    mocks.put.mockResolvedValue({ data: status({ settings: saved }) })
    mocks.post.mockResolvedValue({ data: {} })
    const user = userEvent.setup()
    render(<DatabaseBackupPanel />)

    const runNow = await screen.findByRole('button', { name: '立即备份' })
    expect(runNow).toBeDisabled()
    await user.click(screen.getByRole('switch', { name: '每日定时备份' }))
    fireEvent.change(screen.getByLabelText('备份目录'), { target: { value: ' D:\\YfBackup\\db ' } })
    await user.click(screen.getByRole('button', { name: '保存' }))

    await waitFor(() => expect(mocks.put).toHaveBeenCalledWith('/admin/database-backup/settings', {
      enabled: true, backupTime: '02:00', backupDirectory: 'D:\\YfBackup\\db', retentionCount: 14, mysqldumpPath: null,
    }))
    await waitFor(() => expect(screen.getByRole('button', { name: '立即备份' })).toBeEnabled())
    await user.click(screen.getByRole('button', { name: '立即备份' }))
    await waitFor(() => expect(mocks.post).toHaveBeenCalledWith('/admin/database-backup/run'))
  })

  it('shows the latest failure and the recent runs', async () => {
    mocks.get.mockResolvedValue({
      data: status({
        runs: [{
          id: 2, trigger: 'SCHEDULED', status: 'FAILED', startedAt: '2026-12-09T18:00:00Z', finishedAt: '2026-12-09T18:00:05Z',
          fileName: null, sizeBytes: null, sha256: null, error: '磁盘已满', fileRemoved: false,
        }, {
          id: 1, trigger: 'MANUAL', status: 'SUCCESS', startedAt: '2026-12-08T18:00:00Z', finishedAt: '2026-12-08T18:00:09Z',
          fileName: 'yf-backup-20261209-020000-yf.sql.gz', sizeBytes: 2048, sha256: 'a'.repeat(64), error: null, fileRemoved: false,
        }],
      }),
    })
    render(<DatabaseBackupPanel />)

    expect(await screen.findByText('最近一次备份失败：磁盘已满')).toBeInTheDocument()
    expect(screen.getByText('yf-backup-20261209-020000-yf.sql.gz')).toBeInTheDocument()
    expect(screen.getByText('成功')).toBeInTheDocument()
  })
})
