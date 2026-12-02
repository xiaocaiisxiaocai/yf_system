import { lazy, Suspense, useRef, useState, type ReactNode } from 'react'
import { Button, Card, Empty, Input, Message, Modal, Select, Space, Spin, Tag, Typography } from '@arco-design/web-react'
import { IconPlus } from '@arco-design/web-react/icon'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { useSessionQueryScope } from '../api/queryClient'
import { fmtTime } from '../api/types'
import LoadError from '../components/LoadError'
import ResizableTable from '../components/ResizableTable'
import { actionSlots } from '../components/ActionSlots'
import DangerPopconfirm from '../components/DangerPopconfirm'
import { DEFAULT_PAGE_SIZE } from '../components/tablePagination'
import { useAuth } from '../store/auth'
import { ANNOUNCEMENT_PERMISSIONS } from './announcementPermissions'
import { internalAudience } from './managementLabels'
import AnnouncementReadDetails from './AnnouncementReadDetails'
import AnnouncementOrderDialog from './AnnouncementOrderDialog'
import AnnouncementRichBody from './AnnouncementRichBody'
import { managementApi, type ManageDetail, type ManageRow } from './managementApi'
import { lastPageOf } from '../hooks/useClampPage'
import './announcementManagement.css'

const AnnouncementEditor = lazy(() => import('./AnnouncementEditor'))
const states: Record<string, string> = { PUBLISHED: '已发布', WITHDRAWN: '已下架' }
type DetailPanel = { mode: 'new' } | { mode: 'preview' | 'copy'; row: ManageRow }
type Panel = DetailPanel | { mode: 'reads' | 'withdraw'; row: ManageRow } | { mode: 'ordering' }

function ManagementPreview({ detail, onClose }: { detail: ManageDetail; onClose: () => void }) {
  const external = detail.externalScope === 'ALL' ? '全部 ODM/OEMA 公司'
    : detail.externalScope === 'SELECTED' ? detail.companies.map(item => item.name).join('、') || '未选公司' : '未选择'
  return <Modal className="announcement-dialog" visible title="管理预览" footer={null} onCancel={onClose} style={{ width: 'min(720px, 96vw)' }}>
    <h3 className="announcement-title">{detail.title}</h3>
    <dl className="announcement-metadata">
      <dt>状态</dt><dd>{states[detail.status]}{detail.pinnedAt ? ' · 已置顶' : ''}</dd>
      <dt>发布部门</dt><dd>{detail.departmentName || '未确定'}</dd>
      {detail.publishedAt && <><dt>发布人</dt><dd>{detail.publisherName}</dd><dt>发布时间</dt><dd>{fmtTime(detail.publishedAt)}</dd></>}
      <dt>内部可见</dt><dd>{internalAudience(detail.internalScope, detail.departmentName, detail.departments.map(item => item.name))}</dd>
      <dt>外部可见</dt><dd>{external}</dd>
      {detail.withdrawnAt && <><dt>下架人</dt><dd>{detail.withdrawnByName}</dd><dt>下架时间</dt><dd>{fmtTime(detail.withdrawnAt)}</dd></>}
    </dl>
    <AnnouncementRichBody announcementId={detail.id} body={detail.body} documentJson={detail.documentJson}
      assets={detail.assets} access="manage" />
  </Modal>
}

function DetailDialog({ panel, onClose, onSaved }: { panel: DetailPanel; onClose: () => void; onSaved: () => void }) {
  const scope = useSessionQueryScope()
  const id = 'row' in panel ? panel.row.id : null
  const detail = useQuery({
    queryKey: ['announcement-management-detail', ...scope, id],
    queryFn: ({ signal }) => managementApi.detail(id!, signal), enabled: id !== null, gcTime: 0,
  })
  const editor = panel.mode !== 'preview'
  const options = useQuery({
    queryKey: ['announcement-options', ...scope], queryFn: ({ signal }) => managementApi.options(signal),
    enabled: editor, gcTime: 0,
  })
  if ((id !== null && detail.isError) || (editor && options.isError)) {
    return <Modal title="公告" visible footer={null} onCancel={onClose}>
      <LoadError message="公告资料加载失败" onRetry={() => {
        if (id !== null) void detail.refetch()
        if (editor) void options.refetch()
      }} /></Modal>
  }
  if (panel.mode === 'preview' && detail.data) return <ManagementPreview detail={detail.data} onClose={onClose} />
  const loading = <Modal visible title="公告" footer={null} onCancel={onClose}><Spin /></Modal>
  if (editor && options.data && (id === null || detail.data)) {
    return <Suspense fallback={loading}>
      <AnnouncementEditor source={detail.data} copy={panel.mode === 'copy'} options={options.data} onClose={onClose} onSaved={onSaved} />
    </Suspense>
  }
  return loading
}

function ManagementContent({ heading }: { heading: ReactNode }) {
  const scope = useSessionQueryScope()
  const grants = useAuth(state => state.permissions)
  const publish = grants.includes(ANNOUNCEMENT_PERMISSIONS.publish)
  const pin = grants.includes(ANNOUNCEMENT_PERMISSIONS.pin)
  const withdraw = grants.includes(ANNOUNCEMENT_PERMISSIONS.withdraw)
  const reads = grants.includes(ANNOUNCEMENT_PERMISSIONS.reads)
  const [searchInput, setSearchInput] = useState('')
  const [keyword, setKeyword] = useState('')
  const [status, setStatus] = useState<string>()
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [panel, setPanel] = useState<Panel | null>(null)
  const [busy, setBusy] = useState(false)
  const writing = useRef(false)
  const client = useQueryClient()
  const list = useQuery({
    queryKey: ['announcement-management-list', ...scope, keyword, status, page, pageSize],
    queryFn: async ({ signal }) => {
      try {
        return await managementApi.list({ keyword, status, page, pageSize }, signal)
      } catch (error) {
        const failure = error as { code?: string; response?: { status?: number } } | null
        const status = failure?.response?.status
        if (failure?.code === 'ERR_NETWORK' || failure?.code === 'ECONNABORTED' || failure?.code === 'ETIMEDOUT'
          || status === 408 || status === 429 || (status !== undefined && status >= 500)) throw error
        // Replace the cached rows on a definitive refusal so a later offline retry cannot restore them.
        return null
      }
    },
    refetchOnWindowFocus: true, gcTime: 0,
  })
  const lastPage = list.data ? lastPageOf(list.data.total, pageSize) : page
  if (page > lastPage) setPage(lastPage)
  const refresh = () => {
    void client.invalidateQueries({ queryKey: ['announcement-management-list'] })
    void client.invalidateQueries({ queryKey: ['announcement-inbox'] })
  }
  const finish = () => { setPanel(null); refresh() }
  const changeState = async (row: ManageRow, action: 'withdraw' | 'pin' | 'unpin' | 'remove') => {
    if (writing.current) return
    writing.current = true
    setBusy(true)
    try {
      await managementApi[action](row.id)
      Message.success({ withdraw: '公告已下架', pin: '公告已置顶', unpin: '已取消置顶', remove: '公告已删除' }[action])
      setPanel(null)
    } catch {
      // The HTTP client shows the service rejection. Refresh actions in case the permissions or state changed.
    } finally {
      writing.current = false
      setBusy(false)
      refresh()
    }
  }
  const search = () => { setKeyword(searchInput.trim()); setPage(1) }
  if (list.data === null || (list.isError && !list.data)) {
    if (panel) setPanel(null)
    return <Card className="page-card page-card--table announcement-management">
      {heading}
      <LoadError message="公告管理列表加载失败" onRetry={() => void list.refetch()} />
    </Card>
  }
  return <Card className="page-card page-card--table announcement-management">
    {heading}
    <div className="page-toolbar responsive-toolbar"><Space wrap>
      <Input.Search aria-label="搜索公告标题" allowClear value={searchInput} placeholder="搜索公告标题" style={{ width: 260 }}
        onChange={value => { setSearchInput(value); if (!value) { setKeyword(''); setPage(1) } }} onSearch={search} />
      <Select aria-label="公告状态" placeholder="全部状态" allowClear style={{ width: 130 }}
        value={status} onChange={value => { setStatus(value || undefined); setPage(1) }}
        options={Object.entries(states).map(([value, label]) => ({ value, label }))} />
      {pin && <Button onClick={() => setPanel({ mode: 'ordering' })}>调整顺序</Button>}
    </Space>{publish && <Button type="primary" icon={<IconPlus />} onClick={() => setPanel({ mode: 'new' })}>新建公告</Button>}</div>
    {list.isRefetchError && <div role="status"><Space>
      <Typography.Text type="warning">刷新失败，当前显示上次加载的公告。</Typography.Text>
      <Button size="mini" onClick={() => void list.refetch()}>重试</Button>
    </Space></div>}
    <ResizableTable<ManageRow> tableId="announcement-management" className="page-table" growKey="title" rowKey="id"
          loading={list.isLoading} data={list.data?.list ?? []} noDataElement={<Empty description="暂无公告" />}
          scroll={{ x: 1000, y: 'var(--page-table-scroll-y)' }}
          columns={[
            { title: '标题', key: 'title', width: 230, render: (_, row) =>
              <button type="button" className="table-link announcement-title-link" onClick={() => setPanel({ mode: 'preview', row })}>{row.title}</button> },
            { title: '发布部门', dataIndex: 'departmentName', width: 120 },
            { title: '发布人', dataIndex: 'publisherName', width: 100, render: name => name || '—' },
            { title: '状态', dataIndex: 'status', width: 90, render: value => states[value] ?? value },
            { title: '发布时间', dataIndex: 'publishedAt', width: 170, render: fmtTime },
            { title: '置顶状态', dataIndex: 'pinnedAt', width: 95, render: at => at ? <Tag color="orange">已置顶</Tag> : '—' },
            { title: '操作', key: 'actions', width: 75 * [publish, withdraw, pin, withdraw, reads].filter(Boolean).length + 24, fixed: 'right',
              render: (_, row) => actionSlots([
                publish && <Button key="copy" size="mini" type="text" disabled={busy}
                  onClick={() => setPanel({ mode: 'copy', row })}>复制</Button>,
                withdraw && <DangerPopconfirm key="delete" title={`删除公告《${row.title}》？阅读明细会一并删除，无法恢复。`} okText="确认删除"
                  onOk={() => changeState(row, 'remove')}>
                  <Button size="mini" type="text" status="danger" disabled={busy || !row.canDelete}>删除</Button>
                </DangerPopconfirm>,
                pin && <Button key="pin" size="mini" type="text" disabled={busy || !row.canPin}
                  onClick={() => void changeState(row, row.pinnedAt ? 'unpin' : 'pin')}>{row.pinnedAt ? '取消置顶' : '置顶'}</Button>,
                withdraw && <Button key="withdraw" size="mini" type="text" status="danger" disabled={busy || !row.canWithdraw}
                  onClick={() => setPanel({ mode: 'withdraw', row })}>下架</Button>,
                reads && <Button key="reads" size="mini" type="text" disabled={busy || !row.canReadDetails}
                  onClick={() => setPanel({ mode: 'reads', row })}>阅读明细</Button>,
              ], 'account') },
          ]}
          pagination={{ current: page, pageSize, total: list.data?.total ?? 0,
            onChange: (next, size) => { setPage(size === pageSize ? next : 1); setPageSize(size) } }} />
    {panel?.mode === 'withdraw' && <Modal visible title="确认下架公告？" okText="确认下架" cancelText="取消"
        okButtonProps={{ status: 'danger' }} confirmLoading={busy} maskClosable={false} closable={!busy}
        onCancel={() => { if (!writing.current) setPanel(null) }} onOk={() => changeState(panel.row, 'withdraw')}>
      下架《{panel.row.title}》后，所有读者将无法再查看此公告，已有阅读记录将保留。
    </Modal>}
    {pin && panel?.mode === 'ordering' && <AnnouncementOrderDialog onClose={() => setPanel(null)} onSaved={finish} />}
    {panel?.mode === 'reads' && <AnnouncementReadDetails row={panel.row} onClose={() => setPanel(null)} />}
    {panel && (panel.mode === 'preview' || panel.mode === 'copy' || panel.mode === 'new') &&
      <DetailDialog panel={panel} onClose={() => setPanel(null)} onSaved={finish} />}
  </Card>
}

/** The compose dialog on its own, so the reading view can offer 发布公告 without switching to the management view. */
export function NewAnnouncementDialog({ onClose, onSaved }: { onClose: () => void; onSaved: () => void }) {
  const scope = useSessionQueryScope()
  return <DetailDialog key={JSON.stringify(scope)} panel={{ mode: 'new' }} onClose={onClose} onSaved={onSaved} />
}

export default function AnnouncementManagementPage({ heading = <div className="page-heading"><h1>公告管理</h1></div> }: { heading?: ReactNode }) {
  const scope = useSessionQueryScope()
  return <ManagementContent key={JSON.stringify(scope)} heading={heading} />
}
