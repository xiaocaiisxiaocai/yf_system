import { DEFAULT_PAGE_SIZE } from '../../components/tablePagination'
import { useCallback, useEffect, useMemo, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useUrlMirror } from '../../hooks/useUrlMirror'
import { Button, Card, Input, Select } from '@arco-design/web-react'
import { SmartRangePicker } from '../../components/SmartDatePicker'
import { IconSearch } from '@arco-design/web-react/icon'
import http from '../../api/client'
import { type PageResp } from '../../api/types'
import {
  AuditDetailDrawer, AuditLoadError, AuditResultBar, AuditTable, type AuditPresenter,
} from '../../components/AuditLogParts'
import {
  ACTIONS, CATEGORY_OPTIONS, TARGET_LABELS, actionForCategory, actionOptionsForCategory,
  actorIdentity, detailNotes, detailSummary, historicalNote, targetIdentity,
  type AuditLogRow,
} from './auditLogDetails'
import type { ApiResponses } from '../../api/types'

interface Filters {
  keyword: string
  category?: string
  action?: string
  targetType?: string
  range: string[]
}

const EMPTY_FILTERS: Filters = { keyword: '', range: [] }

/** 网址里的值不可信：只取已知字段，类型不对的丢弃。 */
function parseFilters(raw: string | null): Filters {
  if (!raw) return EMPTY_FILTERS
  try {
    const value = JSON.parse(raw) as Record<string, unknown>
    const text = (item: unknown) => (typeof item === 'string' && item.length > 0 && item.length <= 200 ? item : undefined)
    const range = Array.isArray(value.range) && value.range.length === 2 && value.range.every((item) => typeof item === 'string')
      ? (value.range as string[]) : []
    return { keyword: text(value.keyword) ?? '', category: text(value.category), action: text(value.action), targetType: text(value.targetType), range }
  } catch { return EMPTY_FILTERS }
}

function serializeFilters(filters: Filters): string {
  const compact: Record<string, unknown> = {}
  if (filters.keyword) compact.keyword = filters.keyword
  if (filters.category) compact.category = filters.category
  if (filters.action) compact.action = filters.action
  if (filters.targetType) compact.targetType = filters.targetType
  if (filters.range.length === 2 && filters.range[0] && filters.range[1]) compact.range = filters.range
  return Object.keys(compact).length ? JSON.stringify(compact) : ''
}

const PRESENTER: AuditPresenter = {
  meta: (row) => ACTIONS[row.action] || { label: row.action, categoryCode: '', categoryLabel: '其他', color: 'gray' },
  actor: actorIdentity,
  target: (row) => targetIdentity(row),
  summary: detailSummary,
  notes: detailNotes,
  historicalNote,
}

export default function AuditLog() {
  // 已生效的筛选条件和页码记在网址里（?f=、?page=），刷新或从别的页面回来后保持原样。
  const [searchParams] = useSearchParams()
  const [initialFilters] = useState(() => parseFilters(searchParams.get('f')))
  const [draft, setDraft] = useState<Filters>(initialFilters)
  const [filters, setFilters] = useState<Filters>(initialFilters)
  const [data, setData] = useState<PageResp<AuditLogRow>>({ list: [], total: 0, page: 1, pageSize: DEFAULT_PAGE_SIZE })
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState(false)
  const [selected, setSelected] = useState<AuditLogRow | null>(null)
  const [page, setPage] = useState(() => {
    const requested = Number(searchParams.get('page'))
    return Number.isSafeInteger(requested) && requested > 1 ? requested : 1
  })
  useUrlMirror({ f: serializeFilters(filters), page: page > 1 ? String(page) : '' })
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [reloadKey, setReloadKey] = useState(0)
  const fetchLogs = useCallback(async () => {
    void reloadKey
    const response = await http.get<ApiResponses['GET /admin/audit-logs']>('/admin/audit-logs', {
      params: {
        page,
        pageSize,
        keyword: filters.keyword || undefined,
        category: filters.category,
        action: filters.action,
        targetType: filters.targetType,
        start: filters.range[0] ? new Date(filters.range[0].replace(' ', 'T')).toISOString() : undefined,
        end: filters.range[1] ? new Date(filters.range[1].replace(' ', 'T')).toISOString() : undefined,
      },
    })
    return response.data as PageResp<AuditLogRow>
  }, [filters, page, pageSize, reloadKey])

  useEffect(() => {
    let active = true
    fetchLogs()
      .then((next) => {
        if (active) {
          setData(next)
          setLoadError(false)
          const lastPage = Math.max(1, Math.ceil(next.total / next.pageSize))
          setPage((currentPage) => currentPage > lastPage ? lastPage : currentPage)
        }
      })
      .catch(() => { if (active) setLoadError(true) })
      .finally(() => { if (active) setLoading(false) })
    return () => { active = false }
  }, [fetchLogs])

  const actionOptions = useMemo(() => actionOptionsForCategory(draft.category), [draft.category])
  const beginReload = () => {
    setLoading(true)
    setLoadError(false)
  }
  const reload = () => { beginReload(); setReloadKey((value) => value + 1) }
  const applyFilters = () => { beginReload(); setPage(1); setFilters({ ...draft }) }
  // Dropdowns and dates apply the moment they change, together with whatever keyword is typed.
  const changeFilter = (patch: Partial<Filters>) => {
    const next = { ...draft, ...patch }
    beginReload(); setPage(1); setDraft(next); setFilters(next)
  }
  const resetFilters = () => { beginReload(); setDraft(EMPTY_FILTERS); setFilters(EMPTY_FILTERS); setPage(1) }

  return (
    <Card className="page-card page-card--table audit-page">
      <h1 className="visually-hidden">操作日志</h1>

      <div className="audit-filter-panel">
        <Input allowClear value={draft.keyword} placeholder="搜索姓名、对象或详情" prefix={<IconSearch />} onChange={(value) => setDraft((state) => ({ ...state, keyword: value }))} onPressEnter={applyFilters} />
        <Select
          allowClear value={draft.category} placeholder="业务分类"
          onChange={(value) => {
            const category = value as string | undefined
            changeFilter({ category, action: actionForCategory(category, draft.action) })
          }}
        >
          {CATEGORY_OPTIONS.map(([value, label]) => <Select.Option key={value} value={value}>{label}</Select.Option>)}
        </Select>
        <Select allowClear showSearch value={draft.action} placeholder="具体操作" onChange={(value) => changeFilter({ action: value as string | undefined })}>
          {actionOptions.map(([value, meta]) => <Select.Option key={value} value={value}>{meta.label}</Select.Option>)}
        </Select>
        <Select allowClear value={draft.targetType} placeholder="对象类型" onChange={(value) => changeFilter({ targetType: value as string | undefined })}>
          {Object.entries(TARGET_LABELS).map(([value, label]) => <Select.Option key={value} value={value}>{label}</Select.Option>)}
        </Select>
        <SmartRangePicker showTime value={draft.range} onChange={(value) => changeFilter({ range: (value as string[]) || [] })} />
        <Button onClick={resetFilters}>重置</Button>
      </div>

      <AuditResultBar
        total={data.total}
        hint={filters.keyword && !filters.range.length ? '关键词默认搜索最近 30 天' : undefined}
        onRefresh={reload}
      />

      {loadError ? <AuditLoadError onRetry={reload} /> : (
        <AuditTable
          presenter={PRESENTER}
          rows={data.list}
          loading={loading}
          total={data.total}
          page={page}
          pageSize={pageSize}
          onPageChange={(nextPage, nextSize) => { beginReload(); setPage(nextSize === pageSize ? nextPage : 1); setPageSize(nextSize) }}
          onView={setSelected}
        />
      )}

      <AuditDetailDrawer title="操作日志详情" row={selected} presenter={PRESENTER} onClose={() => setSelected(null)} />
    </Card>
  )
}
