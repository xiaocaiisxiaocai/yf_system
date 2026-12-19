import { SpecReadTable } from '../../../outsource/components/SpecReadDetails'
import { useCallback, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useClampPage } from '../../../hooks/useClampPage'
import { useUrlMirror } from '../../../hooks/useUrlMirror'
import { Alert, Button, Card, Form, Input, InputNumber, Message, Modal, Select, Space, Spin, Switch, Typography } from '@arco-design/web-react'
import { IconSearch } from '@arco-design/web-react/icon'
import { DEFAULT_PAGE_SIZE } from '../../../components/tablePagination'
import { SmartRangePicker } from '../../../components/SmartDatePicker'
import { fmtSize } from '../../../api/types'
import { isVersionConflict } from '../../../api/versionConflict'
import { oemRequestError } from '../../api/requestError'
import type { OemRetentionImpactResponse } from '../../../api/generated/api-types'
import type { RetentionTemplate, SettingItem } from '../../api/types'
import { useOem } from '../../OemContext'
import { HubToolbar } from '../hubSwitcher'
import { useHubDirty } from '../hubSwitcherContext'
import { useLatestRequest, useLoadEffect } from '../../useLoadEffect'
import { AuditDetailDrawer, AuditLoadError, AuditResultBar, AuditTable } from '../../../components/AuditLogParts'
import type { AuditLogRow } from '../../../pages/system/auditLogDetails'
import { OEM_ACTION_GROUPS, OEM_AUDIT_PRESENTER, toAuditLogRow } from './oemAuditDetails'
import OemMailRulesPanel from '../../components/OemMailRulesPanel'

const MODES = [
  { value: 'KEEP', label: '不自动删除' },
  { value: 'AFTER_RELEASE', label: '发布后到期删除' },
  { value: 'AFTER_FIRST_RECEIPT', label: '首次下载后删除' },
  { value: 'FIRST_RECEIPT_OR_DEADLINE', label: '首次下载后删除或发布后到期（先到为准）' },
]

/** 策略对全部传递单生效：缩短期限会让已有附件立即到期被删，保存前必须确认。 */
function confirmApplyToAll(impact: OemRetentionImpactResponse): Promise<boolean> {
  return new Promise((resolve) => {
    Modal.confirm({
      title: '保存并应用到全部传递单',
      content: <><p>预计更新 {impact.transfers} 张传递单，调整 {impact.files} 个附件的到期时间。</p>
        <p>其中 {impact.immediatelyDue} 个附件将立即到期。到期后系统会自动删除附件，无法恢复。</p></>,
      okText: '保存并应用',
      okButtonProps: { status: 'danger' },
      onOk: () => resolve(true),
      onCancel: () => resolve(false),
    })
  })
}

export function RetentionPage() {
  const { api } = useOem()
  const [current, setCurrent] = useState<RetentionTemplate | null>(null)
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const savingRef = useRef(false)
  const beginRequest = useLatestRequest()
  const [form] = Form.useForm()
  const mode = Form.useWatch('mode', form) as RetentionTemplate['mode'] | undefined
  const [dirty, setDirty] = useState(false)
  useHubDirty(dirty)

  const load = useCallback(async () => {
    const isLatest = beginRequest()
    setLoading(true)
    setError('')
    try {
      const rows = await api.retentionTemplates()
      if (!isLatest()) return
      const active = rows.filter((row) => row.status === 'ACTIVE').sort((a, b) => a.id - b.id)[0] ?? null
      setCurrent(active)
      form.resetFields()
      form.setFieldsValue(active ?? { mode: 'KEEP' })
      setDirty(false)
    } catch (cause) {
      if (isLatest()) setError(oemRequestError(cause, '删除策略加载失败，请重试'))
    } finally {
      if (isLatest()) setLoading(false)
    }
  }, [api, form, beginRequest])
  useLoadEffect(load)

  const save = async () => {
    if (savingRef.current) return
    savingRef.current = true
    setSaving(true)
    try {
      const values = await form.validate()
      const body = {
        name: current?.name ?? '统一删除策略', mode: values.mode,
        releaseTtlMinutes: ['AFTER_RELEASE', 'FIRST_RECEIPT_OR_DEADLINE'].includes(values.mode) ? values.releaseTtlMinutes : null,
        receiptGraceMinutes: ['AFTER_FIRST_RECEIPT', 'FIRST_RECEIPT_OR_DEADLINE'].includes(values.mode) ? values.receiptGraceMinutes : null,
      }
      if (values.mode !== 'KEEP' && !(await confirmApplyToAll(await api.retentionImpact(body)))) return
      const saved = current
        ? await api.updateRetention(current.id, { ...body, status: 'ACTIVE', version: current.version })
        : await api.createRetention(body)
      setCurrent(saved)
      form.setFieldsValue(saved)
      setDirty(false)
      setError('')
      Message.success('统一策略已保存，已对全部传递单生效')
    } catch (cause) {
      // Form validation already marks the invalid field; API failures must keep the user's edits.
      // 40903 只更新版本号。load() 会重置表单，不能用来刷新这次冲突。
      if (isVersionConflict(cause) && current) {
        const rows = await api.retentionTemplates().catch(() => null)
        const active = rows?.filter((row) => row.status === 'ACTIVE').sort((a, b) => a.id - b.id)[0]
        if (active && active.id === current.id) setCurrent((previous) => previous ? { ...previous, version: active.version } : previous)
      }
      const response = (cause as { response?: unknown })?.response
      if (response || cause instanceof Error) setError(oemRequestError(cause, '保存失败，请重试'))
    } finally {
      savingRef.current = false
      setSaving(false)
    }
  }

  return (
    <Card className="page-card page-card--table" title={<h1 className="visually-hidden">统一删除策略</h1>}>
      <HubToolbar />
      <Typography.Paragraph type="secondary">
        此策略对所有传递单生效（含已提交、已发布的），发送人无需选择。保存后立即按发布时间重新计算到期时间。
      </Typography.Paragraph>
      {error && <Alert type="error" content={error} action={<Button size="small" onClick={() => void load()} disabled={saving}>重新加载</Button>} style={{ marginBottom: 16 }} />}
      <Spin loading={loading} style={{ display: 'block' }}>
        <Form form={form} layout="vertical" disabled={loading || saving} style={{ maxWidth: 560 }} onValuesChange={() => setDirty(true)}>
          <Form.Item field="mode" label="删除方式" rules={[{ required: true, message: '请选择删除方式' }]}><Select options={MODES} /></Form.Item>
          {(mode === 'AFTER_RELEASE' || mode === 'FIRST_RECEIPT_OR_DEADLINE') && (
            <Form.Item field="releaseTtlMinutes" label="发布后最长保留（分钟）" rules={[{ required: true, message: '请输入发布后最长保留时间' }]}>
              <InputNumber style={{ width: '100%' }} min={1} max={5256000} precision={0} />
            </Form.Item>
          )}
          {(mode === 'AFTER_FIRST_RECEIPT' || mode === 'FIRST_RECEIPT_OR_DEADLINE') && (
            <Form.Item field="receiptGraceMinutes" label="首次下载后保留（分钟）" rules={[{ required: true, message: '请输入首次下载后保留时间' }]}>
              <InputNumber style={{ width: '100%' }} min={1} max={5256000} precision={0} />
            </Form.Item>
          )}
          {mode === 'AFTER_FIRST_RECEIPT' && <Typography.Text type="warning">注意：无人下载的文件在此策略下不会自动删除。</Typography.Text>}
          {current && <Typography.Paragraph type="secondary">当前规则：{current.summary}</Typography.Paragraph>}
          <Button type="primary" style={{ alignSelf: 'flex-start' }} loading={saving} disabled={loading || (!current && Boolean(error))} onClick={() => void save()}>保存统一策略</Button>
        </Form>
      </Spin>
    </Card>
  )
}

// 后端以字节存容量上限，界面按 MB 编辑，旁侧展示换算结果（如 GB），避免管理员数位数。
const BYTES_PER_MB = 1024 * 1024
const BYTE_SETTING_KEYS = new Set([
  'oem.upload.max_file_size',
  'oem.upload.max_transfer_size',
  'oem.upload.chunk_size',
  'oem.upload.max_storage_per_company',
])

const bytesToMb = (bytes: number) => Number((bytes / BYTES_PER_MB).toFixed(2))
const mbToBytes = (mb: number) => Math.round(mb * BYTES_PER_MB)
const formatMb = (value: number | string, { userTyping }: { userTyping: boolean }) => {
  const text = String(value)
  if (userTyping || !text.includes('.')) return text
  return text.replace(/\.?0+$/, '')
}
const isIncompleteNumericInput = (raw: string) => {
  const trimmed = raw.trim().replace(/。/g, '.')
  return trimmed === '' || trimmed === '-' || trimmed === '.'
}
const displaySettingLabel = (item: SettingItem) =>
  BYTE_SETTING_KEYS.has(item.key) ? item.label.replace(/（字节）|\(字节\)/g, '（MB）') : item.label

function validateIntegerSetting(item: SettingItem, rawValue: string | undefined): string | null {
  if (item.kind !== 'integer' || item.readOnly) return null
  if (rawValue === undefined || rawValue.trim() === '') return '请输入有效数值'
  const n = Number(rawValue)
  if (!Number.isFinite(n) || !Number.isInteger(n)) return '请输入有效整数'
  const isByteSetting = BYTE_SETTING_KEYS.has(item.key)
  if (item.min != null && n < item.min) {
    return isByteSetting
      ? `不能小于 ${formatMb((Math.ceil((item.min / BYTES_PER_MB) * 100) / 100).toFixed(2), { userTyping: false })} MB`
      : `不能小于 ${item.min}`
  }
  if (item.max != null && n > item.max) {
    return isByteSetting
      ? `不能大于 ${formatMb((Math.floor((item.max / BYTES_PER_MB) * 100) / 100).toFixed(2), { userTyping: false })} MB`
      : `不能大于 ${item.max}`
  }
  if (isByteSetting && n <= 0 && (item.min == null || item.min > 0)) return '数值必须大于 0'
  return null
}

export function SettingsForm({ group }: { group: 'file' | 'notify' }) {
  const { api } = useOem()
  return group === 'notify' ? <OemMailRulesPanel api={api} /> : <PolicySettingsForm group={group} />
}

function PolicySettingsForm({ group }: { group: 'file' | 'notify' }) {
  const { api } = useOem()
  const [items, setItems] = useState<SettingItem[]>([])
  const [values, setValues] = useState<Record<string, string>>({})
  const [saving, setSaving] = useState(false)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const beginRequest = useLatestRequest()
  const load = useCallback(async () => {
    const isLatest = beginRequest()
    setLoading(true)
    setError('')
    try {
      const list = await api.settings(group)
      if (!isLatest()) return
      // Do not let a stale server response revive retired settings (antivirus, archive limits).
      const visible = group === 'file' ? list.filter((item) => !item.key.startsWith('oem.scan.') && !item.key.startsWith('oem.validation.archive_')) : list
      setItems(visible)
      setValues(Object.fromEntries(visible.map((item) => [item.key, item.value])))
    } catch {
      if (isLatest()) setError('策略加载失败，请重试')
    } finally {
      if (isLatest()) setLoading(false)
    }
  }, [api, group, beginRequest])
  useLoadEffect(load)

  const fieldErrors = Object.fromEntries(
    items.map((item) => [item.key, validateIntegerSetting(item, values[item.key])]),
  )
  const hasInvalid = items.some((item) => Boolean(fieldErrors[item.key]))

  const save = async () => {
    if (hasInvalid) return
    const changedItems = items
      .filter((item) => !item.readOnly && values[item.key] !== item.value && !validateIntegerSetting(item, values[item.key]))
      .map((item) => ({ key: item.key, value: values[item.key] }))
    if (changedItems.length === 0) return
    setSaving(true)
    try {
      await api.updateSettings(group, changedItems)
      Message.success('已保存')
      await load()
    } catch {
      // The HTTP layer already reported the failure; keep the user's edits for a retry.
    } finally {
      setSaving(false)
    }
  }
  const changed = items.some((item) => !item.readOnly && values[item.key] !== item.value)
  useHubDirty(changed)

  return (
    <Space direction="vertical" style={{ width: '100%' }}>
      {group === 'file' && (
        <Typography.Paragraph type="secondary" style={{ margin: '0 0 8px' }}>
          按需设置文件类型、上传容量及下载限制。
        </Typography.Paragraph>
      )}
      {error && <Alert type="error" content={error} action={<Button size="small" onClick={() => void load()} disabled={saving}>重新加载</Button>} />}
      <Spin loading={loading} style={{ display: 'block' }}>
        {items.map((item) => {
          const isByteSetting = BYTE_SETTING_KEYS.has(item.key)
          const label = displaySettingLabel(item)
          const rawValue = values[item.key]
          const fieldError = fieldErrors[item.key]
          const numericBytes = rawValue === undefined || rawValue.trim() === '' ? NaN : Number(rawValue)
          return (
            <Space key={item.key} className="oem-setting-row" align="start" wrap style={{ width: '100%', padding: '8px 0' }}>
              <span className="oem-setting-label">{label}</span>
              {item.kind === 'boolean'
                ? <Switch aria-label={label} disabled={item.readOnly} checked={rawValue === 'true'} onChange={(checked) => setValues((v) => ({ ...v, [item.key]: String(checked) }))} />
                : item.kind === 'integer' && isByteSetting
                  ? <span onChange={(event) => {
                      if (event.target instanceof HTMLInputElement && isIncompleteNumericInput(event.target.value)) {
                        setValues((prev) => (prev[item.key] === '' ? prev : { ...prev, [item.key]: '' }))
                      }
                    }}>
                      <InputNumber style={{ width: 220 }} suffix="MB" precision={2} formatter={formatMb} error={Boolean(fieldError)}
                        value={Number.isFinite(numericBytes) ? bytesToMb(numericBytes) : undefined}
                        min={item.min != null ? Math.ceil((item.min / BYTES_PER_MB) * 100) / 100 : undefined}
                        max={item.max != null ? Math.floor((item.max / BYTES_PER_MB) * 100) / 100 : undefined}
                        aria-label={label} disabled={item.readOnly}
                        onChange={(value, reason) => setValues((prev) => {
                          if (reason === 'outOfRange' && prev[item.key] === item.value) return prev
                          if (value === undefined || !Number.isFinite(value)) return { ...prev, [item.key]: '' }
                          const nextBytes = String(mbToBytes(value))
                          return prev[item.key] === nextBytes ? prev : { ...prev, [item.key]: nextBytes }
                        })} />
                    </span>
                : item.kind === 'integer'
                  ? <span onChange={(event) => {
                      if (event.target instanceof HTMLInputElement && isIncompleteNumericInput(event.target.value)) {
                        setValues((prev) => (prev[item.key] === '' ? prev : { ...prev, [item.key]: '' }))
                      }
                    }}>
                      <InputNumber style={{ width: 220 }} precision={0} error={Boolean(fieldError)}
                        value={Number.isFinite(numericBytes) ? numericBytes : undefined}
                        min={item.min ?? undefined} max={item.max ?? undefined} aria-label={label} disabled={item.readOnly}
                        onChange={(value, reason) => setValues((prev) => {
                          if (reason === 'outOfRange' && prev[item.key] === item.value) return prev
                          if (value === undefined || !Number.isFinite(value)) return { ...prev, [item.key]: '' }
                          const nextValue = String(value)
                          return prev[item.key] === nextValue ? prev : { ...prev, [item.key]: nextValue }
                        })} />
                    </span>
                : item.kind === 'extensions'
                  ? <Input.TextArea className="oem-setting-extensions" autoSize={{ minRows: 2, maxRows: 8 }} value={rawValue}
                      aria-label={label} disabled={item.readOnly}
                      onChange={(value) => setValues((v) => ({ ...v, [item.key]: value }))} />
                  : <Input style={{ width: 220 }} value={rawValue}
                      aria-label={label} disabled={item.readOnly}
                      onChange={(value) => setValues((v) => ({ ...v, [item.key]: value }))} />}
              {fieldError && <Typography.Text type="error">{fieldError}</Typography.Text>}
              {isByteSetting && !fieldError && Number.isFinite(numericBytes) && numericBytes > 0 && (
                <Typography.Text type="secondary" className="oem-setting-size">约 {fmtSize(numericBytes)}</Typography.Text>
              )}
              {item.unsupportedReason && <Typography.Text type="warning">{item.unsupportedReason}</Typography.Text>}
              {item.hint && <Typography.Text type="secondary">{item.hint}</Typography.Text>}
            </Space>
          )
        })}
      </Spin>
      <div className="oem-settings-actions">
        <Button type="primary" disabled={!changed || hasInvalid || loading} loading={saving} onClick={() => void save()}>保存更改</Button>
      </div>
    </Space>
  )
}

interface AuditFilters {
  keyword: string
  action?: string
  vendorName?: string
  workOrderNo?: string
  actorName?: string
  range: string[]
}

const SPEC_FILTERS = [
  ['vendorName', '厂商名称'], ['workOrderNo', '工令编号'], ['actorName', '操作人姓名或账号'],
] as const
const isSpecFilter = (action?: string) => action === 'OEM_SPEC' || action?.startsWith('OEM_SPEC_')

const EMPTY_AUDIT_FILTERS: AuditFilters = { keyword: '', range: [] }

/** 网址里的值不可信：只取已知字段，类型不对的丢弃。 */
function parseAuditFilters(raw: string | null): AuditFilters {
  if (!raw) return EMPTY_AUDIT_FILTERS
  try {
    const value = JSON.parse(raw) as Record<string, unknown>
    const text = (item: unknown) => (typeof item === 'string' && item.length > 0 && item.length <= 200 ? item : undefined)
    const range = Array.isArray(value.range) && value.range.length === 2 && value.range.every((item) => typeof item === 'string')
      ? (value.range as string[]) : []
    const filters: AuditFilters = { keyword: text(value.keyword) ?? '', action: value.action !== 'OEM_SPEC_DOWNLOAD' && isSpecFilter(text(value.action)) ? 'OEM_SPEC' : text(value.action), range }
    if (isSpecFilter(filters.action)) for (const [key] of SPEC_FILTERS) filters[key] = text(value[key])
    return filters
  } catch { return EMPTY_AUDIT_FILTERS }
}

function serializeAuditFilters(filters: AuditFilters): string {
  const compact: Record<string, unknown> = {}
  if (filters.keyword) compact.keyword = filters.keyword
  if (filters.action) compact.action = filters.action
  for (const [key] of SPEC_FILTERS) if (filters[key]) compact[key] = filters[key]
  if (filters.range.length === 2 && filters.range[0] && filters.range[1]) compact.range = filters.range
  return Object.keys(compact).length ? JSON.stringify(compact) : ''
}

export function AuditPage() {
  const { permissions } = useOem()
  const general = permissions.has('oem:audit_view')
  const read = permissions.has('outsource:spec_read_log')
  const download = permissions.has('outsource:spec_download_log')
  if (!general && !read && !download) return null
  return <AuditResults key={String(general) + read + download} general={general} read={read} download={download} />
}

function AuditResults({ general, read, download }: { general: boolean; read: boolean; download: boolean }) {
  const { api } = useOem()
  const empty = general ? EMPTY_AUDIT_FILTERS : { ...EMPTY_AUDIT_FILTERS, action: read ? 'OEM_SPEC' : 'OEM_SPEC_DOWNLOAD' }
  // 已生效的筛选和页码记在网址里（?f=、?page=），刷新或从详情回来后保持原样。
  const [searchParams] = useSearchParams()
  const [initialFilters] = useState(() => {
    const parsed = parseAuditFilters(searchParams.get('f'))
    const allowed = parsed.action === 'OEM_SPEC' ? read : parsed.action === 'OEM_SPEC_DOWNLOAD' ? download : general
    return allowed ? parsed : empty
  })
  const [draft, setDraft] = useState<AuditFilters>(initialFilters)
  const [filters, setFilters] = useState<AuditFilters>(initialFilters)
  const [rows, setRows] = useState<AuditLogRow[]>([])
  const [total, setTotal] = useState(0)
  const [page, setPage] = useState(() => {
    const requested = Number(searchParams.get('page'))
    return Number.isSafeInteger(requested) && requested > 1 ? requested : 1
  })
  useUrlMirror({ f: serializeAuditFilters(filters), page: page > 1 ? String(page) : '' })
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState(false)
  const [selected, setSelected] = useState<AuditLogRow | null>(null)
  const beginRequest = useLatestRequest()
  const load = useCallback(async () => {
    const isLatest = beginRequest()
    setLoading(true)
    setLoadError(false)
    try {
      const result = await api.auditLogs({
        page,
        pageSize,
        keyword: filters.keyword || undefined,
        action: filters.action,
        vendorName: filters.vendorName?.trim() || undefined,
        workOrderNo: filters.workOrderNo?.trim() || undefined,
        actorName: filters.actorName?.trim() || undefined,
        start: filters.range[0] ? new Date(filters.range[0].replace(' ', 'T')).toISOString() : undefined,
        end: filters.range[1] ? new Date(filters.range[1].replace(' ', 'T')).toISOString() : undefined,
      })
      if (!isLatest()) return
      setRows(result.list.map(toAuditLogRow))
      setTotal(result.total)
    } catch {
      if (isLatest()) setLoadError(true)
    } finally {
      if (isLatest()) setLoading(false)
    }
  }, [api, page, pageSize, filters, beginRequest])
  useLoadEffect(load)
  useClampPage(page, pageSize, setPage, loading || loadError ? undefined : { total, pageSize })

  const applyFilters = () => { setPage(1); setFilters({ ...draft }) }
  // 输完关键字点到别处也算提交，不必记得按回车。
  const applyKeywordOnBlur = () => {
    if (draft.keyword !== filters.keyword || SPEC_FILTERS.some(([key]) => draft[key] !== filters[key])) applyFilters()
  }
  // The dropdown and the dates apply the moment they change, together with whatever keyword is typed.
  const changeFilter = (patch: Partial<AuditFilters>) => {
    const next = { ...draft, ...patch }
    if (!isSpecFilter(next.action)) for (const [key] of SPEC_FILTERS) delete next[key]
    if (next.action !== filters.action) { setRows([]); setTotal(0); setSelected(null) }
    setPage(1); setDraft(next); setFilters(next)
  }
  const resetFilters = () => { setRows([]); setTotal(0); setSelected(null); setDraft(empty); setFilters({ ...empty }); setPage(1) }

  return (
    <Card className="page-card page-card--table audit-page" title={<h1 className="visually-hidden">操作日志</h1>}>
      <HubToolbar />
      <div className="audit-filter-panel audit-filter-panel--compact">
        <Input allowClear value={draft.keyword} placeholder="搜索账号或详情" prefix={<IconSearch />} onChange={(value) => setDraft((state) => ({ ...state, keyword: value }))} onPressEnter={applyFilters} onBlur={applyKeywordOnBlur} />
        <Select allowClear={general} showSearch value={draft.action} placeholder="具体操作" onChange={(value) => changeFilter({ action: value || empty.action })}>
          {read && <Select.Option value="OEM_SPEC">功能规范书阅读记录</Select.Option>}
          {download && <Select.Option value="OEM_SPEC_DOWNLOAD">功能规范书下载记录</Select.Option>}
          {general && OEM_ACTION_GROUPS.filter(group => group.code !== 'SPEC').map((group) => (
            <Select.OptGroup key={group.code} label={group.label}>
              {group.options.map(([value, meta]) => <Select.Option key={value} value={value}>{meta.label}</Select.Option>)}
            </Select.OptGroup>
          ))}
        </Select>
        <SmartRangePicker showTime value={draft.range} onChange={(value) => changeFilter({ range: (value as string[]) || [] })} />
        <Button onClick={resetFilters}>重置</Button>
        {isSpecFilter(draft.action) && SPEC_FILTERS.map(([key, placeholder]) => (
          <Input key={key} allowClear maxLength={200} placeholder={placeholder} value={draft[key] ?? ''}
            onChange={(value) => setDraft((state) => ({ ...state, [key]: value }))}
            onPressEnter={applyFilters} onBlur={applyKeywordOnBlur} />
        ))}
      </div>

      <AuditResultBar total={total} hint={filters.keyword && !filters.range.length ? '关键词默认搜索最近 30 天' : undefined} onRefresh={() => void load()} />

      {loadError ? <AuditLoadError onRetry={() => void load()} /> : isSpecFilter(filters.action) ? (
        <SpecReadTable downloads={filters.action === 'OEM_SPEC_DOWNLOAD'} rows={rows} loading={loading} total={total} page={page} pageSize={pageSize}
          onPageChange={(next, size) => { setPage(size === pageSize ? next : 1); setPageSize(size) }} />
      ) : (
        <AuditTable
          presenter={OEM_AUDIT_PRESENTER}
          rows={rows}
          loading={loading}
          total={total}
          page={page}
          pageSize={pageSize}
          onPageChange={(nextPage, nextSize) => { setPage(nextPage); setPageSize(nextSize) }}
          onView={setSelected}
        />
      )}

      <AuditDetailDrawer title="操作日志详情" row={selected} presenter={OEM_AUDIT_PRESENTER} onClose={() => setSelected(null)} />
    </Card>
  )
}
