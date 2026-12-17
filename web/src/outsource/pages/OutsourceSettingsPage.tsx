import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useUrlTab } from '../../hooks/useUrlTab'
import {
  Button, Card, Checkbox, Empty, Message, Popconfirm, Select, Space, Spin, Switch, Tabs, TimePicker, Tooltip,
} from '@arco-design/web-react'
import type { TableColumnProps } from '@arco-design/web-react'
import { IconPlus, IconSync } from '@arco-design/web-react/icon'
import http from '../../api/client'
import type { OutsourceDefaultCcEntry, OutsourceDefaultCcRequest } from '../../api/generated/api-types'
import { useAuth } from '../../store/auth'
import { OUTSOURCE_PERMISSIONS } from '../outsourceNavigation'
import useOutsourceSaving from '../useOutsourceSaving'
import { SyncDetails } from '../components/SyncDetails'
import { notifySyncResult, readSyncStatus, useSyncPolling } from '../syncStatus'
import type { ApiResponses } from '../../api/types'
import { actionSlots } from '../../components/ActionSlots'
import DangerPopconfirm from '../../components/DangerPopconfirm'
import { reportRequestError } from '../../api/requestError'
import LoadError from '../../components/LoadError'
import MesMirrorPanel from './MesMirrorPanel'
import OutsourceCustomersTab from './OutsourceCustomersTab'
import OutsourceFieldsTab from './OutsourceFieldsTab'
import OutsourceVendorEmailsTab from './OutsourceVendorEmailsTab'
import './OutsourceSettingsPage.css'
import ResizableTable from '../../components/ResizableTable'
import StatusTag from '../../components/StatusTag'

type Vendor = ApiResponses['GET /outsource/settings/vendors'][number]
type CcUser = ApiResponses['GET /outsource/settings/default-cc'][number]
type CcUserOption = ApiResponses['GET /outsource/settings/cc-user-options'][number]
type SyncStatus = ApiResponses['GET /outsource/sync-status']
const TAB_KEYS = ['customers', 'cc', 'emails', 'sync', 'fields'] as const
type TabKey = (typeof TAB_KEYS)[number]
const TAB_TITLES: Record<TabKey, string> = { customers: '客户简称', cc: '默认抄送', emails: '外协邮箱', sync: 'IPMS 同步', fields: '栏位设定' }

const DEFAULT_CC_MODULES = [
  { label: '外发邮件', value: 'OUTSOURCE_NOTICE' },
  { label: '转迅得电控', value: 'ELECTRICAL_HANDOFF' },
]

/** Purchasing-maintained reference data of the outsourcing list (外协清单契约 → 设定维护). */
export default function OutsourceSettingsPage() {
  // Each tab has its own permission; the route guard only requires one of them.
  const permissions = useAuth((state) => state.permissions)
  const allowed = useMemo(() => TAB_KEYS.filter((key) => (key !== 'cc' && key !== 'emails' || permissions.includes(OUTSOURCE_PERMISSIONS.recipientSettings)) && permissions.includes(key === 'sync' ? OUTSOURCE_PERMISSIONS.ipmsSettings
    : key === 'fields' ? OUTSOURCE_PERMISSIONS.fieldSettings : OUTSOURCE_PERMISSIONS.settings)), [permissions])
  const visible = allowed.length > 0 ? allowed : TAB_KEYS
  const [tab, setTab] = useUrlTab(visible)
  const usesVendorData = allowed.includes('cc') || allowed.includes('emails')
  const [vendors, setVendors] = useState<Vendor[]>([])
  const [cc, setCc] = useState<CcUser[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(false)
  const sequence = useRef(0)

  const load = useCallback(async () => {
    const seq = ++sequence.current
    setLoading(true); setError(false)
    try {
      const [vendorResponse, ccResponse] = await Promise.all([
        http.get<ApiResponses['GET /outsource/settings/vendors']>('/outsource/settings/vendors'),
        http.get<ApiResponses['GET /outsource/settings/default-cc']>('/outsource/settings/default-cc'),
      ])
      if (seq === sequence.current) { setVendors(vendorResponse.data); setCc(ccResponse.data) }
    } catch {
      if (seq === sequence.current) setError(true)
    } finally {
      if (seq === sequence.current) setLoading(false)
    }
  }, [])

  useEffect(() => {
    if (!usesVendorData) return
    let active = true
    void Promise.resolve().then(() => { if (active) void load() })
    return () => { active = false; sequence.current += 1 }
  }, [load, usesVendorData])

  return <Card className="page-card page-card--table outsource-settings-page">
    <h1 className="visually-hidden">外发工令设定</h1>
    <Tabs className="outsource-settings-tabs" activeTab={tab} onChange={(value) => setTab(value as TabKey)}>
      {visible.map((key) => <Tabs.TabPane key={key} title={TAB_TITLES[key]} />)}
    </Tabs>
    {tab === 'customers' ? <OutsourceCustomersTab />
      : tab === 'sync' ? <SyncTab key={String(permissions.includes(OUTSOURCE_PERMISSIONS.syncView))} />
      : tab === 'fields' ? <OutsourceFieldsTab />
      : error ? <LoadError message="设定加载失败" onRetry={load} />
      : tab === 'cc' ? <DefaultCcTab cc={cc} loading={loading} onChange={setCc} />
      : <OutsourceVendorEmailsTab vendors={vendors} />}
  </Card>
}

function DefaultCcTab({ cc, loading, onChange }: { cc: CcUser[]; loading: boolean; onChange: (rows: CcUser[]) => void }) {
  const [options, setOptions] = useState<CcUserOption[]>([])
  const [picked, setPicked] = useState<number>()
  const [pickedModules, setPickedModules] = useState(['OUTSOURCE_NOTICE'])
  const { saving, run } = useOutsourceSaving()
  const busy = loading || saving
  const [optionsLoading, setOptionsLoading] = useState(false)
  const optionsLoaded = useRef(false)

  // 一次取回全部启用的内部账号，在本地搜索：不截断，未填邮箱的人显示为不可选。
  const loadOptions = async () => {
    if (optionsLoaded.current) return
    optionsLoaded.current = true
    setOptionsLoading(true)
    try {
      const response = await http.get<ApiResponses['GET /outsource/settings/cc-user-options']>('/outsource/settings/cc-user-options')
      setOptions(response.data)
    } catch { optionsLoaded.current = false /* 统一请求层提示 */ } finally { setOptionsLoading(false) }
  }
  const entries = cc.map(({ userId, modules }): OutsourceDefaultCcEntry => ({ userId, modules }))
  const replace = (next: OutsourceDefaultCcEntry[], message: string, onSaved?: () => void) => run(async () => {
    const response = await http.put<ApiResponses['PUT /outsource/settings/default-cc']>('/outsource/settings/default-cc',
      { entries: next } satisfies OutsourceDefaultCcRequest)
    onChange(response.data); Message.success(message)
    onSaved?.()
  })
  const add = () => {
    if (busy || picked === undefined || pickedModules.length === 0) return
    void replace([...entries, { userId: picked, modules: pickedModules }], '已加入默认抄送', () => {
      setPicked(undefined); setPickedModules(['OUTSOURCE_NOTICE'])
    })
  }

  const columns: TableColumnProps<CcUser>[] = [
    { title: '姓名', dataIndex: 'realName', width: 140, ellipsis: true },
    { title: '账号', dataIndex: 'employeeNo', width: 140, ellipsis: true },
    { title: '邮箱', dataIndex: 'email', width: 260, align: 'left', ellipsis: true },
    {
      title: '适用模块', width: 240, align: 'left',
      render: (_, row) => <div role="group" aria-label={`${row.realName}的适用模块`}>
        <Space>
          {DEFAULT_CC_MODULES.map(({ label, value }) => {
            const checked = row.modules.includes(value)
            return <Checkbox key={value} checked={checked}
              disabled={busy || (checked && row.modules.length === 1)}
              onChange={(enabled) => {
                const modules = enabled ? [...row.modules, value] : row.modules.filter((module) => module !== value)
                if (modules.length === 0) return
                void replace(entries.map((entry) => entry.userId === row.userId ? { ...entry, modules } : entry), '已保存适用模块')
              }}>{label}</Checkbox>
          })}
        </Space>
      </div>,
    },
    { title: '状态', width: 90, align: 'center' as const, render: (_: unknown, row: CcUser) => <StatusTag status={row.status} /> },
    {
      title: '操作', width: 100, align: 'center' as const, render: (_: unknown, row: CcUser) => actionSlots([
        <DangerPopconfirm key="remove" title={`将“${row.realName}”移出默认抄送？`} disabled={busy}
          onOk={() => replace(entries.filter((item) => item.userId !== row.userId), '已移出默认抄送')}>
          <Button type="text" size="mini" status="danger" disabled={busy}>移除</Button>
        </DangerPopconfirm>,
      ], 'single'),
    },
  ]

  return <>
    <div className="page-toolbar responsive-toolbar outsource-settings-toolbar">
      <Space wrap>
        <Select aria-label="选择抄送人员" placeholder="搜索姓名、账号或邮箱" showSearch allowClear style={{ width: 360 }}
          loading={optionsLoading} disabled={busy} value={picked} onChange={setPicked} onFocus={() => void loadOptions()}
          filterOption={(input, option) => String((option as { props?: { children?: unknown } }).props?.children ?? '')
            .toLowerCase().includes(input.trim().toLowerCase())}
          options={options.filter((option) => !cc.some((row) => row.userId === option.userId))
            .map((option) => ({
              label: `${option.realName} · ${option.employeeNo} · ${option.email || '未填写邮箱'}`,
              value: option.userId, disabled: !option.email,
            }))} />
        <div role="group" aria-label="新增人员的适用模块">
          <Checkbox.Group options={DEFAULT_CC_MODULES} value={pickedModules} disabled={busy} onChange={setPickedModules} />
        </div>
        <Button type="primary" icon={<IconPlus />} disabled={busy || picked === undefined || pickedModules.length === 0} onClick={add}>加入</Button>
      </Space>
    </div>
    <ResizableTable<CcUser> tableId="outsource-default-cc" className="page-table" rowKey="userId" loading={loading} data={cc} pagination={false}
      noDataElement={loading ? <span /> : <Empty description="暂无默认抄送人员" />} scroll={{ x: 970, y: 'var(--page-table-scroll-y)' }}
      columns={columns} />
  </>
}

export function SyncDetailsPage() {
  return <Card className="page-card"><h1>IPMS 同步明细</h1><SyncTab readOnly /></Card>
}

function SyncTab({ readOnly = false }: { readOnly?: boolean }) {
  const details = useAuth(state => state.permissions.includes(OUTSOURCE_PERMISSIONS.syncView))
  const [status, setStatus] = useState<SyncStatus | null>(null)
  const [time, setTime] = useState<string>()
  const [error, setError] = useState(false)
  const { saving, run } = useOutsourceSaving()
  const canSync = useAuth((state) => state.permissions.includes(OUTSOURCE_PERMISSIONS.sync)
    && state.permissions.includes(OUTSOURCE_PERMISSIONS.syncAll)) && !status?.vendorRestricted
  const { saving: syncing, run: runSync } = useOutsourceSaving()
  const mounted = useRef(true)
  const refreshSeq = useRef(0)

  useEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])

  const refreshStatus = useCallback(async () => {
    const seq = ++refreshSeq.current
    const response = await readSyncStatus(details, true)
    if (mounted.current && seq === refreshSeq.current) setStatus(response.data)
  }, [details])

  const load = useCallback(async () => {
    setError(false)
    try {
      const response = await readSyncStatus(details)
      if (!mounted.current) return
      setStatus(response.data); setTime(response.data.syncTime)
    } catch { if (mounted.current) setError(true) }
  }, [details])
  useEffect(() => {
    let active = true
    void Promise.resolve().then(() => { if (active) void load() })
    return () => { active = false }
  }, [load])

  useSyncPolling(status, refreshStatus, details)

  const setSchedule = (enabled: boolean) => run(async () => {
    const response = await http.put<ApiResponses['PUT /outsource/settings/sync-schedule']>('/outsource/settings/sync-schedule', { enabled })
    if (!mounted.current) return
    setStatus(response.data); Message.success(enabled ? '定时同步已开启' : '定时同步已停止')
  })

  // 选定时间即保存，和旁边的定时开关一样立即生效，不再另有「保存」按钮。
  const save = (next: string) => run(async () => {
    const response = await http.put<ApiResponses['PUT /outsource/settings/sync-time']>('/outsource/settings/sync-time', { syncTime: next })
    if (!mounted.current) return
    setStatus(response.data); setTime(response.data.syncTime); Message.success('同步时间已保存')
  })

  const syncNow = (retryRunId?: string) => runSync(async () => {
    if (!canSync || !status?.ipmsConfigured || status.running) return
    try {
      const response = await http.post<ApiResponses['POST /outsource/items/sync']>('/outsource/items/sync',
        retryRunId ? { itemIds: null, retryRunId } : { itemIds: null })
      if (!mounted.current) return
      refreshSeq.current += 1
      setStatus(response.data)
      notifySyncResult(response.data, details)
    } catch (error) {
      if (!mounted.current) return
      reportRequestError(error, details ? '同步失败，请查看同步明细' : '同步请求失败')
      // A rejected manual sync may have already persisted a partial result.
      try { await refreshStatus() } catch { if (mounted.current) setError(true) }
    }
  })

  if (error) return <LoadError message="同步状态加载失败" onRetry={load} />
  if (!status) return <Spin style={{ display: 'block', padding: '48px 0' }} />
  if (readOnly) return details ? <SyncDetails status={status} submitting={false} /> : null
  return <div className="outsource-sync-tab">
    <MesMirrorPanel />
    <section className="outsource-sync-section">
    <h2 className="outsource-sync-section__title">更新外发工令</h2>
    {status.vendorRestricted && <p>当前账号限指定厂商。调整全局计划或同步全部工令需要全部厂商范围。</p>}
    <Space wrap>
      <span>每日同步时间</span>
      <TimePicker aria-label="每日同步时间" format="HH:mm" value={time} allowClear={false} disabled={saving || status.vendorRestricted}
        onChange={(value) => { setTime(value); if (value && value !== status.syncTime) void save(value) }} style={{ width: 120 }} />
      <span>定时同步</span>
      <Switch aria-label="定时同步" checkedText="开启" uncheckedText="停止" checked={status.scheduleEnabled} disabled={saving || status.vendorRestricted}
        onChange={(value) => void setSchedule(value)} />
      {canSync && (
        <Tooltip content="IPMS 未配置，暂不可同步" disabled={Boolean(status.ipmsConfigured)}>
          <Popconfirm title="同步所有厂商的全部未出机工令？" onOk={() => syncNow()}
            disabled={syncing || status.running || !status.ipmsConfigured}>
            <Button icon={<IconSync />} loading={syncing || status.running} disabled={!status.ipmsConfigured}>同步全部</Button>
          </Popconfirm>
        </Tooltip>
      )}
    </Space>
    {details && <SyncDetails status={status} submitting={syncing} onRetry={canSync ? syncNow : undefined} />}
    </section>
  </div>
}
