import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Button, Input, InputNumber, Message, Space, Spin, Switch, Tag, TimePicker, Typography } from '@arco-design/web-react'
import ResizableTable from '../../../components/ResizableTable'
import http, { type QuietRequestConfig } from '../../../api/client'
import type { ApiResponses } from '../../../api/types'
import { fmtSize, fmtTime } from '../../../api/types'
import LoadError from '../../../components/LoadError'
import { useAuth } from '../../../store/auth'

type BackupStatus = ApiResponses['GET /admin/database-backup']
type BackupRun = BackupStatus['runs'][number]
type Draft = BackupStatus['settings']

const POLL_MS = 3000

const STATUS_TAG: Record<string, { color: string; text: string }> = {
  RUNNING: { color: 'arcoblue', text: '备份中' },
  SUCCESS: { color: 'green', text: '成功' },
  FAILED: { color: 'red', text: '失败' },
}

const sameDraft = (a: Draft, b: Draft) =>
  a.enabled === b.enabled && a.backupTime === b.backupTime && (a.backupDirectory ?? '') === (b.backupDirectory ?? '')
  && a.retentionCount === b.retentionCount && (a.mysqldumpPath ?? '') === (b.mysqldumpPath ?? '')

/** 系统参数 → 数据库备份：每日定时 mysqldump、保留份数与最近备份记录。 */
export default function DatabaseBackupPanel() {
  const canManage = useAuth((state) => state.hasPerm('backup:view') && state.hasPerm('backup:manage'))
  const canRun = useAuth((state) => state.hasPerm('backup:view') && state.hasPerm('backup:run'))
  const [status, setStatus] = useState<BackupStatus | null>(null)
  const [draft, setDraft] = useState<Draft | null>(null)
  const [loadError, setLoadError] = useState(false)
  const [saving, setSaving] = useState(false)
  const [starting, setStarting] = useState(false)
  const active = useRef(true)
  const draftRef = useRef<Draft | null>(null)
  draftRef.current = draft

  const load = useCallback(async (quiet: boolean) => {
    try {
      const next = (await http.get<ApiResponses['GET /admin/database-backup']>('/admin/database-backup',
        { quietNetworkError: quiet } as QuietRequestConfig)).data
      if (!active.current) return
      setStatus(next)
      // 未编辑时才跟随服务器；正在编辑的草稿不被轮询覆盖。
      setDraft((current) => (current === null || (status && sameDraft(current, status.settings)) ? next.settings : current))
      setLoadError(false)
    } catch {
      if (active.current && !quiet) setLoadError(true)
    }
  }, [status])

  useEffect(() => {
    active.current = true
    void load(false)
    return () => { active.current = false }
    // 只在挂载时加载；轮询另有定时器。
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  const running = status?.running ?? false
  useEffect(() => {
    if (!running) return
    const timer = window.setInterval(() => { void load(true) }, POLL_MS)
    return () => window.clearInterval(timer)
  }, [load, running])

  if (loadError) return <LoadError onRetry={() => { void load(false) }} />
  if (!status || !draft) return <Spin loading style={{ display: 'flex', alignItems: 'center', justifyContent: 'center', width: '100%', minHeight: 120 }} />

  const dirty = !sameDraft(draft, status.settings)
  const patch = (change: Partial<Draft>) => setDraft({ ...draft, ...change })

  const save = async () => {
    if (!canManage || saving) return
    setSaving(true)
    try {
      const next = (await http.put<ApiResponses['PUT /admin/database-backup/settings']>('/admin/database-backup/settings', {
        enabled: draft.enabled,
        backupTime: draft.backupTime,
        backupDirectory: draft.backupDirectory?.trim() || null,
        retentionCount: draft.retentionCount,
        mysqldumpPath: draft.mysqldumpPath?.trim() || null,
      })).data
      setStatus(next)
      setDraft(next.settings)
      Message.success('备份设置已保存')
    } catch { /* 拦截器已提示，保留输入以便修改后重试。 */ }
    finally { setSaving(false) }
  }

  const runNow = async () => {
    if (!canRun || starting) return
    setStarting(true)
    try {
      await http.post<ApiResponses['POST /admin/database-backup/run']>('/admin/database-backup/run')
      Message.success('已开始备份')
      await load(true)
    } catch { /* 拦截器已提示。 */ }
    finally { setStarting(false) }
  }

  const failedLatest = status.runs[0]?.status === 'FAILED' ? status.runs[0] : null
  const columns = [
    { title: '开始时间', dataIndex: 'startedAt', width: 170, render: (value: string) => fmtTime(value) },
    { title: '方式', dataIndex: 'trigger', width: 80, render: (value: string) => (value === 'SCHEDULED' ? '定时' : '手动') },
    {
      title: '结果', dataIndex: 'status', width: 90,
      render: (value: string) => <Tag color={STATUS_TAG[value]?.color}>{STATUS_TAG[value]?.text ?? value}</Tag>,
    },
    {
      title: '文件', key: 'fileName', width: 300, align: 'left' as const,
      render: (_: unknown, row: BackupRun) => (row.fileName
        ? <Typography.Text style={{ wordBreak: 'break-all' }}>{row.fileName}{row.fileRemoved ? '（已按保留份数清理）' : ''}</Typography.Text>
        : (row.error ? <Typography.Text type="error" style={{ whiteSpace: 'normal', wordBreak: 'break-all' }}>{row.error}</Typography.Text> : '-')),
    },
    { title: '大小', dataIndex: 'sizeBytes', width: 90, render: (value: number | null) => (value == null ? '-' : fmtSize(value)) },
    {
      title: 'SHA-256', dataIndex: 'sha256', width: 200,
      // 复制图标不换行，避免个别行被撑高。
      render: (value: string | null) => (value ? <Typography.Text style={{ whiteSpace: 'nowrap' }} copyable={{ text: value }}>{value.slice(0, 12)}…</Typography.Text> : '-'),
    },
    { title: '完成时间', dataIndex: 'finishedAt', width: 170, render: (value: string | null) => fmtTime(value) },
  ]

  return (
    <div className="system-database-backup">
      {failedLatest && <Alert type="error" style={{ marginBottom: 12 }} content={`最近一次备份失败：${failedLatest.error ?? '未知错误'}`} />}
      <Space direction="vertical" size={12} style={{ width: '100%', maxWidth: 640, marginBottom: 16 }}>
        <Space size={12}>
          <Typography.Text style={{ width: 110, display: 'inline-block' }}>每日定时备份</Typography.Text>
          <Switch aria-label="每日定时备份" checkedText="开启" uncheckedText="关闭" checked={draft.enabled} disabled={!canManage || saving}
            onChange={(enabled) => patch({ enabled })} />
          {draft.enabled && status.nextRunAt && !dirty && <Typography.Text type="secondary">下次：{fmtTime(status.nextRunAt)}</Typography.Text>}
        </Space>
        <Space size={12}>
          <Typography.Text style={{ width: 110, display: 'inline-block' }}>备份时间</Typography.Text>
          <TimePicker aria-label="备份时间" format="HH:mm" allowClear={false} value={draft.backupTime} disabled={!canManage || saving}
            onChange={(value) => { if (value) patch({ backupTime: value }) }} style={{ width: 120 }} />
        </Space>
        <Space size={12} style={{ width: '100%' }}>
          <Typography.Text style={{ width: 110, display: 'inline-block' }}>备份目录</Typography.Text>
          <Input aria-label="备份目录" placeholder="例如 D:\YfBackup\db" value={draft.backupDirectory ?? ''} disabled={!canManage || saving}
            onChange={(value) => patch({ backupDirectory: value })} style={{ width: 420 }} />
        </Space>
        <Space size={12}>
          <Typography.Text style={{ width: 110, display: 'inline-block' }}>保留份数</Typography.Text>
          <InputNumber aria-label="保留份数" min={1} max={365} precision={0} value={draft.retentionCount} disabled={!canManage || saving}
            onChange={(value) => patch({ retentionCount: typeof value === 'number' ? value : draft.retentionCount })} style={{ width: 120 }} />
        </Space>
        <Space size={12} style={{ width: '100%' }}>
          <Typography.Text style={{ width: 110, display: 'inline-block' }}>mysqldump 路径</Typography.Text>
          <Input aria-label="mysqldump 路径" placeholder="留空使用系统 PATH 中的 mysqldump" value={draft.mysqldumpPath ?? ''} disabled={!canManage || saving}
            onChange={(value) => patch({ mysqldumpPath: value })} style={{ width: 420 }} />
        </Space>
        <Space size={12}>
          {canManage && <Button type="primary" loading={saving} disabled={!dirty} onClick={save}>保存</Button>}
          {canManage && <Button disabled={!dirty || saving} onClick={() => setDraft(status.settings)}>还原</Button>}
          {canRun && <Button loading={starting || running} disabled={dirty || saving || !status.settings.backupDirectory} onClick={runNow}>立即备份</Button>}
        </Space>
      </Space>
      <ResizableTable tableId="database-backup-runs" growKey="fileName" rowKey="id" data={status.runs} columns={columns} pagination={false} />
    </div>
  )
}
