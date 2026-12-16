import { useEffect, useState } from 'react'
import { Button, Card, Result, Space, Spin, Tag } from '@arco-design/web-react'
import { useQueryClient } from '@tanstack/react-query'
import { useLocation, useNavigate, useParams } from 'react-router-dom'
import { fmtTime } from '../api/types'
import DetailBackButton from '../components/DetailBackButton'
import LoadError from '../components/LoadError'
import { useAuth } from '../store/auth'
import { ANNOUNCEMENT_PERMISSIONS } from './announcementPermissions'
import { useOem } from '../oem/OemContext'
import { getAnnouncement, recordAnnouncementRead, type AnnouncementContent } from './announcementReaderApi'
import AnnouncementRichBody from './AnnouncementRichBody'
import './announcementCenter.css'

function inaccessible(error: unknown) {
  const status = (error as { response?: { status?: number } } | null)?.response?.status
  return status === 403 || status === 404
}

/** `inDialog`：嵌在「公告全文」弹窗内时，弹窗标题已是页面标题，正文标题降为 h2。 */
export function OpenAnnouncement({ id, inDialog = false }: { id: string; inDialog?: boolean }) {
  const Heading = inDialog ? 'h2' : 'h1'
  const { api, realm } = useOem()
  const queryClient = useQueryClient()
  const [content, setContent] = useState<AnnouncementContent | null>(null)
  const [failure, setFailure] = useState<'access' | 'load' | 'record' | null>(null)
  const [attempt, setAttempt] = useState(0)
  const [recordAttempt, setRecordAttempt] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    void getAnnouncement(api.http, realm, id, controller.signal).then((result) => {
      if (!controller.signal.aborted) setContent(result)
    }).catch((error: unknown) => {
      if (!controller.signal.aborted) setFailure(inaccessible(error) ? 'access' : 'load')
    })
    return () => controller.abort()
  }, [api, realm, id, attempt])

  // Record only after React has committed the body to the reader's page.
  useEffect(() => {
    if (!content) return
    let active = true
    void recordAnnouncementRead(api.http, realm, content.id).then(() => {
      // The reader may already have returned to the inbox while the read was being saved.
      return queryClient.invalidateQueries({ queryKey: ['announcement-inbox'] })
    }).catch((error: unknown) => {
      if (active) setFailure(inaccessible(error) ? 'access' : 'record')
    })
    return () => { active = false }
  }, [api, realm, content, recordAttempt, queryClient])

  if (failure === 'access') return <div role="alert"><Result status="403" title="此公告不可查看" /></div>
  if (failure === 'load') return <LoadError message="公告正文加载失败" onRetry={() => {
    setFailure(null)
    setAttempt((value) => value + 1)
  }} />
  if (!content) return <Spin tip="正在加载公告…" />
  return <article>
    <Heading className="announcement-detail-title">{content.title}</Heading>
    <Space wrap className="announcement-detail-meta">
      {content.pinnedAt && <Tag color="orange">置顶</Tag>}
      <span>{content.departmentName}</span>
      <time dateTime={content.publishedAt ?? undefined}>{fmtTime(content.publishedAt)}</time>
    </Space>
    <AnnouncementRichBody announcementId={content.id} body={content.body} documentJson={content.documentJson}
      assets={content.assets} access={realm} client={api.http} />
    {failure === 'record' && <Space>
      <span role="alert">阅读时间记录失败</span>
      <Button size="small" onClick={() => {
        setFailure(null)
        setRecordAttempt((value) => value + 1)
      }}>重试</Button>
    </Space>}
  </article>
}

export default function AnnouncementDetail() {
  const { id } = useParams()
  const { base, realm, queryScope } = useOem()
  const view = useAuth(state => state.permissions.includes(ANNOUNCEMENT_PERMISSIONS.view))
  const location = useLocation()
  const navigate = useNavigate()
  return <Card className="page-card">
    <DetailBackButton label="返回公告中心" onClick={() => navigate(`${base}/announcements${location.search}`)} />
    {(realm === 'oem' || view) && id && /^[1-9]\d*$/.test(id)
      ? <OpenAnnouncement key={JSON.stringify([queryScope, id, location.key])} id={id} />
      : <div role="alert"><Result status="403" title="此公告不可查看" /></div>}
  </Card>
}
