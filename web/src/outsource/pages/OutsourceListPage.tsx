import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  Button, Card, Checkbox, Empty, Form, Input, Message, Modal, Popconfirm, Select, Space, Tabs, Tag, Tooltip,
} from '@arco-design/web-react'
import type { TableColumnProps } from '@arco-design/web-react'
import { IconCheckCircle, IconDownload, IconEdit, IconEmail, IconFilter, IconHistory, IconSync, IconUpload } from '@arco-design/web-react/icon'
import { DEFAULT_PAGE_SIZE } from '../../components/tablePagination'
import http from '../../api/client'
import { fmtTime, type ApiResponses } from '../../api/types'
import EnterSubmit from '../../components/EnterSubmit'
import DangerPopconfirm from '../../components/DangerPopconfirm'
import ExcelImportDialog, { type ImportBatchOutcome, type ImportPreviewRow, type ImportRowOutcome } from '../../components/ExcelImportDialog'
import LoadError from '../../components/LoadError'
import { OemProvider } from '../../oem/OemContext'
import { useInternalOem } from '../../oem/useInternalOem'
import type { ExcelImportRow, ExcelWorkbookSheet } from '../../utils/excelWorkbook'
import ItemHeaderFilter, { type HeaderFilterProps, type FilterControl, type FilterOption } from '../components/ItemHeaderFilter'
import ItemFilesPopover from '../components/ItemFilesPopover'
import { filterTerms } from '../filterTerms'
import { exportOutsourceItems, listOutsourceItems } from '../itemRequests'
import { OUTSOURCE_PERMISSIONS } from '../outsourceNavigation'
import { normalizeImportDate } from '../importDate'
import { ITEM_IMPORT_HEADERS, itemImportRow, itemImportTemplate } from '../itemImportWorkbook'
import { ItemHistoryDrawer, LatestDueCell } from './ItemHistory'
import SendMailDialog from './SendMailDialog'
import './OutsourceListPage.css'
import ResizableTable from '../../components/ResizableTable'
import { SmartDatePicker } from '../../components/SmartDatePicker'
import { reportRequestError, requestErrorMessage } from '../../api/requestError'
import { saveBlob } from '../../utils/saveBlob'
import { useSearchParams } from 'react-router-dom'
import { isOutsourceSortable, parseOutsourceFilters, serializeOutsourceFilters, type OutsourceFilters } from '../outsourceFiltersUrl'
import { useSendQueue } from '../sendQueue'
import { useClampPage } from '../../hooks/useClampPage'
import { confirmDiscard, useDiscardGuard } from '../../hooks/useDiscardGuard'

type Item = ApiResponses['GET /outsource/items']['list'][number]
type Vendor = ApiResponses['GET /outsource/settings/vendors'][number]
type OutsourceType = ApiResponses['GET /outsource/settings/types'][number]
type SyncStatus = ApiResponses['GET /outsource/sync-status']
type FieldColumn = ApiResponses['GET /outsource/fields']['fields'][number]
type ImportRow = ReturnType<typeof itemImportRow> & { expectedItemId?: number; expectedUpdatedAt?: string; expectedChangeHash?: string }
type DateImportRow = { rowNumber: number; workOrderNo: string; bomOn: string; drawingReleasedOn: string }

const STATUS_OPTIONS = [
  { label: '正常', value: 'NORMAL' },
  { label: '暂停', value: 'PAUSED' },
  { label: '取消', value: 'CANCELLED' },
]
const SEND_STATUS_OPTIONS = [
  { label: '未发送', value: 'UNSENT' },
  { label: '已发送', value: 'SENT' },
  { label: '有变更待通知', value: 'PENDING_NOTICE' },
  { label: '无需发送', value: 'NOT_NEEDED' },
]
const STATUS_TAG: Record<string, { label: string; color: string }> = {
  NORMAL: { label: '正常', color: 'green' },
  PAUSED: { label: '暂停', color: 'orange' },
  CANCELLED: { label: '取消', color: 'gray' },
}
const SEND_TAG: Record<string, { label: string; color: string }> = {
  UNSENT: { label: '未发送', color: 'gray' },
  SENT: { label: '已发送', color: 'green' },
  PENDING_NOTICE: { label: '有变更待通知', color: 'orange' },
  NOT_NEEDED: { label: '无需发送', color: 'gray' },
}
/** What waits for a sender: mail it, or decide it needs no notice. */
const awaitsSender = (item: { sendStatus: string; closed: boolean }) => !item.closed && (item.sendStatus === 'UNSENT' || item.sendStatus === 'PENDING_NOTICE')
const MATCH_PROBLEM: Record<string, string> = {
  UNKNOWN_TYPE: '外发类型不在字典中，不能发送',
  VENDOR_MISMATCH: '外发类型与厂商不符，不能发送',
}
/** A custom field's cell text: yes/no fields are stored as true/false. */
const customText = (field: Pick<FieldColumn, 'dataType'>, value?: string | null) =>
  field.dataType === 'BOOLEAN' ? (value === 'true' ? '是' : value === 'false' ? '否' : '-') : (value || '-')
const BOOLEAN_OPTIONS = [{ label: '是', value: 'true' }, { label: '否', value: 'false' }]

const FILE_OPTIONS = [
  { label: '有可用档案', value: 'available' },
  { label: '档案已清除', value: 'purged' },
  { label: '无档案', value: 'none' },
]

const DATE_IMPORT_HEADERS = ['工令', 'BOM时间', '发图'] as const
const DATE_IMPORT_WORKBOOK: ExcelWorkbookSheet[] = [
  { name: '数据', headers: DATE_IMPORT_HEADERS, rows: [['21000001', '2026-11-24', '2026-11-25']] },
]

type Filters = OutsourceFilters

function itemHeaderFilter(props: HeaderFilterProps): Pick<TableColumnProps<Item>, 'filteredValue' | 'filterIcon' | 'filterDropdown' | 'filterDropdownProps'> {
  return {
    filteredValue: props.values.filter(Boolean),
    filterIcon: <button type="button" className="outsource-filter-trigger" aria-label={`${props.label}列筛选`}><IconFilter /></button>,
    filterDropdownProps: { triggerProps: { unmountOnExit: true } },
    filterDropdown: ({ confirm }) => <ItemHeaderFilter key={JSON.stringify(props.values)} {...props}
      onApply={values => { props.onApply(values); confirm?.() }} />,
  }
}

const today = () => {
  const now = new Date(Date.now() + 8 * 3600_000)
  return now.toISOString().slice(0, 10).replaceAll('-', '')
}

/** The outsourcing list (外协清单契约 → 页面). */
export default function OutsourceListPage() {
  const oem = useInternalOem()
  if (!oem.permissions.has(OUTSOURCE_PERMISSIONS.view)) return null
  return <OemProvider value={oem}>
    <OutsourceList key={JSON.stringify(oem.queryScope)} permissions={oem.permissions} />
  </OemProvider>
}

function OutsourceList({ permissions }: { permissions: ReadonlySet<string> }) {
  const canManage = permissions.has(OUTSOURCE_PERMISSIONS.manage)
  const canSend = permissions.has(OUTSOURCE_PERMISSIONS.send)
  const canImport = permissions.has(OUTSOURCE_PERMISSIONS.import)
  const canDelete = permissions.has(OUTSOURCE_PERMISSIONS.delete)
  const canExport = permissions.has(OUTSOURCE_PERMISSIONS.export)
  const canDateImport = permissions.has(OUTSOURCE_PERMISSIONS.dateImport)
  const [searchParams, setSearchParams] = useSearchParams()
  // 筛选条件和页码记在网址里（?f=、?page=）：刷新或从详情返回后保持原样。
  const [filters, setFilters] = useState<Filters>(() => parseOutsourceFilters(searchParams.get('f'), searchParams.get('sendQueue') === '1'))
  const refreshQueue = useSendQueue((state) => state.refresh)
  const urlPage = Number(searchParams.get('page'))
  const [page, setPage] = useState(() => (Number.isSafeInteger(urlPage) && urlPage > 1 ? urlPage : 1))
  const urlFilters = searchParams.get('f') ?? ''
  const urlPageText = searchParams.get('page') ?? ''
  useEffect(() => {
    const wanted = serializeOutsourceFilters(filters)
    const wantedPage = page > 1 ? String(page) : ''
    if (wanted === urlFilters && wantedPage === urlPageText) return
    setSearchParams((current) => {
      const next = new URLSearchParams(current)
      if (wanted) next.set('f', wanted); else next.delete('f')
      if (wantedPage) next.set('page', wantedPage); else next.delete('page')
      return next
    }, { replace: true })
  }, [filters, page, urlFilters, urlPageText, setSearchParams])
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [items, setItems] = useState<Item[]>([])
  const [total, setTotal] = useState(0)
  const [vendors, setVendors] = useState<Vendor[]>([])
  const [customers, setCustomers] = useState<ApiResponses['GET /outsource/settings/customers']>([])
  const [types, setTypes] = useState<OutsourceType[]>([])
  const [layout, setLayout] = useState<FieldColumn[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(false)
  const [selected, setSelected] = useState<number[]>([])
  const [editing, setEditing] = useState<Item | null>(null)
  const [history, setHistory] = useState<Item | null>(null)
  const [mailing, setMailing] = useState<number[] | null>(null)
  const [batchOpen, setBatchOpen] = useState(false)
  const [importOpen, setImportOpen] = useState(false)
  const [dateImportOpen, setDateImportOpen] = useState(false)
  const [exporting, setExporting] = useState(false)
  const [syncStatus, setSyncStatus] = useState<SyncStatus | null>(null)
  const [syncing, setSyncing] = useState(false)
  const sequence = useRef(0)
  const singleVendorId = filters.vendorIds?.length === 1 ? filters.vendorIds[0] : undefined
  const severalVendors = (filters.vendorIds?.length ?? 0) > 1

  const params = useMemo(() => ({
    vendorId: severalVendors ? filters.vendorIds?.join(',') : singleVendorId,
    typeId: filters.typeIds?.length ? filters.typeIds.join(',') : undefined,
    sortField: filters.sortField && filters.sortOrder ? filters.sortField : undefined,
    sortOrder: filters.sortField && filters.sortOrder ? filters.sortOrder : undefined,
    status: filters.statuses?.join(','),
    sendStatus: filters.sendStatuses?.join(','),
    dateFrom: filters.dateRange?.[0],
    dateTo: filters.dateRange?.[1],
    workOrders: filters.workOrders,
    columnFilters: filters.columnFilters && Object.keys(filters.columnFilters).length ? JSON.stringify(filters.columnFilters) : undefined,
    columnFilterTimeZone: filters.columnFilters?.importedAt || filters.columnFilters?.modifiedAt
      ? Intl.DateTimeFormat().resolvedOptions().timeZone : undefined,
    includeClosed: filters.includeClosed ? 'true' : undefined,
    sendQueue: filters.sendQueue ? 'true' : undefined,
  }), [filters, severalVendors, singleVendorId])

  useEffect(() => {
    const controller = new AbortController()
    // Customer names can always be typed, including names without an alias.
    void http.get<ApiResponses['GET /outsource/settings/customers']>('/outsource/settings/customers', { signal: controller.signal })
      .then(response => { if (!controller.signal.aborted) setCustomers(response.data) })
      .catch(() => {})
    return () => controller.abort()
  }, [])

  const loadReference = useCallback(async () => {
    const [vendorResponse, typeResponse, fieldResponse] = await Promise.all([
      http.get<ApiResponses['GET /outsource/settings/vendors']>('/outsource/settings/vendors'),
      http.get<ApiResponses['GET /outsource/settings/types']>('/outsource/settings/types'),
      http.get<ApiResponses['GET /outsource/fields']>('/outsource/fields'),
    ])
    setVendors(vendorResponse.data); setTypes(typeResponse.data); setLayout(fieldResponse.data.fields)
    return fieldResponse.data.fields
  }, [])

  const load = useCallback(async () => {
    const seq = ++sequence.current
    setLoading(true); setError(false)
    try {
      const [listResponse, syncResponse] = await Promise.all([
        listOutsourceItems({ ...params, page, pageSize }),
        http.get<ApiResponses['GET /outsource/sync-status']>('/outsource/sync-status'),
      ])
      if (seq !== sequence.current) return
      setItems(listResponse.data.list); setTotal(Number(listResponse.data.total)); setSyncStatus(syncResponse.data)
      if (canSend) void refreshQueue()
      setSelected((current) => current.filter((id) => listResponse.data.list.some((item) => item.id === id)))
    } catch {
      if (seq === sequence.current) setError(true)
    } finally {
      if (seq === sequence.current) setLoading(false)
    }
  }, [params, page, pageSize, canSend, refreshQueue])

  useEffect(() => {
    let active = true
    void Promise.resolve().then(() => { if (active) void loadReference().catch(() => setError(true)) })
    return () => { active = false }
  }, [loadReference])

  useEffect(() => {
    let active = true
    void Promise.resolve().then(() => { if (active) void load() })
    return () => { active = false; sequence.current += 1 }
  }, [load])

  // 搜索框里还没提交的文字；提交或筛选条件变化后以 filters 为准。
  const [searchDraft, setSearchDraft] = useState<string | null>(null)
  const searchText = searchDraft ?? filters.workOrders ?? ''
  const applySearch = (text: string) => {
    setSearchDraft(null)
    changeFilters({ workOrders: filterTerms(text).length ? text : undefined })
  }
  const changeFilters = (next: Partial<Filters>) => {
    setSearchDraft(null)
    setFilters(current => ({ ...current, ...next }))
    setPage(1)
    setSelected([])
  }
  const hasActiveFilters = Boolean(
    filters.workOrders || filters.vendorIds?.length || filters.typeIds?.length
    || Object.keys(filters.columnFilters ?? {}).length || filters.statuses?.length || filters.sendStatuses?.length || filters.dateRange || filters.includeClosed || filters.sendQueue,
  )
  const resetFilters = () => {
    setSearchDraft(null)
    setFilters((current) => ({ includeClosed: false, sendQueue: false, sortField: current.sortField, sortOrder: current.sortOrder }))
    setSelected([])
    setPage(1)
  }
  const queueParam = searchParams.get('sendQueue') === '1'
  useEffect(() => {
    if (!queueParam) return
    let active = true
    void Promise.resolve().then(() => {
      if (!active) return
      setFilters((current) => current.sendQueue ? current : { ...current, sendQueue: true }); setPage(1); setSelected([])
      setSearchParams((current) => { const next = new URLSearchParams(current); next.delete('sendQueue'); return next }, { replace: true })
    })
    return () => { active = false }
  }, [queueParam, setSearchParams])
  // 删除或筛选后总页数变少时退回最后一页，避免停在空白页上。
  useClampPage(page, pageSize, setPage, loading || error ? undefined : { total, pageSize })
  const selectedItems = items.filter((item) => selected.includes(item.id))
  const openSelectedItems = selectedItems.filter((item) => !item.closed)
  const openSelected = openSelectedItems.map((item) => item.id)

  /** 已启用的筛选逐项列出，可单独取消；厂商页签和两个复选框本身看得见，不重复列。 */
  const COLUMN_FILTER_LABELS: Record<string, string> = {
    importedBy: '导入人', importedAt: '导入时间', modifiedBy: '修改人', modifiedAt: '修改时间', ipmsSyncStatus: 'IPMS 同步',
  }
  const filterTags: { key: string; text: string; clear: () => void }[] = []
  const labelOf = (key: string) => COLUMN_FILTER_LABELS[key] ?? layout.find((field) => field.key === key)?.label ?? key
  const valueText = (key: string, value: string) => {
    if (key === 'files') return FILE_OPTIONS.find((option) => option.value === value)?.label ?? value
    if (key === 'ipmsSyncStatus') return value === 'unsynced' ? '尚未同步' : value
    const field = layout.find((item) => item.key === key)
    if (field?.dataType === 'BOOLEAN') return BOOLEAN_OPTIONS.find((option) => option.value === value)?.label ?? value
    return value
  }
  if (filters.typeIds?.length) {
    const names = filters.typeIds.map((id) => { const type = types.find((item) => item.id === id); return type ? `${type.code}【${type.name}】` : String(id) })
    filterTags.push({ key: 'typeId', text: `外发类型：${names.join('、')}`, clear: () => changeFilters({ typeIds: undefined }) })
  }
  if (severalVendors) {
    const names = filters.vendorIds?.map(id => vendors.find(vendor => vendor.id === id)?.name ?? id)
    filterTags.push({ key: 'vendorIds', text: `外发厂商：${names?.join('、')}`, clear: () => changeFilters({ vendorIds: undefined }) })
  }
  if (filters.statuses?.length) filterTags.push({ key: 'status', text: `状态：${filters.statuses.map(status => STATUS_TAG[status]?.label ?? status).join('、')}`, clear: () => changeFilters({ statuses: undefined }) })
  if (filters.sendStatuses?.length) filterTags.push({ key: 'sendStatus', text: `发送状态：${filters.sendStatuses.map(status => SEND_TAG[status]?.label ?? status).join('、')}`, clear: () => changeFilters({ sendStatuses: undefined }) })
  if (filters.dateRange) filterTags.push({ key: 'dateRange', text: `外发日期：${filters.dateRange[0]} ~ ${filters.dateRange[1]}`, clear: () => changeFilters({ dateRange: undefined }) })
  for (const [key, value] of Object.entries(filters.columnFilters ?? {})) {
    filterTags.push({ key: `col:${key}`, text: `${labelOf(key)}：${valueText(key, value)}`, clear: () => changeFilters({ columnFilters: updatedColumnFilters(key) }) })
  }

  const syncNow = async () => {
    if (syncing) return
    setSyncing(true)
    try {
      const response = await http.post<ApiResponses['POST /outsource/items/sync']>('/outsource/items/sync', {
        itemIds: openSelected.length > 0 ? openSelected : null,
      })
      setSyncStatus(response.data)
      Message.success(`已同步 ${response.data.lastProcessed} 条，${response.data.lastChanged} 条有变更`)
      await load()
    } catch {
      // 统一请求层提示
    } finally {
      setSyncing(false)
    }
  }

  /** After saving, ask whether to mail the vendors about the edited items right away. */
  const offerMail = (ids: number[]) => {
    if (ids.length === 0 || !canSend) return
    Modal.confirm({
      title: `是否发送邮件通知厂商？`,
      content: `已保存 ${ids.length} 条记录。`,
      okText: '发送邮件', cancelText: '暂不发送',
      onOk: () => setMailing(ids),
    })
  }

  const exportItems = async () => {
    if (!canExport || exporting) return
    setExporting(true)
    try {
      const response = await exportOutsourceItems(params)
      const vendorName = singleVendorId === undefined ? '' : `_${vendors.find((vendor) => vendor.id === singleVendorId)?.name ?? ''}`
      saveBlob(response.data, `外发工令${vendorName}_${today()}.xlsx`)
    } catch {
      // 统一请求层提示
    } finally {
      setExporting(false)
    }
  }

  const removeSelected = async () => {
    try {
      await http.post<ApiResponses['POST /outsource/items/batch-delete']>('/outsource/items/batch-delete', {
        items: selectedItems.map((item) => ({ id: item.id, expectedUpdatedAt: item.updatedAt })),
      })
      Message.success(`已删除 ${selectedItems.length} 条记录`); setSelected([]); await load()
    } catch { /* 统一请求层提示 */ }
  }

  const setCompletion = async (completed: boolean) => {
    const targets = selectedItems.filter((item) => item.closed !== completed)
    try {
      await http.put<ApiResponses['PUT /outsource/items/completion']>('/outsource/items/completion', {
        items: targets.map((item) => ({ id: item.id, expectedUpdatedAt: item.updatedAt })), completed,
      })
      Message.success(completed ? `已将 ${targets.length} 条标记为已完成` : `已重新开启 ${targets.length} 条记录`)
      setSelected([]); await load()
    } catch { /* 统一请求层提示 */ }
  }
  const editable = useMemo(() => layout.filter((field) => field.canEdit), [layout])
  const skipTargets = selectedItems.filter(awaitsSender)
  const skipNotice = async () => {
    try {
      await http.put<ApiResponses['PUT /outsource/items/skip-notice']>('/outsource/items/skip-notice', {
        items: skipTargets.map((item) => ({ id: item.id, expectedUpdatedAt: item.updatedAt })),
      })
      Message.success(`已将 ${skipTargets.length} 条标记为无需通知`); setSelected([]); await load()
    } catch { /* 统一请求层提示 */ }
  }
  const closedSelected = selectedItems.filter((item) => item.closed).length
  const sentSelected = selectedItems.filter((item) => item.sendStatus !== 'UNSENT').length

  const importTemplate = useMemo(() => itemImportTemplate(layout, canDateImport), [layout, canDateImport])
  const openImport = async () => {
    try {
      const fields = layout.length ? layout : await loadReference()
      if (fields.length === 0) { Message.error('无法读取工令栏位，请重试'); return }
      setImportOpen(true)
    } catch (error) {
      reportRequestError(error, '无法读取工令栏位，请重试')
    }
  }
  const prepareImport = async (rows: ExcelImportRow[]) => {
    const source = rows.map(row => itemImportRow(row, importTemplate.columns))
    try {
      const response = await http.post<ApiResponses['POST /outsource/items/import/preview']>('/outsource/items/import/preview', { rows: source })
      const byRow = new Map(response.data.rows.map((row) => [row.rowNumber, row]))
      const labels = new Map(importTemplate.columns.map(column => [column.key, column.label]))
      const payload: ImportRow[] = []
      const preview: ImportPreviewRow[] = source.map((row) => {
        const result = byRow.get(row.rowNumber)
        if (!result) throw new Error(`缺少第 ${row.rowNumber} 行的预览结果，请重新预览`)
        if (result.status === 'READY') payload.push(row)
        if (result.status === 'READY_UPDATE') {
          const { expectedItemId, expectedUpdatedAt, expectedChangeHash } = result
          if (!expectedItemId || !expectedUpdatedAt || !expectedChangeHash?.trim())
            throw new Error(`第 ${row.rowNumber} 行缺少工令版本或变更摘要，请重新预览`)
          payload.push({ ...row, expectedItemId, expectedUpdatedAt, expectedChangeHash })
        }
        return {
          rowNumber: row.rowNumber,
          key: row.workOrderNo,
          fieldValues: {
            outsourceDate: result.outsourceDate ?? row.outsourceDate, type: result.typeLabel ?? row.typeName,
            vendor: result.vendorName ?? row.vendorName, customer: result.customer, machineModel: result.machineModel,
            quantity: result.quantity?.toString(), latestDueDate: result.latestDueDate, ...result.fieldValues,
          },
          changedLabels: result.changedFields?.map(key => labels.get(key) ?? key),
          status: result.status as ImportPreviewRow['status'],
          message: result.message ?? undefined,
        }
      })
      return { payload, preview }
    } catch (error) {
      throw new Error(requestErrorMessage(error, '预览失败，请稍后重试'))
    }
  }
  const commitImport = async (rows: ImportRow[]): Promise<ImportBatchOutcome> => {
    const { data } = await http.post<ApiResponses['POST /outsource/items/import']>('/outsource/items/import', { rows })
    return { ...data, rows: data.rows.map((row) => ({ ...row, status: row.status as ImportRowOutcome['status'] })) }
  }

  const prepareDateImport = async (rows: ExcelImportRow[]) => {
    const payload: DateImportRow[] = rows.map((row) => ({
      rowNumber: row.rowNumber,
      workOrderNo: row.values['工令'],
      bomOn: normalizeImportDate(row.values['BOM时间']),
      drawingReleasedOn: normalizeImportDate(row.values['发图']),
    }))
    try {
      const response = await http.post<ApiResponses['POST /outsource/items/date-import/preview']>('/outsource/items/date-import/preview', { rows: payload })
      const byRow = new Map(response.data.rows.map((row) => [row.rowNumber, row]))
      const change = (label: string, before?: string | null, after?: string | null) =>
        before === after ? '' : `${label} ${before ?? '空'} → ${after ?? '空'}`
      const preview: ImportPreviewRow[] = payload.map((row) => {
        const result = byRow.get(row.rowNumber)
        return {
          rowNumber: row.rowNumber,
          key: row.workOrderNo,
          detail: result ? [change('BOM时间', result.bomOnBefore, result.bomOn), change('发图', result.drawingReleasedOnBefore, result.drawingReleasedOn)]
            .filter(Boolean).join(' · ') : '',
          status: (result?.status ?? 'INVALID') as ImportPreviewRow['status'],
          message: result?.message ?? undefined,
        }
      })
      return { payload, preview }
    } catch (error) {
      throw new Error(requestErrorMessage(error, '预览失败，请稍后重试'))
    }
  }
  const commitDateImport = async (rows: DateImportRow[]): Promise<ImportBatchOutcome> => {
    const { data } = await http.post<ApiResponses['POST /outsource/items/date-import']>('/outsource/items/date-import', { rows })
    return { ...data, rows: data.rows.map((row) => ({ ...row, status: row.status as ImportRowOutcome['status'] })) }
  }

  const vendorOptions = vendors.map(vendor => ({
    label: vendor.status === 'ACTIVE' ? vendor.name : `${vendor.name}（已停用）`, value: String(vendor.id),
  }))
  const typeOptions = types.map(type => ({ label: `${type.code}【${type.name}】`, value: String(type.id) }))
  const customerOptions = customers.map(customer => ({
    value: customer.fullName, label: customer.shortName ? `${customer.shortName}（${customer.fullName}）` : customer.fullName,
  }))
  const updatedColumnFilters = (key: string, value?: string) => {
    const next = { ...filters.columnFilters }
    if (value) next[key] = value
    else delete next[key]
    return next
  }
  const byColumn = (key: string, label: string, control: FilterControl, options?: FilterOption[]) => {
    const current = filters.columnFilters?.[key]
    return itemHeaderFilter({
      label, control, options, values: current ? [current] : [],
      onApply: ([raw]) => {
        const value = control === 'choice' ? raw : raw?.trim()
        changeFilters({ columnFilters: updatedColumnFilters(key, value) })
      },
    })
  }
  const byOptions = (key: 'vendorIds' | 'typeIds' | 'statuses' | 'sendStatuses', label: string, options: FilterOption[]) => itemHeaderFilter({
    label, control: 'multi', options, values: (filters[key] ?? []).map(String),
    onApply: values => {
      if (key === 'vendorIds' || key === 'typeIds') changeFilters({ [key]: values.length ? values.map(Number) : undefined })
      else changeFilters({ [key]: values.length ? values : undefined })
    },
  })
  const setSort = (key?: string, order?: Filters['sortOrder']) => {
    setFilters(current => ({ ...current, sortField: key, sortOrder: order }))
    setPage(1)
    setSelected([])
  }
  const cycleSort = (key: string) => {
    const next = filters.sortField !== key || !filters.sortOrder ? 'asc' : filters.sortOrder === 'asc' ? 'desc' : undefined
    setSort(next ? key : undefined, next)
  }
  const sortable = (key: string): Partial<TableColumnProps<Item>> => {
    const order = filters.sortField === key ? filters.sortOrder : undefined
    const sorter = '.arco-table-cell-with-sorter'
    const header: React.ThHTMLAttributes<HTMLTableCellElement> = {
      scope: 'col', tabIndex: 0,
      'aria-sort': order === 'asc' ? 'ascending' : order === 'desc' ? 'descending' : undefined,
      onClickCapture: event => {
        // Arco sorts on the first click. A double-click should advance only once.
        if (event.detail > 1 && event.target instanceof Element && event.target.closest(sorter)) event.stopPropagation()
      },
      onDoubleClick: event => {
        if (!(event.target instanceof Element && event.target.closest(`${sorter}, button, [role="button"]`))) cycleSort(key)
      },
      onKeyDown: event => {
        if (event.target === event.currentTarget && (event.key === 'Enter' || event.key === ' ')) {
          event.preventDefault()
          cycleSort(key)
        }
      },
    }
    return { sorter: true, sortOrder: order === 'asc' ? 'ascend' : order === 'desc' ? 'descend' : undefined, onHeaderCell: () => header }
  }

  const fieldFilter = (field: FieldColumn) => {
    switch (field.key) {
      case 'vendor': return byOptions('vendorIds', field.label, vendorOptions)
      case 'type': return byOptions('typeIds', field.label, typeOptions)
      case 'status': return byOptions('statuses', field.label, STATUS_OPTIONS)
      case 'workOrderNo':
        return itemHeaderFilter({
          label: field.label, control: 'workOrders', values: [filters.workOrders ?? '', filters.columnFilters?.ipmsSyncStatus ?? ''],
          onApply: ([text = '', syncStatus]) => changeFilters({
            workOrders: filterTerms(text).length ? text : undefined,
            columnFilters: updatedColumnFilters('ipmsSyncStatus', syncStatus),
          }),
        })
      case 'outsourceDate':
        return itemHeaderFilter({ label: field.label, control: 'range', values: filters.dateRange ?? [],
          onApply: values => changeFilters({ dateRange: values.length === 2 ? [values[0], values[1]] : undefined }) })
      case 'files': return byColumn(field.key, field.label, 'choice', FILE_OPTIONS)
      case 'customer': return byColumn(field.key, field.label, 'customer', customerOptions)
      case 'electricalHandoff': return byColumn(field.key, field.label, 'choice', BOOLEAN_OPTIONS)
      case 'quantity': return byColumn(field.key, field.label, 'number')
      case 'workOrderIssuedOn':
      case 'bomOn':
      case 'drawingReleasedOn':
      case 'originalDueDate':
      case 'latestDueDate': return byColumn(field.key, field.label, 'date')
    }
    switch (field.dataType) {
      case 'BOOLEAN': return byColumn(field.key, field.label, 'choice', BOOLEAN_OPTIONS)
      case 'SELECT': return byColumn(field.key, field.label, 'choice', field.options.map(option => ({ label: option, value: option })))
      case 'DATE': return byColumn(field.key, field.label, 'date')
      case 'NUMBER': return byColumn(field.key, field.label, 'number')
      default: return byColumn(field.key, field.label, 'text')
    }
  }
  const date = (value?: string | null) => value || '-'
  // Built-in columns by key; their titles, order and presence come from the field settings (外协清单契约 → 栏位设定).
  const builtIn: Record<string, Partial<TableColumnProps<Item>>> = {
    files: {
      width: 120, align: 'center',
      render: (_, item) => <ItemFilesPopover fileCount={item.fileCount} purgedFileCount={item.purgedFileCount}
        loadFiles={async () => (await http.get<ApiResponses['GET /outsource/items/{id}/files']>(`/outsource/items/${item.id}/files`)).data} />,
    },
    outsourceDate: { dataIndex: 'outsourceDate', width: 120 },
    status: { width: 80, align: 'center', render: (_, item) => <Tag color={STATUS_TAG[item.status]?.color}>{STATUS_TAG[item.status]?.label ?? item.status}</Tag> },
    electricalHandoff: {
      width: 150, align: 'center',
      // A vendor without the 转迅得电控 switch shows "-" (stored value untouched; 是 still shows a real handoff).
      render: (_, item) => item.electricalHandoff
        ? <Tooltip content={`签名：${item.electricalHandoffSigner ?? '-'}　时间：${fmtTime(item.electricalHandoffAt)}`}><span tabIndex={0}>是</span></Tooltip>
        : item.handoffNotOpened ? '-' : '否',
    },
    workOrderNo: {
      dataIndex: 'workOrderNo', width: 110,
      render: (_, item) => item.ipmsSyncedAt == null && !item.closed
        ? <Tooltip content="IPMS 尚无此工令资料；若长期不消失，请确认工令号是否正确" trigger={['hover', 'click']}>
          <span><span role="img" aria-label="待同步" className="outsource-files-light outsource-files-light--unsynced" />{item.workOrderNo}</span>
        </Tooltip> : item.workOrderNo,
    },
    customer: {
      dataIndex: 'customer', width: 150, ellipsis: true,
      render: (_, item) => item.customerFullName && item.customerFullName !== item.customer
        ? <Tooltip content={item.customerFullName}><span className="table-cell-text">{item.customer}</span></Tooltip> : (item.customer || '-'),
    },
    machineModel: { dataIndex: 'machineModel', width: 120, ellipsis: true },
    type: {
      width: 200, render: (_, item) => <Space size={4}>
        <span>{item.typeLabel ?? item.typeCode ?? '-'}</span>
        {MATCH_PROBLEM[item.matchState] && <Tooltip content={MATCH_PROBLEM[item.matchState]}><Tag size="small" color="orangered">不符</Tag></Tooltip>}
      </Space>,
    },
    vendor: { dataIndex: 'vendorName', width: 128, ellipsis: true },
    supervisor: { dataIndex: 'supervisor', width: 110, ellipsis: true },
    mechanicalOwner: { dataIndex: 'mechanicalOwner', width: 100, ellipsis: true },
    electricalOwner: { dataIndex: 'electricalOwner', width: 100, ellipsis: true },
    workOrderIssuedOn: { width: 120, render: (_, item) => date(item.workOrderIssuedOn) },
    bomOn: { width: 124, render: (_, item) => date(item.bomOn) },
    drawingReleasedOn: { width: 110, render: (_, item) => date(item.drawingReleasedOn) },
    originalDueDate: { width: 120, render: (_, item) => date(item.originalDueDate) },
    latestDueDate: { width: 120, render: (_, item) => <LatestDueCell item={item} /> },
    quantity: { dataIndex: 'quantity', width: 88, align: 'center' },
    remark: { dataIndex: 'remark', width: 180, ellipsis: true },
  }
  const fieldColumns: TableColumnProps<Item>[] = layout.map((field) => {
    const base: Partial<TableColumnProps<Item>> = builtIn[field.key]
      ?? { width: field.dataType === 'TEXT' ? 160 : 110, ellipsis: true, render: (_, item) => customText(field, item.customValues?.[field.key]) }
    const column: TableColumnProps<Item> = { ...base, ...fieldFilter(field), ...(isOutsourceSortable(field.key) ? sortable(field.key) : {}), key: field.key, title: field.label, fixed: field.pinned ? 'left' : undefined }
    if (field.key === 'files') return column
    // A cell that differs from what was last mailed to the vendor is yellow, as in the mail and its Excel attachment.
    // Arco takes a cell's class from what its render function returns (`props`), not from `onCell`.
    return {
      ...column,
      render: (value: unknown, item: Item, index: number) => {
        const raw = base.render ? base.render(value, item, index) : value
        const content = raw === null || raw === undefined || raw === '' ? '-' : raw
        const changed = Boolean(item.changedFields?.includes(field.key))
        const handedOff = field.key === 'electricalHandoff' && item.electricalHandoff
        if (changed && handedOff) {
          return { children: content, props: { className: 'outsource-cell-changed outsource-cell-handed-off outsource-cell-handed-off--changed' } }
        }
        if (changed) {
          return { children: content, props: { className: 'outsource-cell-changed' } }
        }
        if (handedOff) {
          return { children: content, props: { className: 'outsource-cell-handed-off' } }
        }
        return content
      },
    }
  })
  const columns: TableColumnProps<Item>[] = [
    { title: '序号', key: 'serialNo', width: 70, fixed: 'left', align: 'center',
      render: (_, __, index) => (page - 1) * pageSize + index + 1 },
    ...fieldColumns.filter((column) => column.fixed),
    ...fieldColumns.filter((column) => !column.fixed),
    {
      ...byOptions('sendStatuses', '发送状态', SEND_STATUS_OPTIONS), title: '发送状态', width: 120, align: 'center',
      render: (_, item) => <Space size={4}>
        <Tag color={SEND_TAG[item.sendStatus]?.color}>{SEND_TAG[item.sendStatus]?.label ?? item.sendStatus}</Tag>
        {item.closed && <Tag color="green">已完成</Tag>}
      </Space>,
    },
    { ...byColumn('importedBy', '导入人', 'text'), title: '导入人', dataIndex: 'importedBy', width: 100, ellipsis: true, render: (value: string | null) => value || '-' },
    { ...byColumn('importedAt', '导入时间', 'date'), ...sortable('importedAt'), title: '导入时间', width: 130, render: (_, item) => item.importedAt ? fmtTime(item.importedAt).slice(0, 16) : '-' },
    { ...byColumn('modifiedBy', '修改人', 'text'), title: '修改人', dataIndex: 'modifiedBy', width: 100, ellipsis: true, render: (value: string | null) => value || '-' },
    { ...byColumn('modifiedAt', '修改时间', 'date'), ...sortable('modifiedAt'), title: '修改时间', width: 130, render: (_, item) => item.modifiedAt ? fmtTime(item.modifiedAt).slice(0, 16) : '-' },
    {
      title: '操作', width: editable.length > 0 ? 92 : 76, align: 'center', fixed: 'right',
      render: (_, item) => <Space size={0}>
        <Tooltip content="变更履历">
          <Button type="text" size="mini" icon={<IconHistory />} aria-label={`工令 ${item.workOrderNo} 变更履历`} onClick={() => setHistory(item)} />
        </Tooltip>
        {/* Who fills which column in is set per column (栏位设定); no column of yours, no edit action. */}
        {editable.length > 0 && <Tooltip content={item.closed ? '已完成记录不可编辑' : '编辑'}>
          <Button type="text" size="mini" disabled={item.closed} icon={<IconEdit />}
            aria-label={`编辑工令 ${item.workOrderNo}`} onClick={() => setEditing(item)} />
        </Tooltip>}
      </Space>,
    },
  ]

  return <Card className="page-card page-card--table outsource-list-page">
    <h1 className="visually-hidden">外发工令</h1>
    <Tabs className="oem-vendor-tabs" aria-label="外发厂商" activeTab={severalVendors ? 'multiple' : String(singleVendorId ?? 'all')}
      onChange={key => { if (key !== 'multiple') changeFilters({ vendorIds: key === 'all' ? undefined : [Number(key)] }) }}>
      <Tabs.TabPane key="all" title="全部" />
      {severalVendors && <Tabs.TabPane key="multiple" title={`已选厂商 (${filters.vendorIds?.length})`} />}
      {vendorOptions.map(vendor => <Tabs.TabPane key={vendor.value} title={vendor.label} />)}
    </Tabs>
    <div className="page-toolbar responsive-toolbar outsource-list-toolbar">
      <Space wrap className="outsource-list-filters">
        <Input.Search allowClear placeholder="搜索工令，可粘贴多个" style={{ width: 240 }} value={searchText}
          onChange={(value) => { setSearchDraft(value); if (!value && filters.workOrders) applySearch('') }}
          onSearch={applySearch} onClear={() => applySearch('')} />
        <Checkbox checked={filters.includeClosed} onChange={(value) => changeFilters({ includeClosed: value })}>显示已完成</Checkbox>
        {canSend && <Checkbox checked={filters.sendQueue} onChange={(value) => changeFilters({ sendQueue: value })}>待发送</Checkbox>}
        {hasActiveFilters && <Button type="text" onClick={resetFilters}>重置筛选</Button>}
        {filters.sortField && <Button type="text" onClick={() => setSort()}>重置排序</Button>}
      </Space>
      <Space wrap className="outsource-list-actions">
        {syncStatus && <SyncBadge status={syncStatus} />}
        {canManage && <Button icon={<IconSync />} loading={syncing} disabled={!syncStatus?.ipmsConfigured || syncStatus.running || (selected.length > 0 && openSelected.length === 0)}
          onClick={() => void syncNow()}>{openSelected.length > 0 ? `同步所选 (${openSelected.length})` : '立即同步'}</Button>}
        {canExport && <Button icon={<IconDownload />} loading={exporting} onClick={() => void exportItems()}>导出</Button>}
        {canDateImport && <Button icon={<IconUpload />} onClick={() => setDateImportOpen(true)}>导入BOM/发图</Button>}
        {canImport && <Button type="primary" icon={<IconUpload />} onClick={() => void openImport()}>导入</Button>}
      </Space>
    </div>
    {filterTags.length > 0 && <div role="region" aria-label="已启用筛选" style={{ marginBottom: 8 }}>
      <Space wrap size={8}>
        {filterTags.map((tag) => <Tag key={tag.key} closable onClose={tag.clear}>{tag.text}</Tag>)}
      </Space>
    </div>}
    {selected.length > 0 && <div className="outsource-selection-bar" role="region" aria-label="已选记录" style={{ marginBottom: 8 }}>
      <Space wrap size={8}>
        <span>已选 {selected.length} 条（翻页后清空）</span>
        {canManage && closedSelected > 0 && <Popconfirm title={`重新开启所选 ${closedSelected} 条已完成记录？之后会恢复同步、编辑和发送。`} onOk={() => setCompletion(false)}>
          <Button>重新开启 ({closedSelected})</Button>
        </Popconfirm>}
        {canSend && openSelected.length > 0 && <Button type="primary" icon={<IconEmail />} onClick={() => setMailing(openSelected)}>发送邮件 ({openSelected.length})</Button>}
        {canSend && skipTargets.length > 0 && <Popconfirm
          title={`将所选 ${skipTargets.length} 条标记为无需通知？不会发送邮件；之后仍可随时发送。`} onOk={skipNotice}>
          <Button>无需通知 ({skipTargets.length})</Button>
        </Popconfirm>}
        {editable.length > 0 && openSelected.length > 0
          && <Button icon={<IconEdit />} onClick={() => setBatchOpen(true)}>批量修改 ({openSelected.length})</Button>}
        {canManage && openSelected.length > 0 && <Popconfirm
          title={`将所选 ${openSelected.length} 条标记为已完成？之后不再同步、修改或发送。`} onOk={() => setCompletion(true)}>
          <Button icon={<IconCheckCircle />}>标记完成</Button>
        </Popconfirm>}
        {canDelete && selected.length > 0 && (
          <DangerPopconfirm title={[
            sentSelected > 0 ? `所选含 ${sentSelected} 条已发送给厂商的记录，删除后不会通知厂商` : '',
            closedSelected > 0 ? `所选含 ${closedSelected} 条已完成记录` : '',
            `确定删除所选 ${selected.length} 条？删除后无法恢复。`,
          ].filter(Boolean).join('；')} onOk={removeSelected}>
            <Button status="danger">删除</Button>
          </DangerPopconfirm>
        )}
        <Button type="text" onClick={() => setSelected([])}>取消选择</Button>
      </Space>
    </div>}
    {error ? <LoadError message="外发工令加载失败" onRetry={() => { void loadReference().catch(() => undefined); void load() }} />
      : <ResizableTable<Item> tableId="outsource-items" className="page-table outsource-table" rowKey="id" loading={loading} data={items} columns={columns}
        rowClassName={(item) => [item.status === 'PAUSED' ? 'outsource-row--paused' : item.status === 'CANCELLED' ? 'outsource-row--cancelled' : 'outsource-row--normal',
          item.closed ? 'outsource-row--closed' : ''].filter(Boolean).join(' ')}
        onChange={(_, sorter, __, extra) => {
          if (extra.action !== 'sort') return
          const one = Array.isArray(sorter) ? sorter[0] : sorter
          const key = one?.direction && typeof one.field === 'string' ? one.field : undefined
          setSort(key, key ? (one.direction === 'ascend' ? 'asc' : 'desc') : undefined)
        }}
        rowSelection={canManage || canDelete || canSend || editable.length > 0 ? {
          type: 'checkbox', selectedRowKeys: selected, onChange: (keys) => setSelected(keys as number[]),
        } : undefined}
        noDataElement={loading ? <span /> : <Empty description={hasActiveFilters
          ? <Space direction="vertical" align="center"><span>没有符合筛选条件的工令</span><Button onClick={resetFilters}>清除筛选</Button></Space>
          : '暂无外发工令'} />}
        scroll={{ x: 2350, y: 'var(--page-table-scroll-y)' }}
        pagination={{
          current: page, pageSize, total, onChange: (next, size) => { setSelected([]); setPage(size === pageSize ? next : 1); setPageSize(size) },
        }} />}
    <ItemHistoryDrawer item={history} onClose={() => setHistory(null)} />
    <EditDialog item={editing} vendors={vendors} types={types} fields={editable} onClose={() => setEditing(null)}
      onSaved={async () => { const ids = editing ? [editing.id] : []; setEditing(null); await load(); offerMail(ids) }} />
    <BatchDialog visible={batchOpen} items={openSelectedItems} vendors={vendors} types={types} fields={editable} onClose={() => setBatchOpen(false)}
      onSaved={async () => { const ids = openSelectedItems.map((item) => item.id); setBatchOpen(false); await load(); offerMail(ids) }} />
    <SendMailDialog itemIds={mailing} onClose={() => setMailing(null)}
      onSent={() => { setMailing(null); setSelected([]); void load() }} />
    <ExcelImportDialog<ImportRow> visible={importOpen} title="导入外发工令" templateName="外发工令导入模板.xlsx"
      requiredHeaders={ITEM_IMPORT_HEADERS} optionalHeaders={importTemplate.optionalHeaders} matchHeadersByName
      templateSheets={importTemplate.sheets} previewFields={importTemplate.columns.filter(column => column.key !== 'workOrderNo')}
      maxRows={500} keyTitle="工令" updateExisting
      notice={<>外发日期、工令、外发类型和外发厂商必填。相同工令按预览更新，空白可选栏位保留原值；文件内重复工令会跳过。客户、机型等资料优先取 IPMS，缺值时采用 Excel。填写权限见模板「说明」。最多 500 行。</>}
      prepare={prepareImport} commit={commitImport}
      onImported={() => { void load() }} onClose={() => setImportOpen(false)} />
    <ExcelImportDialog<DateImportRow> visible={dateImportOpen} title="导入BOM时间与发图" templateName="BOM时间与发图导入模板.xlsx"
      requiredHeaders={DATE_IMPORT_HEADERS} templateSheets={DATE_IMPORT_WORKBOOK} maxRows={500} keyTitle="工令"
      notice={<>按工令更新外发工令中的 BOM时间 和发图，空白单元格保留原值。清单中没有的工令和已完成的记录会跳过。最多 500 行。</>}
      prepare={prepareDateImport} commit={commitDateImport}
      onImported={() => { void load() }} onClose={() => setDateImportOpen(false)} />
  </Card>
}

/** Vendors the chosen type allows; the item's current vendor stays selectable while its type is unchanged. */
function vendorOptions(vendors: Vendor[], types: OutsourceType[], item: Item, typeId: number | undefined) {
  const type = types.find((candidate) => candidate.id === typeId)
  return vendors.filter((vendor) => (vendor.id === item.vendorId && typeId === item.typeId)
    || (vendor.status === 'ACTIVE' && type?.vendorIds.includes(vendor.id)))
    .map((vendor) => ({ label: vendor.status === 'ACTIVE' ? vendor.name : `${vendor.name}（已停用）`, value: vendor.id }))
}

const typeOptions = (types: OutsourceType[]) => types.filter((type) => type.status === 'ACTIVE')
  .map((type) => ({ label: `${type.code}【${type.name}】`, value: type.id }))

/** The input of a custom field, by its type; `undefined` means empty. */
function CustomInput({ field, value, onChange, placeholder }: {
  field: FieldColumn; value?: string; onChange?: (value: string | undefined) => void; placeholder?: string
}) {
  const label = field.label
  if (field.dataType === 'BOOLEAN') return <Select aria-label={label} allowClear placeholder={placeholder} value={value} onChange={onChange} options={BOOLEAN_OPTIONS} />
  if (field.dataType === 'SELECT') return <Select aria-label={label} allowClear placeholder={placeholder} value={value} onChange={onChange}
    options={field.options.map((option) => ({ label: option, value: option }))} />
  if (field.dataType === 'DATE') return <SmartDatePicker aria-label={label} style={{ width: '100%' }} placeholder={placeholder} value={value}
    onChange={(next) => onChange?.(next || undefined)} />
  return <Input aria-label={label} placeholder={placeholder} value={value} maxLength={field.dataType === 'NUMBER' ? 32 : 500}
    onChange={(next) => onChange?.(next || undefined)} />
}

const isCustom = (field: FieldColumn) => field.category === 'CUSTOM'

function EditDialog({ item, vendors, types, fields, onClose, onSaved }: {
  item: Item | null; vendors: Vendor[]; types: OutsourceType[]; fields: FieldColumn[]; onClose: () => void; onSaved: () => Promise<void>
}) {
  const [form] = Form.useForm()
  const [saving, setSaving] = useState(false)
  const confirmClose = useDiscardGuard(form)
  const selectedTypeId = Form.useWatch('typeId', form) as number | undefined
  // Only the columns this account may fill in are offered; the others are sent back unchanged.
  const can = (key: string) => fields.some((field) => field.key === key)
  const custom = useMemo(() => fields.filter(isCustom), [fields])
  useEffect(() => {
    if (item) form.resetFields()
    if (item) form.setFieldsValue({
      vendorId: item.vendorId, typeId: item.typeId ?? undefined, status: item.status, remark: item.remark ?? '',
      ...Object.fromEntries(custom.map((field) => [`custom.${field.key}`, item.customValues?.[field.key] ?? undefined])),
    })
  }, [item, form, custom])
  const save = async () => {
    if (!item || saving) return
    const values = await form.validate().catch(() => null)
    if (!values) return
    setSaving(true)
    try {
      await http.put<ApiResponses['PUT /outsource/items/{id}']>(`/outsource/items/${item.id}`, {
        vendorId: can('vendor') ? values.vendorId : item.vendorId,
        typeId: can('type') ? values.typeId : undefined,
        status: can('status') ? values.status : item.status,
        remark: can('remark') ? values.remark?.trim() ?? '' : item.remark ?? '',
        values: custom.length > 0 ? Object.fromEntries(custom.map((field) => [field.key, values.custom?.[field.key] ?? ''])) : undefined,
        expectedUpdatedAt: item.updatedAt,
      })
      Message.success('已保存'); await onSaved()
    } catch { /* 统一请求层提示，保留输入 */ } finally { setSaving(false) }
  }
  return <Modal className="form-dialog" title={item ? `编辑工令 ${item.workOrderNo}` : '编辑'} visible={item !== null} onOk={() => void save()}
    onCancel={() => { if (!saving) confirmClose(onClose) }} confirmLoading={saving} closable={!saving} maskClosable={!saving} escToExit={!saving}
    cancelButtonProps={{ disabled: saving }} okText="保存" cancelText="取消" unmountOnExit>
    <Form form={form} layout="vertical" disabled={saving} onSubmit={() => void save()}>
      {can('type') && <Form.Item field="typeId" label="外发类型" rules={[{ required: true, message: '请选择外发类型' }]}
        extra={item && item.typeId == null ? '当前外发类型不在字典中，请重新选择' : undefined}>
        <Select aria-label="外发类型" options={typeOptions(types)}
          onChange={(value: number) => {
            const allowed = types.find((type) => type.id === value)?.vendorIds ?? []
            const vendorId = form.getFieldValue('vendorId') as number | undefined
            if (vendorId !== undefined && !(item && value === item.typeId) && !allowed.includes(vendorId)) form.setFieldValue('vendorId', undefined)
          }} />
      </Form.Item>}
      {can('vendor') && <Form.Item field="vendorId" label="外发厂商" rules={[{ required: true, message: '请选择外发厂商' }]}>
        <Select aria-label="外发厂商" disabled={!item || (can('type') && selectedTypeId === undefined)}
          options={item ? vendorOptions(vendors, types, item, can('type') ? selectedTypeId : item.typeId ?? undefined) : []} />
      </Form.Item>}
      {can('status') && <Form.Item field="status" label="状态" rules={[{ required: true, message: '请选择状态' }]}><Select options={STATUS_OPTIONS} /></Form.Item>}
      {can('remark') && <Form.Item field="remark" label="备注" rules={[{ maxLength: 500, message: '备注最多 500 个字符' }]}>
        <Input.TextArea autoSize={{ minRows: 2, maxRows: 5 }} maxLength={500} />
      </Form.Item>}
      {custom.map((field) => <Form.Item key={field.key} field={`custom.${field.key}`} label={field.label}>
        <CustomInput field={field} />
      </Form.Item>)}
      <EnterSubmit />
    </Form>
  </Modal>
}

function BatchDialog({ visible, items, vendors, types, fields, onClose, onSaved }: {
  visible: boolean; items: Item[]; vendors: Vendor[]; types: OutsourceType[]; fields: FieldColumn[]; onClose: () => void; onSaved: () => Promise<void>
}) {
  const [vendorId, setVendorId] = useState<number>()
  const [typeId, setTypeId] = useState<number>()
  const [status, setStatus] = useState<string>()
  const [changeRemark, setChangeRemark] = useState(false)
  const [remark, setRemark] = useState('')
  const [customValues, setCustomValues] = useState<Record<string, string | undefined>>({})
  const [saving, setSaving] = useState(false)
  const can = (key: string) => fields.some((field) => field.key === key)
  const custom = fields.filter(isCustom)
  const reset = () => { setVendorId(undefined); setTypeId(undefined); setStatus(undefined); setChangeRemark(false); setRemark(''); setCustomValues({}) }
  const changedCustom = Object.entries(customValues).filter(([, value]) => value !== undefined)
  const nothing = vendorId === undefined && typeId === undefined && !status && !changeRemark && changedCustom.length === 0
  const save = async () => {
    if (saving || nothing) return
    setSaving(true)
    try {
      await http.put<ApiResponses['PUT /outsource/items/batch']>('/outsource/items/batch', {
        items: items.map((item) => ({ id: item.id, expectedUpdatedAt: item.updatedAt })),
        vendorId, typeId, status, remark: changeRemark ? remark.trim() : undefined,
        values: changedCustom.length > 0 ? Object.fromEntries(changedCustom) : undefined,
      })
      Message.success(`已修改 ${items.length} 条记录`); reset(); await onSaved()
    } catch { /* 统一请求层提示，保留输入 */ } finally { setSaving(false) }
  }
  return <Modal className="form-dialog" title={`批量修改 ${items.length} 条记录`} visible={visible} onOk={() => void save()}
    okButtonProps={{ disabled: nothing }} cancelButtonProps={{ disabled: saving }}
    onCancel={() => { if (!saving) confirmDiscard(!nothing, () => { reset(); onClose() }) }} confirmLoading={saving} closable={!saving} maskClosable={!saving} escToExit={!saving}
    okText="保存" cancelText="取消" unmountOnExit>
    <Form layout="vertical" disabled={saving} onSubmit={() => void save()}>
      {can('type') && <Form.Item label="外发类型"><Select aria-label="外发类型" allowClear placeholder="不修改" value={typeId}
        onChange={(value: number | undefined) => {
          setTypeId(value)
          if (value !== undefined && vendorId !== undefined) {
            const allowed = types.find((type) => type.id === value)?.vendorIds ?? []
            if (!allowed.includes(vendorId)) setVendorId(undefined)
          }
        }}
        options={typeOptions(types)} /></Form.Item>}
      {can('vendor') && <Form.Item label="外发厂商"><Select aria-label="外发厂商" allowClear placeholder="不修改" value={vendorId} onChange={setVendorId}
        options={vendors.filter((vendor) => vendor.status === 'ACTIVE' && (typeId === undefined || (types.find((type) => type.id === typeId)?.vendorIds ?? []).includes(vendor.id)))
          .map((vendor) => ({ label: vendor.name, value: vendor.id }))} /></Form.Item>}
      {can('status') && <Form.Item label="状态"><Select allowClear placeholder="不修改" value={status} onChange={setStatus} options={STATUS_OPTIONS} /></Form.Item>}
      {can('remark') && <Form.Item label={<Checkbox checked={changeRemark} onChange={setChangeRemark}>修改备注</Checkbox>}>
        <Input.TextArea aria-label="备注" disabled={!changeRemark} value={remark} onChange={setRemark} maxLength={500} autoSize={{ minRows: 2, maxRows: 4 }} />
      </Form.Item>}
      {custom.map((field) => <Form.Item key={field.key} label={field.label}>
        <CustomInput field={field} placeholder="不修改" value={customValues[field.key]}
          onChange={(value) => setCustomValues((current) => ({ ...current, [field.key]: value }))} />
      </Form.Item>)}
      <EnterSubmit />
    </Form>
  </Modal>
}

/** MM-DD HH:mm in the viewer's time zone, like other timestamps in the app. */
const formatTime = (value?: string | null) => value ? fmtTime(value).slice(5, 16) : ''

/** Last IPMS sync at a glance; a failure after the last success turns it red with the reason on hover. */
function SyncBadge({ status }: { status: SyncStatus }) {
  if (!status.ipmsConfigured) return <Tag color="gray">IPMS 未设定</Tag>
  if (status.running) return <Tag color="arcoblue">IPMS 同步中</Tag>
  const failed = Boolean(status.lastError) && (!status.lastSuccessAt || (status.lastFinishedAt ?? '') > status.lastSuccessAt)
  if (failed) return <Tooltip content={status.lastError}><Tag color="red">IPMS 同步失败 {formatTime(status.lastFinishedAt)}</Tag></Tooltip>
  return status.lastSuccessAt ? <Tag>IPMS 同步 {formatTime(status.lastSuccessAt)}</Tag> : <Tag color="gray">IPMS 尚未同步</Tag>
}
