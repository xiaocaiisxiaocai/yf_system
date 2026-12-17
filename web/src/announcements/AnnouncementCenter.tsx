import { lazy, Suspense, useState } from 'react'
import { Button, Card, Checkbox, Empty, Input, Modal, Radio, Result, Select, Space, Spin, Tag } from '@arco-design/web-react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { IconPlus } from '@arco-design/web-react/icon'
import { Link, useLocation, useSearchParams } from 'react-router-dom'
import { fmtTime } from '../api/types'
import LoadError from '../components/LoadError'
import ResizableTable from '../components/ResizableTable'
import SearchHighlight from '../components/SearchHighlight'
import { SmartRangePicker } from '../components/SmartDatePicker'
import { DEFAULT_PAGE_SIZE, PAGE_SIZE_OPTIONS } from '../components/tablePagination'
import { useAuth } from '../store/auth'
import { useOem } from '../oem/OemContext'
import { ANNOUNCEMENT_MANAGEMENT_PERMISSIONS, ANNOUNCEMENT_PERMISSIONS } from './announcementPermissions'
import { listAnnouncements, type AnnouncementInbox } from './announcementReaderApi'
import { OpenAnnouncement } from './AnnouncementDetail'
import AnnouncementAssetImage from './AnnouncementAssetImage'
import './announcementCenter.css'

const AnnouncementManagementPage = lazy(() => import('./AnnouncementManagementPage'))
const NewAnnouncementDialog = lazy(() => import('./AnnouncementManagementPage').then(module => ({ default: module.NewAnnouncementDialog })))

export default function AnnouncementCenter() {
  const { api, realm, base, queryScope } = useOem()
  const grants = useAuth(state => state.permissions)
  const location = useLocation()
  const [search, setSearch] = useSearchParams()
  const keyword = search.get('keyword') ?? ''
  const unreadOnly = search.get('unreadOnly') === 'true'
  const department = search.get('department') ?? ''
  const publishedFrom = search.get('from') ?? ''
  const publishedTo = search.get('to') ?? ''
  const filtered = Boolean(keyword || unreadOnly || department || publishedFrom || publishedTo)
  const pageParam = Number(search.get('page'))
  const page = Number.isSafeInteger(pageParam) && pageParam > 0 ? pageParam : 1
  const sizeParam = Number(search.get('pageSize'))
  const pageSize = PAGE_SIZE_OPTIONS.includes(sizeParam) ? sizeParam : DEFAULT_PAGE_SIZE
  const canManage = realm === 'internal' && ANNOUNCEMENT_MANAGEMENT_PERMISSIONS.some(code => grants.includes(code))
  const canRead = realm === 'oem' || grants.includes(ANNOUNCEMENT_PERMISSIONS.view)
  const managing = canManage && (!canRead || search.get('view') === 'manage')
  const [input, setInput] = useState(keyword)
  const canPublish = realm === 'internal' && grants.includes(ANNOUNCEMENT_PERMISSIONS.publish)
  const [openId, setOpenId] = useState<number | null>(null)
  const [composing, setComposing] = useState(false)
  const client = useQueryClient()
  const inbox = useQuery({
    queryKey: ['announcement-inbox', ...queryScope, keyword, unreadOnly, department, publishedFrom, publishedTo, page, pageSize],
    queryFn: ({ signal }) => listAnnouncements(api.http, realm, {
      keyword, unreadOnly, department: department || undefined, publishedFrom: publishedFrom || undefined,
      publishedTo: publishedTo || undefined, page, pageSize,
    }, signal),
    gcTime: 0, refetchOnWindowFocus: true, enabled: canRead && !managing,
  })
  function update(values: Record<string, string>) {
    const next = new URLSearchParams(search)
    for (const [key, value] of Object.entries(values)) {
      if (value) next.set(key, value)
      else next.delete(key)
    }
    setSearch(next, { replace: true })
  }
  const switchView = (view: string | number | boolean) => setSearch(view === 'manage' ? { view: 'manage' } : {}, { replace: true })
  const heading = <div className="page-heading"><h1>公告中心</h1>
    {canRead && canManage && <Radio.Group type="button" aria-label="公告视图" value={managing ? 'manage' : 'read'} onChange={switchView}>
      <Radio value="read">公告</Radio><Radio value="manage">管理</Radio>
    </Radio.Group>}
  </div>
  const searchTitle = () => update({ keyword: input.trim(), page: '' })
  const data = inbox.data
  if (managing) return <Suspense fallback={<Card className="page-card"><Spin /></Card>}>
    <AnnouncementManagementPage heading={heading} />
  </Suspense>
  if (!canRead) return <Result status="403" title="无公告访问权限" />
  return <Card className="page-card page-card--table">
    {heading}
    <div className="page-toolbar responsive-toolbar">
      <Space wrap>
        <Input.Search allowClear aria-label="搜索公告" placeholder="搜索标题、内容或部门" style={{ width: 280 }}
          value={input} onChange={(value) => {
            setInput(value)
            if (!value && keyword) update({ keyword: '', page: '' })
          }} onSearch={searchTitle} />
        <Select aria-label="发布部门" placeholder="全部发布部门" allowClear showSearch style={{ width: 170 }}
          value={department || undefined} onChange={(value?: string) => update({ department: value ?? '', page: '' })}
          options={[...new Set([...(data?.departments ?? []), ...(department ? [department] : [])])].map(name => ({ value: name, label: name }))} />
        <SmartRangePicker aria-label="发布时间" style={{ width: 240 }} placeholder={['发布时间起', '发布时间止']}
          value={publishedFrom && publishedTo ? [publishedFrom, publishedTo] : undefined}
          onChange={(value) => update(value?.length === 2 ? { from: value[0], to: value[1], page: '' } : { from: '', to: '', page: '' })} />
        <Checkbox checked={unreadOnly} onChange={(checked) => update({ unreadOnly: checked ? 'true' : '', page: '' })}>
          只看未读
        </Checkbox>
        {filtered && <Button type="text" onClick={() => {
          setInput('')
          update({ keyword: '', unreadOnly: '', department: '', from: '', to: '', page: '' })
        }}>清除筛选</Button>}
      </Space>
      <Space>
        {data && !inbox.isError && <span aria-live="polite">未读 {data.unreadCount} 条</span>}
        {canPublish && <Button type="primary" icon={<IconPlus />} onClick={() => setComposing(true)}>发布公告</Button>}
      </Space>
    </div>
    {inbox.isError ? <LoadError message="公告列表加载失败" onRetry={() => void inbox.refetch()} />
      : <ResizableTable<AnnouncementInbox['list'][number]> tableId={`announcements-${realm}`} growKey="preview"
          rowKey="id" className="page-table" data={data?.list ?? []} loading={inbox.isLoading}
          noDataElement={inbox.isLoading ? <span /> : <div><Empty description={filtered ? (unreadOnly && !keyword && !department && !publishedFrom ? '暂无未读公告' : '没有符合条件的公告') : '暂无公告'} />
            {canPublish && !filtered && <div style={{ textAlign: 'center' }}><Button type="primary" onClick={() => setComposing(true)}>发布第一条公告</Button></div>}</div>}
          scroll={{ x: 900, y: 'var(--page-table-scroll-y)' }}
          columns={[
            { title: '标题', key: 'title', width: 220, render: (_, row) => <Space>
              {row.pinnedAt && <Tag color="orange">置顶</Tag>}
              <Link className="table-link" to={`${base}/announcements/${row.id}${location.search}`}><SearchHighlight text={row.title} keyword={keyword} /></Link>
            </Space> },
            { title: '内容预览', dataIndex: 'preview', width: 380, render: (_, row) =>
              <div className="announcement-excerpt">
                {row.firstImageId != null && <AnnouncementAssetImage key={JSON.stringify([queryScope, row.id, row.firstImageId])}
                  thumbnail announcementId={row.id} assetId={row.firstImageId} access={realm} client={api.http} alt="公告首图" />}
                <div className="announcement-excerpt-text">
                  <span><SearchHighlight text={row.preview || row.firstAttachmentName} keyword={keyword} /></span>
                  <div className="announcement-excerpt-actions">
                    {row.imageCount > 0 && <small>共 {row.imageCount} 张图片</small>}
                    {row.attachmentCount > 0 && <small>共 {row.attachmentCount} 个附件</small>}
                    <Button type="text" size="mini" onClick={() => setOpenId(row.id)}>查看全文</Button>
                  </div>
                </div>
              </div> },
            { title: '发布部门', dataIndex: 'departmentName', width: 130, render: (name: string) => <SearchHighlight text={name} keyword={keyword} /> },
            { title: '发布时间', dataIndex: 'publishedAt', width: 160, render: fmtTime },
            { title: '阅读状态', key: 'isRead', width: 90, render: (_, row) =>
              <Tag color={row.isRead ? undefined : 'arcoblue'}>{row.isRead ? '已读' : '未读'}</Tag> },
          ]}
          pagination={{ current: page, pageSize, total: data?.total ?? 0,
            onChange: (next, size) => update({ page: String(size === pageSize ? next : 1), pageSize: String(size) }),
          }} />}
    {canPublish && composing && <Suspense fallback={null}>
      <NewAnnouncementDialog onClose={() => setComposing(false)}
        onSaved={() => { setComposing(false); void client.invalidateQueries({ queryKey: ['announcement-inbox'] }); void client.invalidateQueries({ queryKey: ['announcement-management-list'] }) }} />
    </Suspense>}
    {openId !== null && <Modal visible title="公告全文" footer={null} onCancel={() => setOpenId(null)}
      className="announcement-full-text" style={{ width: 'min(720px, 94vw)' }}>
      <OpenAnnouncement key={JSON.stringify([queryScope, openId])} id={String(openId)} inDialog />
    </Modal>}
  </Card>
}
