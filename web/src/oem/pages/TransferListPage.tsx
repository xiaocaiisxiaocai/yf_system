import { useEllipsisTitle } from '../../components/useEllipsisTitle'
import { useCallback, useMemo, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Alert, Button, Card, Checkbox, Empty, Input, Message, Radio, Select, Space, Table, Tabs, Tooltip, TreeSelect } from '@arco-design/web-react'
import { IconDownload, IconEye, IconSearch, IconUpload } from '@arco-design/web-react/icon'
import { Link, useNavigate } from 'react-router-dom'
import { useUrlFlag, useUrlNumber, useUrlOneOf, useUrlOptional, useUrlString } from '../../hooks/useUrlStates'
import ResponsiveFilters from '../../components/ResponsiveFilters'
import { fmtSize, fmtTime } from '../../api/types'
import { oemRequestError } from '../api/requestError'
import { isQuietRequestError } from '../../api/quietRequest'
import { waitOutRateLimit } from '../../utils/waitOutRateLimit'
import type { DepartmentNode, TransferFile, TransferSummary } from '../api/types'
import { downloadOemFile } from '../components/downloadOemFile'
import OemFilePreview from '../components/OemFilePreview'
import { actionSlots } from '../../components/ActionSlots'
import { ApprovalTag, LifecycleTag, ValidationTag } from '../components/StatusTags'
import { LIFECYCLE_OPTIONS } from '../components/statusLabels'
import Counterpart from '../components/Counterpart'
import { useCan, useOem } from '../OemContext'
import { ColumnResizeProvider } from '../../components/columnResize'
import { type ColumnLayoutSpec } from '../../components/tableColumnLayout'
import { useAdjustableColumns } from '../../components/useAdjustableColumns'
import { useClampPage } from '../../hooks/useClampPage'
import { SmartRangePicker } from '../../components/SmartDatePicker'
import { DEFAULT_PAGE_SIZE, TABLE_PAGINATION } from '../../components/tablePagination'
import { canPreview } from '../components/oemPreview'
import CreateTransferModal from '../components/CreateTransferModal'
import DownloadPicker from '../components/DownloadPicker'

const OEM_TRANSFER_COLUMNS: readonly ColumnLayoutSpec[] = [
  { key: 'title', title: '文件', defaultWidth: 240, minWidth: 140, locked: true },
  { key: 'workOrderNo', title: '工令', defaultWidth: 110, minWidth: 80 },
  // 往来对象：内部看到厂商名称，厂商门户看到“SAA”；箭头和动词表示发出或收到。
  { key: 'counterpart', title: '往来厂商', defaultWidth: 240, minWidth: 140 },
  { key: 'sender', title: '发送人', defaultWidth: 104, minWidth: 88 },
  { key: 'status', title: '状态', defaultWidth: 180, minWidth: 140 },
  { key: 'files', title: '附件', defaultWidth: 120, minWidth: 96 },
  { key: 'purgeDueAt', title: '到期时间', defaultWidth: 170, minWidth: 140 },
  { key: 'sentAt', title: '提交时间', defaultWidth: 170, minWidth: 140 },
  { key: 'actions', title: '操作', defaultWidth: 176, minWidth: 160, locked: true },
]
// 厂商门户里往来对象总是“SAA”，列名不写“厂商”。
const PORTAL_TRANSFER_COLUMNS: readonly ColumnLayoutSpec[] = OEM_TRANSFER_COLUMNS
  .map((spec) => spec.key === 'counterpart' ? { ...spec, title: '往来' } : spec)

/** 日期选择器给出本地日期（YYYY-MM-DD）；转成本地当天 0 点的时刻，止日取次日 0 点（不含）。 */
function dayStart(day: string, offsetDays = 0) {
  const date = new Date(`${day}T00:00:00`)
  date.setDate(date.getDate() + offsetDays)
  return date.toISOString()
}

// 停用的组织仍可选（用于查历史），但要标出来，和组织架构页的“停用”一致。
function organizationTree(nodes: DepartmentNode[]): { key: string; value: string; title: string; children: ReturnType<typeof organizationTree> }[] {
  return nodes.map(node => ({
    key: String(node.id),
    value: String(node.id),
    title: node.status === 'DISABLED' ? `${node.name}（已停用）` : node.name,
    children: organizationTree(node.children),
  }))
}

function hasDepartment(nodes: DepartmentNode[], id: number): boolean {
  return nodes.some(node => node.id === id || hasDepartment(node.children, id))
}

const EMPTY_SELECTION: (string | number)[] = []
// Arco 自动加在最左边的勾选列宽度，要计入表格总宽，否则中等屏幕会多出横向滚动条。
const SELECTION_COLUMN_WIDTH = 40

export default function TransferListPage() {
  const { api, realm, base, queryScope, userId } = useOem()
  const can = useCan()
  const navigate = useNavigate()
  // 筛选和页码都放在网址里：刷新或从详情返回后保持原样。
  const [page, setPage] = useUrlNumber('page', 1)
  const [pageSize, setPageSize] = useUrlNumber('pageSize', DEFAULT_PAGE_SIZE)
  const [direction, setDirection] = useUrlString('direction')
  // 厂商页签使用 ?companyId=，刷新或直接打开地址时保留筛选。
  const [companyRaw, setCompanyRaw] = useUrlOptional('companyId')
  const companyParam = Number(companyRaw)
  const companyId = realm === 'internal' && Number.isSafeInteger(companyParam) && companyParam > 0 ? companyParam : undefined
  const [departmentRaw, setDepartmentRaw] = useUrlOptional('departmentId')
  const departmentParam = Number(departmentRaw)
  const departmentId = realm === 'internal' && Number.isSafeInteger(departmentParam) && departmentParam > 0 ? departmentParam : undefined
  const changeDepartment = (value: string | undefined) => {
    setDepartmentRaw(value)
    setPage(1)
  }
  const changeCompany = (value: number | undefined) => {
    setCompanyRaw(value ? String(value) : undefined)
    setPage(1)
  }
  const [status, setStatus] = useUrlOptional('status')
  const [keyword, setKeyword] = useUrlString('q')
  const [searchText, setSearchText] = useState(keyword)
  const [mine, setMine] = useUrlFlag('mine')
  const [toMe, setToMe] = useUrlFlag('toMe')
  const [scope, setScope] = useUrlOneOf('scope', ['latest', 'purged'] as const)
  const [sender, setSender] = useUrlString('sender')
  const [senderDraft, setSenderDraft] = useState(sender)
  const [sentFrom, setSentFrom] = useUrlOptional('from')
  const [sentTo, setSentTo] = useUrlOptional('to')
  const sentRange = useMemo<[string, string] | undefined>(() => (sentFrom && sentTo ? [sentFrom, sentTo] : undefined), [sentFrom, sentTo])
  const setSentRange = (value: [string, string] | undefined) => { setSentFrom(value?.[0]); setSentTo(value?.[1]) }
  const hasActiveFilters = Boolean(direction || status || keyword || searchText || departmentId || sentRange || mine || toMe || sender)
  const resetFilters = () => {
    setDirection('')
    setStatus(undefined)
    setSearchText('')
    setKeyword('')
    if (departmentId) changeDepartment(undefined)
    setSentRange(undefined)
    setMine(false)
    setToMe(false)
    setSenderDraft('')
    setSender('')
    setPage(1)
  }
  const [creating, setCreating] = useState(false)
  const [downloadingId, setDownloadingId] = useState<number | null>(null)
  const [busyAction, setBusyAction] = useState<'download' | 'preview'>('download')
  // 勾选只跨页保留；换了筛选条件后，上一个视图里的行不再可见，也不该被批量下载带上，
  // 所以勾选记着它属于哪一组筛选条件，条件变了就视为空。
  const filterKey = JSON.stringify([scope, direction, status, keyword, mine, toMe, companyId, sender, sentRange, departmentId])
  const [selection, setSelection] = useState<{ key: string; ids: (string | number)[] }>({ key: '', ids: [] })
  const selectedIds = selection.key === filterKey ? selection.ids : EMPTY_SELECTION
  const setSelectedIds = (ids: (string | number)[]) => setSelection({ key: filterKey, ids })
  const [batching, setBatching] = useState(false)
  const [batchProgress, setBatchProgress] = useState('')
  const [picking, setPicking] = useState<{ title: string; files: TransferFile[] } | null>(null)
  const [previewing, setPreviewing] = useState<TransferFile | null>(null)
  const tableHostRef = useRef<HTMLDivElement>(null)
  useEllipsisTitle(tableHostRef)

  const transfers = useQuery({
    queryKey: ['oem', ...queryScope, 'transfers', { page, pageSize, direction, status, keyword, mine, toMe, companyId, scope, sender, sentRange, departmentId }],
    queryFn: () => api.listTransfers({
      page, pageSize, direction: direction || undefined, status, keyword: keyword || undefined, mine, toMe, companyId, scope,
      sender: sender || undefined,
      departmentId,
      sentFrom: sentRange ? dayStart(sentRange[0]) : undefined,
      sentTo: sentRange ? dayStart(sentRange[1], 1) : undefined,
    }),
  })
  const companyOptions = useQuery({
    queryKey: ['oem', ...queryScope, 'company-options'],
    queryFn: () => api.companyOptions(),
    enabled: realm === 'internal',
    retry: false,
  })
  const departments = useQuery({
    queryKey: ['oem', ...queryScope, 'department-options'],
    queryFn: () => api.departments(),
    enabled: realm === 'internal',
    retry: false,
  })
  // 地址里的组织已不存在时补一个说明项，避免下拉框只显示一串编号（列表此时为空）。
  const departmentOptions = useMemo(() => {
    const tree = organizationTree(departments.data ?? [])
    if (!departmentId || !departments.data || hasDepartment(departments.data, departmentId)) return tree
    return [...tree, { key: String(departmentId), value: String(departmentId), title: `组织 #${departmentId}（已不存在）`, children: [] }]
  }, [departments.data, departmentId])
  const rows: TransferSummary[] = transfers.data?.list ?? []
  // 删除、筛选后总页数变少时退回最后一页，避免停在空白页上。
  useClampPage(page, pageSize, setPage, transfers.isSuccess ? transfers.data : undefined)
  // 选项只含启用的厂商；地址指定已停用厂商时，从列表补上厂商名。
  const companyFilterOptions = useMemo(() => {
    const options = companyOptions.data ?? []
    if (!companyId || options.some((company) => company.id === companyId)) return options
    const name = transfers.data?.list.find((row) => row.companyId === companyId)?.companyName ?? `厂商 #${companyId}`
    return [...options, { id: companyId, name, canReceive: false }]
  }, [companyId, companyOptions.data, transfers.data])
  const total = transfers.data?.total ?? 0
  // The row count can be stale; the detail's per-file flags decide what is offered. One file acts at once;
  // several open a picker with preview and download per file.
  const openRow = useCallback(async (row: TransferSummary, action: 'download' | 'preview') => {
    setBusyAction(action)
    setDownloadingId(row.id)
    try {
      const detail = await api.transfer(row.id)
      const files = detail.files.filter((file) => file.downloadable || canPreview(file))
      if (!files.some((file) => action === 'download' ? file.downloadable : canPreview(file))) {
        Message.warning(action === 'download' ? '文件已不可下载' : '文件已不可预览')
        void transfers.refetch()
      } else if (files.length > 1) {
        setPicking({ title: detail.summary.title, files })
      } else if (action === 'download') {
        await downloadOemFile(api, files[0].id)
      } else {
        setPreviewing(files[0])
      }
    } catch {
      // The HTTP client already shows the reason.
    } finally {
      setDownloadingId(null)
    }
  }, [api, transfers])
  // Batch download: every downloadable file of the ticked transfers, one after another (a single archive of large engineering files would not fit in memory).
  const downloadSelected = useCallback(async () => {
    setBatching(true)
    try {
      const files: TransferFile[] = []
      for (const [index, id] of selectedIds.entries()) {
        setBatchProgress(`读取 ${index + 1}/${selectedIds.length}`)
        const detail = await api.transfer(Number(id))
        files.push(...detail.files.filter((file) => file.downloadable))
      }
      if (files.length === 0) {
        Message.warning('所选传递单没有可下载的文件')
        return
      }
      for (const [index, file] of files.entries()) {
        if (index > 0) await new Promise((resolve) => setTimeout(resolve, 600))
        setBatchProgress(`下载 ${index + 1}/${files.length}`)
        try {
          await waitOutRateLimit(() => downloadOemFile(api, file.id, { quietNetworkError: true }),
            () => setBatchProgress(`${index + 1}/${files.length} 稍后继续`))
        } catch (error) {
          if (isQuietRequestError(error)) Message.error(oemRequestError(error, '下载失败，请稍后重试'))
          // 中途失败时说清楚已经开始了几个，免得重新下载时重复。
          if (index > 0) Message.warning(`已开始下载 ${index} 个，第 ${index + 1} 个失败，其余未下载`)
          throw error
        }
      }
      Message.success(`已开始下载 ${files.length} 个文件`)
      setSelection({ key: '', ids: [] })
    } catch {
      // The HTTP client already shows the reason.
    } finally {
      setBatching(false)
      setBatchProgress('')
    }
  }, [api, selectedIds])
  const transferColumns = useMemo(() => [
    {
      key: 'title', title: '文件', dataIndex: 'title', align: 'left' as const, ellipsis: true,
      render: (value: string, row: TransferSummary) => (
        <Link className="table-link" to={`${base}/transfers/${row.id}`} title={value} onClick={(event) => event.stopPropagation()}>{value}</Link>
      ),
    },
    { key: 'workOrderNo', title: '工令', dataIndex: 'workOrderNo', ellipsis: true, render: (value?: string | null) => value || '-' },
    {
      key: 'counterpart', title: realm === 'internal' ? '往来厂商' : '往来', align: 'left' as const,
      render: (_: unknown, row: TransferSummary) => <Counterpart direction={row.direction} companyName={row.companyName} recipientNames={row.recipientNames}
        senderName={row.sender.realm === 'internal' ? row.sender.realName : undefined} realm={realm} />,
    },
    // A vendor-sent transfer shows the contact who signed it, with the shared login in brackets (as in Robot).
    {
      key: 'sender', title: '发送人',
      render: (_: unknown, row: TransferSummary) => row.signerName ? `${row.signerName}（${row.sender.realName}）` : row.sender.realName,
      filteredValue: sender ? [sender] : [],
      filterIcon: <IconSearch />,
      filterDropdown: ({ confirm }: { confirm?: Function }) => (
        <div className="oem-sender-filter" style={{ padding: 8 }}>
          <Input.Search allowClear autoFocus aria-label="筛选发送人" placeholder="输入发送人姓名或账号" value={senderDraft} style={{ width: 200 }}
            onChange={(value) => { setSenderDraft(value); if (!value) { setSender(''); setPage(1) } }}
            onSearch={(value) => { const next = value.trim(); setSenderDraft(next); setSender(next); setPage(1); confirm?.() }}
            onClear={() => { setSenderDraft(''); setSender(''); setPage(1); confirm?.() }} />
        </div>
      ),
    },
    {
      key: 'status', title: '状态',
      render: (_: unknown, row: TransferSummary) => (
        <Space size={4} wrap>
          <LifecycleTag value={row.lifecycleStatus} />
          {row.direction === 'INTERNAL_TO_OEM' && row.lifecycleStatus === 'SEALED' && <ApprovalTag value={row.approvalStatus} />}
          {row.lifecycleStatus === 'SEALED' && row.validationSummary !== 'VALID' && <ValidationTag value={row.validationSummary} />}
        </Space>
      ),
    },
    { key: 'files', title: '附件', render: (_: unknown, row: TransferSummary) => `${row.fileCount} 个 / ${fmtSize(row.totalBytes)}` },
    { key: 'purgeDueAt', title: '到期时间', render: (_: unknown, row: TransferSummary) => (row.purgeDueAt ? fmtTime(row.purgeDueAt) : '-') },
    { key: 'sentAt', title: '提交时间', render: (_: unknown, row: TransferSummary) => (row.sentAt ? fmtTime(row.sentAt) : '-') },
    {
      key: 'actions', title: '操作', fixed: 'right' as const,
      render: (_: unknown, row: TransferSummary) => {
        const previewDisabled = row.previewableCount === 0 || (downloadingId !== null && downloadingId !== row.id)
        const previewReason = row.previewableCount === 0
          ? '当前没有可预览的文件'
          : '正在处理其他文件，请稍候'
        const downloadDisabled = row.downloadableCount === 0 || (downloadingId !== null && downloadingId !== row.id)
        const downloadReason = row.downloadableCount === 0
          ? '当前没有可下载的文件'
          : '正在处理其他文件，请稍候'
        const previewBtn = (
          <Button size="mini" icon={<IconEye />} aria-label={`预览 ${row.title}`}
            loading={downloadingId === row.id && busyAction === 'preview'} disabled={previewDisabled}
            onClick={() => void openRow(row, 'preview')}>预览</Button>
        )
        const downloadBtn = (
          <Button size="mini" icon={<IconDownload />} aria-label={`下载 ${row.title}`}
            loading={downloadingId === row.id && busyAction === 'download'}
            disabled={downloadDisabled}
            onClick={() => void openRow(row, 'download')}>下载</Button>
        )
        return (
          <div className="oem-row-actions" role="presentation" onClick={(event) => event.stopPropagation()}>
            {/* Every row shows both buttons; one that cannot be used is greyed out, so the column lines up. */}
            {actionSlots([
              <Tooltip key="preview" content={previewReason} disabled={!previewDisabled} trigger={['hover', 'click']}>{previewBtn}</Tooltip>,
              <Tooltip key="download" content={downloadReason} disabled={!downloadDisabled} trigger={['hover', 'click']}>{downloadBtn}</Tooltip>,
            ], 'oem-file')}
          </div>
        )
      },
    },
  ], [base, realm, downloadingId, busyAction, openRow, sender, senderDraft, setPage, setSender])
  const tableId = realm === 'oem' ? 'oem-portal-transfers' : 'oem-transfers'
  const columnSpecs = realm === 'internal' ? OEM_TRANSFER_COLUMNS : PORTAL_TRANSFER_COLUMNS
  const table = useAdjustableColumns(tableId, userId, columnSpecs, transferColumns, 'title', tableHostRef, true, false, SELECTION_COLUMN_WIDTH)

  return (
    <Card
      className="page-card page-card--table"
      title={<h1 className="visually-hidden">文件传递单</h1>}
    >
      {realm === 'internal' && (
        // 一个厂商一个页签；“全部”包含所有厂商（含已停用厂商的历史记录）。
        <Tabs className="oem-vendor-tabs" aria-label="往来厂商" activeTab={companyId ? String(companyId) : 'all'}
          onChange={(key) => changeCompany(key === 'all' ? undefined : Number(key))}>
          <Tabs.TabPane key="all" title="全部" />
          {companyFilterOptions.map((company) => <Tabs.TabPane key={String(company.id)} title={company.name} />)}
        </Tabs>
      )}
      <div className="oem-scope-bar">
        <Tabs className="oem-scope-tabs" type="capsule" aria-label="传递单范围" activeTab={scope}
          onChange={(key) => { setScope(key as 'latest' | 'purged'); setPage(1) }}>
          <Tabs.TabPane key="latest" title="最新" />
          <Tabs.TabPane key="purged" title="历史（已删除）" />
        </Tabs>
        {can.createTransfer && <Button type="primary" icon={<IconUpload />} onClick={() => setCreating(true)}>发送文件</Button>}
      </div>
      <div className="page-toolbar responsive-toolbar">
        <ResponsiveFilters active={hasActiveFilters} primary={(
          <Input.Search
            allowClear
            placeholder={realm === 'internal' ? '搜索文件或厂商' : '搜索传递记录'}
            style={{ width: 220 }}
            value={searchText}
            onChange={(value) => { setSearchText(value); if (!value) { setKeyword(''); setPage(1) } }}
            onSearch={(value) => { setSearchText(value); setKeyword(value); setPage(1) }}
            onClear={() => { setSearchText(''); setKeyword(''); setPage(1) }}
          />
        )}>
          {realm === 'internal' && (
            <Radio.Group type="button" value={direction} onChange={(value) => { setDirection(value); setPage(1) }}>
              <Radio value="">全部</Radio>
              <Radio value="INTERNAL_TO_OEM">SAA发出</Radio>
              <Radio value="OEM_TO_INTERNAL">ODM/OEMA 发来</Radio>
            </Radio.Group>
          )}
          <Select allowClear aria-label="状态" placeholder="状态" style={{ width: 140 }} value={status} options={LIFECYCLE_OPTIONS}
            onChange={(value) => { setStatus(value); setPage(1) }} />
          {realm === 'internal' && <TreeSelect
            allowClear showSearch aria-label="发送人组织" placeholder="发送人组织" style={{ width: 190 }}
            treeData={departmentOptions} loading={departments.isFetching}
            filterTreeNode={(input, node) => String(node.props.title ?? '').toLowerCase().includes(input.trim().toLowerCase())}
            value={departmentId ? String(departmentId) : undefined}
            onChange={changeDepartment}
          />}
          <SmartRangePicker aria-label="提交时间" style={{ width: 240 }} placeholder={['提交时间起', '提交时间止']}
            value={sentRange}
            onChange={(value) => { setSentRange(value?.length === 2 ? [value[0], value[1]] : undefined); setPage(1) }} />
          <Checkbox checked={mine} onChange={(value) => {
            setMine(value)
            if (value) setToMe(false)
            setPage(1)
          }}>只看我发送的</Checkbox>
          {realm === 'internal' && (
            <Checkbox checked={toMe} onChange={(value) => {
              setToMe(value)
              if (value) setMine(false)
              setPage(1)
            }}>只看发给我的</Checkbox>
          )}
          {hasActiveFilters && (
            <Button onClick={resetFilters}>重置筛选</Button>
          )}
        </ResponsiveFilters>
        <Space wrap>
          <Button icon={<IconDownload />} disabled={selectedIds.length === 0} loading={batching} onClick={() => void downloadSelected()}>
            {batching && batchProgress ? `批量下载 ${batchProgress}` : `批量下载${selectedIds.length > 0 ? `（${selectedIds.length}）` : ''}`}
          </Button>
        </Space>
      </div>
      {realm === 'internal' && departments.isError && (
        <Alert type="error" style={{ marginBottom: 12 }} content="发送人组织加载失败，请重试"
          action={<Button size="small" loading={departments.isFetching} onClick={() => void departments.refetch()}>重新加载组织</Button>} />
      )}
      {transfers.isError && (
        <Alert type="error" style={{ marginBottom: 12 }}
          content={oemRequestError(transfers.error, '传递单列表加载失败，请重试')}
          action={<Button size="small" loading={transfers.isFetching} onClick={() => void transfers.refetch()}>重试</Button>} />
      )}
      <ColumnResizeProvider actions={table.actions} picker={table.picker}>
        <div ref={tableHostRef} className={`${table.hostClassName} page-table-host`}>
          <Table
            className={`page-table ${table.tableClassName}`}
            rowKey="id"
            scroll={{ x: table.scrollX + SELECTION_COLUMN_WIDTH, y: 'var(--page-table-scroll-y)' }}
            loading={transfers.isPending || transfers.isFetching}
            data={rows}
            noDataElement={transfers.isPending || transfers.isFetching ? <span /> : (
              <Empty description={hasActiveFilters
                ? <Space direction="vertical" align="center"><span>没有符合筛选条件的传递单</span><Button onClick={resetFilters}>清除筛选</Button></Space>
                : '暂无传递单'} />
            )}
            columns={table.columns}
            components={table.components}
            rowSelection={{
              fixed: table.picker.entries.some((entry) => entry.pinned),
              type: 'checkbox', selectedRowKeys: selectedIds, preserveSelectedRowKeys: true, onChange: (keys) => setSelectedIds(keys),
              checkboxProps: (row) => ({ disabled: row.downloadableCount === 0 }),
              // 不能勾选的行说明原因；禁用的勾选框收不到鼠标事件，提示挂在外面一层。
              renderCell: (node, _checked, row) => row.downloadableCount === 0
                ? <Tooltip content="当前没有可下载的文件，不能批量下载" trigger={['hover', 'click']}><span className="oem-select-disabled">{node}</span></Tooltip>
                : node,
            }}
            onRow={(row) => ({
              onClick: (event) => {
                // Ticking a row's checkbox must not open its detail page.
                if ((event.target as HTMLElement).closest('.arco-table-cell-check-box, .arco-checkbox')) return
                navigate(`${base}/transfers/${row.id}`)
              },
              style: { cursor: 'pointer' },
            })}
            pagination={{ ...TABLE_PAGINATION, current: page, total, pageSize, onChange: (nextPage, nextSize) => { setPage(nextPage); setPageSize(nextSize) } }}
          />
        </div>
      </ColumnResizeProvider>
      {creating && <CreateTransferModal visible onClose={() => setCreating(false)} />}
      {picking && <DownloadPicker title={picking.title} files={picking.files} onPreview={setPreviewing} onClose={() => setPicking(null)} />}
      <OemFilePreview file={previewing} onClose={() => setPreviewing(null)} />
    </Card>
  )
}
