import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Badge, Button, Drawer, Empty, Pagination, Spin, Tabs, Tag, Typography } from '@arco-design/web-react'
import { IconNotification } from '@arco-design/web-react/icon'
import { useNavigate } from 'react-router-dom'
import { useShallow } from 'zustand/react/shallow'
import http, { type QuietRequestConfig } from '../api/client'
import { fmtTime } from '../api/types'
import { useAuth } from '../store/auth'
import {
  type CollaborationNotification,
  parseCollaborationNotificationPage,
  startCollaborationPolling,
  useCollaboration,
} from '../store/collaboration'
import '../styles/collaboration.css'
import type { ApiResponses } from '../api/types'
import LoadError from './LoadError'
import { DEFAULT_PAGE_SIZE, TABLE_PAGINATION } from './tablePagination'

const READ_BATCH_SIZE = 100

const TYPE_LABEL: Record<CollaborationNotification['type'], string> = {
  FILE: '文件',
  MESSAGE: '留言',
  PROJECT: '项目',
}

const ACTION_LABEL: Record<string, string> = {
  CREATE: '创建',
  CREATED: '创建',
  UPLOAD: '上传',
  DELETE: '删除',
  SEND: '发送',
  START: '开始项目',
  RESTART: '重新开始',
  SUBMIT: '提交验收',
  CONFIRM: '验收通过',
  REJECT: '验收驳回',
  WITHDRAW: '撤回验收申请',
  TERMINATE: '终止项目',
  REOPEN: '重开项目',
  MATERIAL_APPROVE: '确认资料 OK 并完成',
  MATERIAL_RETURN: '退回回传资料',
  UPDATE: '更新',
}

function actionLabel(item: CollaborationNotification): string {
  if (item.type === 'MESSAGE' && item.action === 'CREATE') return '发送留言'
  return ACTION_LABEL[item.action] || item.action
}

function notificationRoute(item: CollaborationNotification): string {
  if (item.type === 'PROJECT') return `/projects/${item.projectId}`
  if (!item.targetAvailable || item.targetId === null) return `/projects/${item.projectId}?tab=activity`
  const tab = item.type === 'FILE' ? 'files' : 'messages'
  return `/projects/${item.projectId}?tab=${tab}&target=${item.targetId}`
}

export default function CollaborationNotifications() {
  const nav = useNavigate()
  const { revision, unreadCount, status, refresh } = useCollaboration(useShallow((state) => ({
    revision: state.revision,
    unreadCount: state.unreadCount,
    status: state.status,
    refresh: state.refresh,
  })))
  const [visible, setVisible] = useState(false)
  const [unreadOnly, setUnreadOnly] = useState(true)
  const [list, setList] = useState<CollaborationNotification[]>([])
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [total, setTotal] = useState(0)
  const [loading, setLoading] = useState(false)
  const [listFailed, setListFailed] = useState(false)
  const [marking, setMarking] = useState<Set<number>>(() => new Set())
  const [newContentAvailable, setNewContentAvailable] = useState(false)
  const knownRevision = useRef('')
  const bellRef = useRef<HTMLButtonElement | null>(null)
  const requestSequence = useRef(0)
  const listController = useRef<AbortController | null>(null)
  const markingIds = useRef(new Set<number>())
  // 标记已查看会改变未查看数，从而改变概览 revision；这期间的 revision 变化由 markViewed 自己判定，
  // 避免把“自己刚标记已查看”误报成“有新的协作动态”。
  const markingDepth = useRef(0)

  useEffect(() => startCollaborationPolling(), [])

  useEffect(() => {
    if (!visible || !revision || markingDepth.current > 0) return
    if (!knownRevision.current) {
      knownRevision.current = revision
      return
    }
    if (knownRevision.current !== revision) setNewContentAvailable(true)
  }, [revision, visible])

  useEffect(() => () => {
    requestSequence.current += 1
    listController.current?.abort()
  }, [])

  const loadList = useCallback(async function loadPage(nextPage: number, nextUnreadOnly: boolean, size = pageSize) {
    const sequence = ++requestSequence.current
    const requestGeneration = useAuth.getState().generation
    const revisionAtStart = useCollaboration.getState().revision
    listController.current?.abort()
    const controller = new AbortController()
    listController.current = controller
    setLoading(true)
    setListFailed(false)
    try {
      const response = await http.get<ApiResponses['GET /collaboration/notifications']>('/collaboration/notifications', {
        params: { page: nextPage, pageSize: size, unreadOnly: nextUnreadOnly },
        signal: controller.signal,
        quietNetworkError: true,
      } as QuietRequestConfig)
      const result = parseCollaborationNotificationPage(response.data)
      if (controller.signal.aborted || sequence !== requestSequence.current
        || useAuth.getState().generation !== requestGeneration) return
      const lastPage = Math.max(1, Math.ceil(result.total / result.pageSize))
      if (result.page > lastPage) {
        await loadPage(lastPage, nextUnreadOnly, size)
        return
      }
      setList(result.list)
      setPage(result.page)
      setTotal(result.total)
      const currentRevision = useCollaboration.getState().revision
      if (revisionAtStart && currentRevision && revisionAtStart !== currentRevision) {
        knownRevision.current = revisionAtStart
        setNewContentAvailable(true)
      } else {
        knownRevision.current = revisionAtStart || currentRevision
        setNewContentAvailable(false)
      }
    } catch {
      if (!controller.signal.aborted && sequence === requestSequence.current
        && useAuth.getState().generation === requestGeneration) setListFailed(true)
    } finally {
      if (sequence === requestSequence.current) setLoading(false)
    }
  }, [pageSize])

  const openDrawer = () => {
    knownRevision.current = revision
    setNewContentAvailable(false)
    setVisible(true)
    setUnreadOnly(true)
    setPage(1)
    void loadList(1, true)
  }

  const closeDrawer = () => {
    setVisible(false)
    requestSequence.current += 1
    listController.current?.abort()
    setLoading(false)
    window.requestAnimationFrame(() => bellRef.current?.focus())
  }

  const markViewed = useCallback(async (ids: number[]): Promise<boolean> => {
    const pendingIds = [...new Set(ids)]
      .filter((id) => Number.isSafeInteger(id) && id > 0 && !markingIds.current.has(id))
    if (pendingIds.length === 0) return true
    const requestGeneration = useAuth.getState().generation
    const before = useCollaboration.getState()
    // 标记前列表已与概览同步（没有待刷新的新动态）时，标记后的 revision 变化若没有带来更新的通知，
    // 就只是自己的已查看状态变化，直接同步 knownRevision。
    const syncedBefore = Boolean(knownRevision.current) && knownRevision.current === before.revision
    pendingIds.forEach((id) => markingIds.current.add(id))
    markingDepth.current += 1
    setMarking((current) => new Set([...current, ...pendingIds]))
    try {
      const marked = new Set<number>()
      for (let start = 0; start < pendingIds.length; start += READ_BATCH_SIZE) {
        const batch = pendingIds.slice(start, start + READ_BATCH_SIZE)
        try {
          await http.post<ApiResponses['POST /collaboration/reads']>('/collaboration/reads', { ids: batch })
        } catch {
          break
        }
        if (useAuth.getState().generation !== requestGeneration) return false
        for (const id of batch) marked.add(id)
      }
      if (marked.size === 0 || useAuth.getState().generation !== requestGeneration) return false
      setList((current) => current.map((item) => marked.has(item.id) ? { ...item, read: true } : item))
      await useCollaboration.getState().refresh()
      const after = useCollaboration.getState()
      if (syncedBefore && after.revision && after.latestId <= before.latestId) knownRevision.current = after.revision
      return marked.size === pendingIds.length
    } catch {
      return false
    } finally {
      markingDepth.current -= 1
      if (markingDepth.current === 0 && useAuth.getState().generation === requestGeneration) {
        const current = useCollaboration.getState().revision
        if (knownRevision.current && current && knownRevision.current !== current) setNewContentAvailable(true)
      }
      if (useAuth.getState().generation === requestGeneration) {
        const selected = new Set(pendingIds)
        setMarking((current) => new Set([...current].filter((id) => !selected.has(id))))
      }
      pendingIds.forEach((id) => markingIds.current.delete(id))
    }
  }, [])

  const openNotification = async (item: CollaborationNotification) => {
    const requestGeneration = useAuth.getState().generation
    if (!item.read) await markViewed([item.id])
    if (useAuth.getState().generation !== requestGeneration) return
    closeDrawer()
    nav(notificationRoute(item))
  }

  const unreadOnPage = list.filter((item) => !item.read).map((item) => item.id)
  const retrySummary = () => { void refresh() }

  return (
    <>
      <div className="collaboration-header-actions">
        {status === 'error' && (
          <div className="collaboration-poll-status" role="status">
            <span>更新暂时中断</span>
            <Button type="text" size="mini" aria-label="重新获取协作通知" onClick={retrySummary}>重试</Button>
          </div>
        )}
        <Badge count={status === 'idle' || status === 'loading' ? 0 : unreadCount} maxCount={99} dot={false}>
          <Button
            ref={bellRef}
            className="collaboration-bell"
            type="text"
            shape="circle"
            aria-label={unreadCount > 0 ? `协作动态通知，${unreadCount} 条未查看` : '协作动态通知'}
            icon={<IconNotification />}
            onClick={openDrawer}
          />
        </Badge>
      </div>

      <Drawer
        className="collaboration-drawer"
        title="协作动态通知"
        width="min(480px, 100vw)"
        visible={visible}
        footer={null}
        unmountOnExit
        onCancel={closeDrawer}
      >
        <div className="collaboration-drawer-content" data-collaboration-drawer="true">
          {newContentAvailable && (
            <Alert
              className="collaboration-new-content"
              type="info"
              content={(
                <div className="collaboration-new-content-inner">
                  <span>有新的协作动态</span>
                  <Button type="text" size="small" onClick={() => loadList(1, unreadOnly)}>刷新列表</Button>
                </div>
              )}
            />
          )}

          <div className="collaboration-list-toolbar">
            <Tabs
              activeTab={unreadOnly ? 'unread' : 'all'}
              type="rounded"
              onChange={(key) => {
                const nextUnreadOnly = key === 'unread'
                setUnreadOnly(nextUnreadOnly)
                setPage(1)
                void loadList(1, nextUnreadOnly)
              }}
            >
              <Tabs.TabPane key="unread" title="未查看" />
              <Tabs.TabPane key="all" title="全部" />
            </Tabs>
            <Button
              size="small"
              disabled={unreadOnPage.length === 0 || unreadOnPage.every((id) => marking.has(id))}
              loading={unreadOnPage.some((id) => marking.has(id))}
              onClick={() => { void markViewed(unreadOnPage) }}
            >
              将本页标记为已查看
            </Button>
          </div>

          {listFailed ? (
            <div className="collaboration-list-state">
              <LoadError message="通知列表加载失败" onRetry={() => loadList(page, unreadOnly)} />
            </div>
          ) : (
            <Spin loading={loading && list.length === 0} className="collaboration-list-spinner">
              {list.length === 0 && !loading ? (
                <Empty description={unreadOnly ? '暂无未查看通知' : '暂无协作通知'} />
              ) : (
                <div className="collaboration-list" aria-busy={loading}>
                  {list.map((item) => (
                    <article
                      className={`collaboration-notification${item.read ? ' is-read' : ' is-unread'}`}
                      data-notification-id={item.id}
                      data-read={String(item.read)}
                      key={item.id}
                    >
                      <div className="collaboration-notification-heading">
                        <Tag size="small" color={item.type === 'MESSAGE' ? 'arcoblue' : item.type === 'FILE' ? 'green' : 'orange'}
                          title={actionLabel(item)}>
                          {TYPE_LABEL[item.type]}
                        </Tag>
                        <Button
                          className="collaboration-notification-title"
                          type="text"
                          disabled={marking.has(item.id)}
                          aria-label={`查看通知：${item.title}`}
                          title={item.title}
                          onClick={() => { void openNotification(item) }}
                        >
                          {item.title}
                        </Button>
                        {!item.read && <span className="collaboration-unread-mark" role="img" aria-label="未查看" />}
                      </div>
                      {item.summary && (
                        <Typography.Paragraph className="collaboration-notification-summary" ellipsis={{ rows: 2, showTooltip: true }}>
                          {item.summary}
                        </Typography.Paragraph>
                      )}
                      <div className="collaboration-notification-footer">
                        <div className="collaboration-notification-meta">
                          <span>{item.actorName}</span>
                          <span title={item.projectName}>{item.projectName}</span>
                          <time dateTime={item.occurredAt}>{fmtTime(item.occurredAt)}</time>
                        </div>
                        {!item.read && (
                          <Button
                            className="collaboration-mark-viewed"
                            type="text"
                            size="mini"
                            loading={marking.has(item.id)}
                            aria-label={`标记为已查看：${item.title}`}
                            onClick={() => { void markViewed([item.id]) }}
                          >
                            标记为已查看
                          </Button>
                        )}
                      </div>
                    </article>
                  ))}
                </div>
              )}
            </Spin>
          )}

          {total > 0 && (
            <Pagination
              {...TABLE_PAGINATION}
              className="collaboration-pagination"
              current={page}
              pageSize={pageSize}
              total={total}
              onChange={(nextPage, size) => {
                const target = size === pageSize ? nextPage : 1
                setPage(target)
                setPageSize(size)
                void loadList(target, unreadOnly, size)
              }}
            />
          )}
        </div>
      </Drawer>
    </>
  )
}
