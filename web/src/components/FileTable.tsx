import { lazy, Suspense, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import {
  Button, Empty, Input, Message, Modal, Popconfirm, Select, Space, Tag, Tooltip,
} from '@arco-design/web-react'
import ResizableTable from './ResizableTable'
import { DEFAULT_PAGE_SIZE } from './tablePagination'
import { IconDownload, IconEye, IconUpload, IconDelete, IconClose, IconUndo, IconRedo } from '@arco-design/web-react/icon'
import http, { type QuietRequestConfig } from '../api/client'
import { useAuth } from '../store/auth'
import { type FileItem, type PageResp, PROJECT_STATUS, fmtSize, fmtTime } from '../api/types'
import { actionSlots } from './ActionSlots'
import ActiveUploadSessions from './ActiveUploadSessions'
import DangerPopconfirm from './DangerPopconfirm'
import LoadError from './LoadError'
import ChunkUploader from './ChunkUploader'
import PdfPreview from './PdfPreview'
import PreviewFallback from './PreviewFallback'
import { useCoalescedRefresh } from '../hooks/useCoalescedRefresh'
import { canWithdraw, useWithdrawClock } from '../hooks/useWithdrawClock'
import { useCollaboration } from '../store/collaboration'
import type { ApiResponses } from '../api/types'
import { downloadFile, downloadFiles } from '../api/download'
import { PreviewWatermark } from './PreviewWatermark'
import { lastPageOf } from '../hooks/useClampPage'

// Excel 解析器仅在用户真正打开工作簿预览时按需加载
const ExcelPreview = lazy(() => import('./ExcelPreview'))
const PptxPreview = lazy(() => import('./PptxPreview'))
const DocxPreview = lazy(() => import('./DocxPreview'))
const VideoPreview = lazy(() => import('./VideoPreview'))
const ImagePreview = lazy(() => import('./ImagePreview'))

interface Props {
  projectId: number
  projectStatus: string
  targetId?: number
  onOpenCopyHistory?: () => void
  /** 父组件在提交/终止失败或另一处取消上传后递增。 */
  uploadRefresh?: number
  onUploadActivityChanged?: () => void
  /** 窄面板：收紧列宽、改用小号表格，说明文字收进提示。 */
  compact?: boolean
  /** 当前账号可在本项目上传（内部账号仅限负责人）。 */
  canUpload?: boolean
}

// 每列宽度：[常规, 紧凑]；紧凑模式的横向滚动宽度由列宽求和，避免列之间出现大段空白。
const COLUMN_WIDTHS = {
  name: [200, 170], direction: [130, 116], size: [90, 72], uploader: [90, 76], createdAt: [180, 150], actions: [140, 108],
} as const

// 紧凑面板按实际宽度取舍列：放得下就不出现横向滚动，文件名列吃满剩余宽度。
const COMPACT_MEDIUM_WIDTH = 640
const COMPACT_NARROW_WIDTH = 480
const COMPACT_NAME_MIN_WIDTH = 120
const COMPACT_NARROW_ACTIONS_WIDTH = 76

const FILE_CATEGORIES: Record<string, { label: string; exts: ReadonlySet<string> }> = {
  model: { label: '3D与图纸', exts: new Set(['step', 'stp', 'x_t', 'dwg', 'dxf', 'igs', 'iges', 'stl', 'obj', '3ds']) },
  sheet: { label: '表格与数据', exts: new Set(['xls', 'xlsx', 'xlsm', 'xlsb', 'csv']) },
  doc: { label: '文档与演示', exts: new Set(['pdf', 'doc', 'docx', 'ppt', 'pptx', 'txt', 'md']) },
  media: { label: '图片与视频', exts: new Set(['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'mp4', 'webm', 'ogv', 'avi', 'mov']) },
  archive: { label: '压缩包', exts: new Set(['zip', 'rar', '7z']) },
}

const PDF_PREVIEW_MAX_BYTES = 50 * 1024 * 1024
/** 文档在浏览器解析；视频由授权接口按需分段播放。 */
function previewKind(ext: string, sizeBytes = 0): 'excel' | 'pdf' | 'pptx' | 'docx' | 'video' | 'image' | 'none' {
  ext = ext.toLowerCase()
  if (['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp'].includes(ext) && sizeBytes <= 50 * 1024 * 1024) return 'image'
  if (['mp4', 'webm', 'ogv'].includes(ext)) return 'video'
  if (ext === 'pptx' && sizeBytes <= 50 * 1024 * 1024) return 'pptx'
  // 仅 .docx；旧版 .doc 是 OLE2 二进制，浏览器内无法渲染。
  if (ext === 'docx' && sizeBytes <= 50 * 1024 * 1024) return 'docx'
  // Excel 需要在浏览器内完整解析工作簿，限制在线预览体积以避免页面 OOM。
  // .xlsb 由预览器先经 SheetJS 转换（ExcelJS 无法解析二进制工作簿）。
  if (['xls', 'xlsx', 'xlsm', 'xlsb'].includes(ext) && sizeBytes <= 50 * 1024 * 1024) return 'excel'
  // PDF.js 同样会在浏览器内完整缓冲文件；较大文件仅允许下载。
  if (ext === 'pdf' && sizeBytes <= PDF_PREVIEW_MAX_BYTES) return 'pdf'
  return 'none'
}

function WatermarkedPreview({ employeeNo, realName, children }: { employeeNo?: string; realName?: string; children: ReactNode }) {
  return <div className="file-preview-surface">
    {children}
    <PreviewWatermark employeeNo={employeeNo} realName={realName} />
  </div>
}

export default function FileTable({
  projectId, projectStatus, targetId, onOpenCopyHistory, compact = false,
  uploadRefresh = 0, onUploadActivityChanged, canUpload = true,
}: Props) {
  const w = compact ? 1 : 0
  const hostRef = useRef<HTMLDivElement>(null)
  const [hostWidth, setHostWidth] = useState(0)
  useLayoutEffect(() => {
    const host = hostRef.current
    if (!host || typeof ResizeObserver === 'undefined') return undefined
    const observer = new ResizeObserver(([entry]) => setHostWidth(Math.round(entry.contentRect.width)))
    observer.observe(host)
    return () => observer.disconnect()
  }, [])
  // 按表格实际可用宽度取舍列：窄面板和手机宽度的整页都走同一套规则，
  // 避免“方向”被切一半、“操作”要横向滚动才出现。宽度未知（首帧或测试环境）时按完整列处理。
  const compactMedium = hostWidth > 0 && hostWidth < COMPACT_MEDIUM_WIDTH
  const compactNarrow = hostWidth > 0 && hostWidth < COMPACT_NARROW_WIDTH
  const [previewToolbar, setPreviewToolbar] = useState<HTMLDivElement | null>(null)
  // 只响应本项目的实时信号；实时连接不可用时才退回全局轮询指纹（任何可见项目的变化都会改变它）。
  const liveActivity = useCollaboration((state) => state.activityRevisions?.[projectId] ?? 0)
  const reconnected = useCollaboration((state) => state.reconnectRevision ?? 0)
  const fallbackRevision = useCollaboration((state) => (state.realtimeStatus === 'connected' ? 'live' : state.revision))
  // 实时信号合并后再重拉；信号不中止进行中的列表请求，翻页、筛选和卸载仍会中止。
  const { refreshKey: liveRefreshKey, begin: beginLive, end: endLive } = useCoalescedRefresh(`${liveActivity}|${reconnected}|${fallbackRevision}`)
  const [data, setData] = useState<PageResp<FileItem>>({ list: [], total: 0, page: 1, pageSize: DEFAULT_PAGE_SIZE })
  const [loading, setLoading] = useState(true)
  const [reloadKey, setReloadKey] = useState(0)
  const [direction, setDirection] = useState<string>()
  const [category, setCategory] = useState<string>()
  const [keyword, setKeyword] = useState('')
  const [searchText, setSearchText] = useState('')
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [loadError, setLoadError] = useState(false)
  const [uploadOpen, setUploadOpen] = useState(false)
  // 定位目标变化时回到第一页；表格本身不能随目标重挂载，否则正在进行的上传会被卸载中断。
  const [seenTargetId, setSeenTargetId] = useState(targetId)
  if (seenTargetId !== targetId) { setSeenTargetId(targetId); setPage(1) }
  const [preview, setPreview] = useState<FileItem | null>(null)
  const [selected, setSelected] = useState<number[]>([])
  const [batchDownloading, setBatchDownloading] = useState(false)
  const { hasPerm, user } = useAuth()
  // Permission changes do not change the identity of hasPerm. Depend on the actual grants,
  // and discard open content even if the row came from an earlier authorized response.
  const mayPreview = hasPerm('file:preview')
  const mayDownload = hasPerm('file:download')
  const mayUpload = hasPerm('file:upload')
  const mayDelete = hasPerm('file:delete')
  if (preview && !mayPreview) setPreview(null)
  if (selected.length && !mayDownload) setSelected([])
  if (uploadOpen && (!canUpload || !mayUpload)) setUploadOpen(false)

  // 递增序号防止并发加载乱序：快速切换筛选时只允许最后一次请求落地
  const loadSeq = useRef(0)
  const batchDownloadInFlight = useRef(false)

  // 类型筛选交给服务端：只过滤当前页会让总数和页数描述另一批文件。
  const categoryExtensions = useMemo(
    () => (category ? Array.from(FILE_CATEGORIES[category]?.exts ?? []).join(',') : undefined),
    [category],
  )

  const fetchFiles = useCallback(async (signal: AbortSignal) => {
    const r = await http.get<ApiResponses['GET /projects/{projectId}/files']>(`/projects/${projectId}/files`, {
      params: { page, pageSize, direction, keyword: keyword || undefined, targetId, ext: categoryExtensions || undefined },
      signal,
      quietNetworkError: true,
    } as QuietRequestConfig)
    return r.data as PageResp<FileItem>
  }, [projectId, page, pageSize, direction, keyword, targetId, categoryExtensions])

  const load = useCallback(() => {
    setLoading(true)
    setSelected([])
    setLoadError(false)
    setReloadKey((value) => value + 1)
  }, [])

  useEffect(() => {
    const seq = ++loadSeq.current
    let active = true
    const controller = new AbortController()
    beginLive()
    fetchFiles(controller.signal)
      .then((next) => {
        if (active && seq === loadSeq.current) {
          setData(next)
          setSelected((current) => current.filter((id) => next.list.some((file) => file.id === id)))
          setLoadError(false)
          const lastPage = lastPageOf(next.total, next.pageSize || pageSize)
          if (page > lastPage) setPage(lastPage)
        }
      })
      .catch(() => {
        if (active && seq === loadSeq.current) setLoadError(true)
      })
      .finally(() => {
        if (!active) return
        if (seq === loadSeq.current) setLoading(false)
        endLive()
      })
    return () => {
      active = false
      controller.abort()
    }
  }, [fetchFiles, beginLive, endLive, liveRefreshKey, page, pageSize, reloadKey, mayDelete])

  useEffect(() => {
    if (!uploadOpen || projectStatus === 'IN_PROGRESS') return
    // The upload dialog is owned by this component and must close when the project becomes read-only.
    // eslint-disable-next-line react/set-state-in-effect
    setUploadOpen(false)
    const statusText = PROJECT_STATUS[projectStatus]?.text
    Message.info(`${statusText ? `项目已变为${statusText}` : '项目当前状态不可上传'}，已关闭上传窗口。未完成的上传可在项目恢复进行中后续传。`)
  }, [projectStatus, uploadOpen])

  const startUpload = () => {
    if (projectStatus !== 'IN_PROGRESS') return
    setUploadOpen(true)
  }

  const isSupplier = user?.userType === 'SUPPLIER'


  const batchDownload = async () => {
    if (batchDownloadInFlight.current) return
    batchDownloadInFlight.current = true
    setBatchDownloading(true)
    try {
      await downloadFiles(selected)
      setSelected([])
    } catch {
      // 请求错误由统一 HTTP 拦截器提示；交给浏览器后不假定下载已经完成。
    } finally {
      batchDownloadInFlight.current = false
      setBatchDownloading(false)
    }
  }

  const withdrawNow = useWithdrawClock(data.list.map((file) => file.withdrawableUntil))
  const withdraw = useCallback(async (f: FileItem) => {
    try {
      await http.post<ApiResponses['POST /files/{id}/withdraw']>(`/files/${f.id}/withdraw`)
      Message.success('已撤回')
      load()
    } catch {
      // 请求层已显示错误（如已超过撤回时限）；刷新列表以去掉失效的撤回按钮。
      load()
    }
  }, [load])

  const restore = useCallback(async (f: FileItem) => {
    try {
      await http.post<ApiResponses['POST /files/{id}/restore']>(`/files/${f.id}/restore`)
      Message.success('已恢复')
    } catch {
      // 请求层已显示错误。
    }
    load()
  }, [load])
  // 已撤回的文件内部账号仍可下载、预览；厂商账号只能看到记录（撤回它的账号可以恢复）。
  const internalViewer = user?.userType === 'INTERNAL'
  const readable = useCallback((f: FileItem) => !f.withdrawn || internalViewer, [internalViewer])
  const selectedBytes = useMemo(
    () => data.list.filter((file) => selected.includes(file.id)).reduce((sum, file) => sum + file.sizeBytes, 0),
    [selected, data.list],
  )

  const remove = useCallback(async (f: FileItem) => {
    try {
      await http.delete<ApiResponses['DELETE /files/{id}']>(`/files/${f.id}`)
      Message.success('已删除')
      load()
    } catch {
      // 请求层已显示错误；确认框收到已处理的 Promise，避免全局 unhandledrejection。
    }
  }, [load])

  const columns = useMemo(() => [
    {
      title: '文件名',
      dataIndex: 'originalName',
      width: compactMedium ? undefined : COLUMN_WIDTHS.name[w],
      align: 'left' as const,
      ellipsis: true,
      render: (v: string, r: FileItem) => (
        <>
        <Space size={4} className="file-name-cell">
          <span className="table-cell-text" title={v}>{v}</span>
          {r.withdrawn && <Tag className="file-withdrawn-tag" color="orange">已撤回</Tag>}
          {r.isCopiedReference && (
            <Tooltip content={onOpenCopyHistory ? '由项目复制产生，点击查看复制履历' : '由项目复制产生的独立文件'}>
              {onOpenCopyHistory ? (
                <Button className="file-reference-button" size="mini" type="text"
                  aria-label={`查看文件「${v}」的复制履历`} onClick={onOpenCopyHistory}>复制件</Button>
              ) : <Tag className="file-reference-tag" color="arcoblue">复制件</Tag>}
            </Tooltip>
          )}
          {readable(r) && previewKind(r.ext, r.sizeBytes) !== 'none' && mayPreview && (
            <Tooltip content="在线预览">
              <Button size="mini" type="text" icon={<IconEye />} aria-label="预览文件" onClick={() => setPreview(r)} />
            </Tooltip>
          )}
        </Space>
        {compactMedium && (
          <div className="file-meta-line">
            {[compactNarrow ? fmtSize(r.sizeBytes) : null, r.signerName ? `${r.signerName}（${r.uploaderName ?? ''}）` : r.uploaderName, fmtTime(r.createdAt)].filter(Boolean).join(' · ')}
          </div>
        )}
        </>
      ),
    },
    {
      title: '方向', dataIndex: 'direction', width: compactNarrow ? 96 : COLUMN_WIDTHS.direction[w], align: 'center' as const,
      render: (v: string) => {
        const full = v === 'C2S' ? 'SAA → 供应商' : '供应商 → SAA'
        const text = compactNarrow ? (v === 'C2S' ? 'SAA→供' : '供→SAA') : full
        return <Tag color={v === 'C2S' ? 'arcoblue' : 'purple'} title={full}>{text}</Tag>
      },
    },
    { title: '大小', dataIndex: 'sizeBytes', width: COLUMN_WIDTHS.size[w], align: 'center' as const, render: fmtSize },
    {
      title: '上传人', dataIndex: 'uploaderName', width: COLUMN_WIDTHS.uploader[w], align: 'center' as const, ellipsis: true,
      // 供应商共用账号上传时显示签名的提供人，括号内为登录账号。
      render: (name: string | null, file: FileItem) => file.signerName ? `${file.signerName}（${name ?? ''}）` : name,
    },
    { title: '上传时间', dataIndex: 'createdAt', width: COLUMN_WIDTHS.createdAt[w], align: 'center' as const, render: fmtTime },
    {
      title: '操作', width: compactNarrow ? COMPACT_NARROW_ACTIONS_WIDTH : COLUMN_WIDTHS.actions[w], fixed: compactMedium ? undefined : 'right' as const,
      render: (_: unknown, r: FileItem) => actionSlots([
        mayDownload && (
          <Tooltip key="download" content="下载" disabled={!compactNarrow}>
            <Button size="mini" type="text" icon={<IconDownload />} aria-label="下载文件" disabled={!readable(r)}
              onClick={() => { void downloadFile(r.id).catch(() => undefined) }}>{compactNarrow ? null : '下载'}</Button>
          </Tooltip>
        ),
        // 删除（内部账号）与撤回/恢复（上传它的厂商账号）互斥，共用同一个操作位以保持对齐。
        mayDelete && r.canDelete && projectStatus === 'IN_PROGRESS' ? (
          <DangerPopconfirm key="delete" title={`删除文件「${r.originalName}」？`} onOk={() => remove(r)}>
            <Button size="mini" type="text" status="danger" icon={<IconDelete />} aria-label="删除文件">{compactNarrow ? null : '删除'}</Button>
          </DangerPopconfirm>
        ) : r.canRestore ? (
          <Popconfirm key="restore" title={`恢复文件「${r.originalName}」？`} onOk={() => restore(r)}>
            <Button size="mini" type="text" icon={<IconRedo />} aria-label="恢复文件">{compactNarrow ? null : '恢复'}</Button>
          </Popconfirm>
        ) : user?.userType === 'SUPPLIER' ? (
          // 厂商只能在撤回时限内撤回自己的文件；过了时限或不是自己的文件，撤回按钮保留但不可用。
          <Popconfirm key="withdraw" disabled={!canWithdraw(r.withdrawableUntil, withdrawNow)} title={`撤回文件「${r.originalName}」？`} onOk={() => withdraw(r)}>
            <Button size="mini" type="text" status="warning" icon={<IconUndo />} aria-label="撤回文件"
              disabled={!canWithdraw(r.withdrawableUntil, withdrawNow)}>{compactNarrow ? null : '撤回'}</Button>
          </Popconfirm>
        ) : (
          <DangerPopconfirm key="delete-disabled" disabled title={`删除文件「${r.originalName}」？`}>
            <Button size="mini" type="text" status="danger" icon={<IconDelete />} aria-label="删除文件" disabled>{compactNarrow ? null : '删除'}</Button>
          </DangerPopconfirm>
        ),
      ], 'file'),
    },
  ].filter((column) => !(
    (compactMedium && (column.dataIndex === 'uploaderName' || column.dataIndex === 'createdAt'))
    || (compactNarrow && column.dataIndex === 'sizeBytes')
  )), [compactMedium, compactNarrow, mayPreview, mayDownload, mayDelete, onOpenCopyHistory, projectStatus, readable, remove, restore, user?.userType, w, withdraw, withdrawNow])
  const selectionWidth = mayDownload ? 40 : 0
  const compactContentWidth = columns.reduce((sum, column) => sum + (column.width ?? COMPACT_NAME_MIN_WIDTH), 0) + selectionWidth
  // 放得下时不设横向滚动宽度，文件名列自然吃满；放不下才按内容宽度滚动。
  const scrollX = compactMedium
    ? (compactContentWidth > hostWidth - 2 ? compactContentWidth : undefined)
    : compact
      ? Object.values(COLUMN_WIDTHS).reduce((sum, widths) => sum + widths[1], 0) + selectionWidth
      : 960

  return (
    <div ref={hostRef} className={`file-table${compact ? ' file-table--compact' : ''}${compactNarrow ? ' file-table--narrow' : ''}`}>
      <Space className="responsive-toolbar" size={compact ? 8 : undefined} style={{ marginBottom: compact ? 8 : 12, width: '100%', justifyContent: 'space-between' }}>
        <Space wrap>
          <Select
            allowClear
            placeholder="方向"
            size={compact ? 'small' : undefined}
            style={{ width: compact ? 124 : 150 }}
            value={direction}
            onChange={(v) => {
              setLoading(true); setLoadError(false); setReloadKey((value) => value + 1)
              setPage(1)
              setDirection(v as string | undefined)
            }}
          >
            <Select.Option value="C2S">SAA → 供应商</Select.Option>
            <Select.Option value="S2C">供应商 → SAA</Select.Option>
          </Select>
          <Select
            allowClear
            aria-label="文件类型"
            placeholder="类型"
            size={compact ? 'small' : undefined}
            style={{ width: compact ? 110 : 130 }}
            value={category}
            onChange={(v) => {
              setLoading(true); setLoadError(false); setReloadKey((value) => value + 1)
              setPage(1)
              setCategory(v as string | undefined)
            }}
          >
            {Object.entries(FILE_CATEGORIES).map(([key, item]) => (
              <Select.Option key={key} value={key}>{item.label}</Select.Option>
            ))}
          </Select>
          <Input.Search
            allowClear
            placeholder="文件名"
            size={compact ? 'small' : undefined}
            style={{ width: compact ? 160 : 200 }}
            value={searchText}
            onChange={setSearchText}
            onSearch={(v) => {
              setLoading(true); setLoadError(false); setReloadKey((value) => value + 1)
              setPage(1)
              setKeyword(v)
            }}
            onClear={() => {
              setLoading(true); setLoadError(false); setReloadKey((value) => value + 1)
              setPage(1)
              setKeyword('')
              setSearchText('')
            }}
          />
          {(direction || category || keyword) && (
            <Button
              size={compact ? 'small' : undefined}
              onClick={() => {
                setLoading(true); setLoadError(false); setReloadKey((value) => value + 1)
                setPage(1)
                setDirection(undefined)
                setCategory(undefined)
                setKeyword('')
                setSearchText('')
              }}
            >
              重置筛选
            </Button>
          )}
        </Space>
        <Space>
          {selected.length > 0 && mayDownload && (
            <>
              <span className="file-selected-summary" aria-label="已选文件大小">共 {fmtSize(selectedBytes)}</span>
              {selected.length > 100 && <span role="status">每次最多打包 100 个文件</span>}
              <Button size={compact ? 'small' : undefined} icon={<IconDownload />} onClick={batchDownload} disabled={loading || batchDownloading || selected.length > 100} loading={batchDownloading}>
                打包下载（{selected.length}）
              </Button>
            </>
          )}
          {!targetId && canUpload && mayUpload && projectStatus === 'IN_PROGRESS' && (
            <Button type="primary" size={compact ? 'small' : undefined} icon={<IconUpload />} onClick={startUpload}>
              上传文件
            </Button>
          )}
        </Space>
      </Space>
      <ActiveUploadSessions
        projectId={projectId}
        refreshToken={uploadRefresh}
        onResume={() => setUploadOpen(true)}
        onChanged={onUploadActivityChanged}
      />

      {loadError ? (
        <LoadError onRetry={load} />
      ) : (
        <ResizableTable tableId="project-files" growKey="originalName"
          rowKey="id"
          loading={loading}
          data={data.list}
          rowSelection={mayDownload ? {
            selectedRowKeys: selected,
            onChange: (keys) => setSelected(keys as number[]),
            checkboxProps: (record: FileItem) => ({ disabled: !readable(record) }),
          } : undefined}
          size={compact ? 'small' : undefined}
          noDataElement={loading ? <span /> : <Empty description="暂无文件" />}
          scroll={{ x: scrollX }}
          columns={columns}
          pagination={{
            total: data.total,
            current: page,
            pageSize,
            size: compact ? 'small' : 'default',
            onChange: (p, ps) => {
              setLoading(true); setLoadError(false); setReloadKey((value) => value + 1)
              setPage(ps === pageSize ? p : 1)
              setPageSize(ps)
            },
          }}
        />
      )}

      {uploadOpen && (
        <ChunkUploader
          projectId={projectId}
          visible={uploadOpen}
          onClose={() => setUploadOpen(false)}
          onDone={load}
          direction={isSupplier ? 'S2C' : 'C2S'}
          requireSignature={isSupplier}
        />
      )}
      <Modal
        className="file-preview-modal"
        alignCenter
        closable={false}
        title={preview ? <div className="file-preview-heading">
          <span className="file-preview-name" title={preview.originalName}>预览：{preview.originalName}</span>
          <div className="file-preview-controls" ref={setPreviewToolbar} />
          <Button className="file-preview-close" type="text" aria-label="关闭文件预览"
            icon={<IconClose />} onClick={() => setPreview(null)} />
        </div> : ''}
        visible={!!preview}
        onCancel={() => setPreview(null)}
        footer={null}
        style={{ display: 'inline-flex', width: 'calc(100vw - 24px)', maxWidth: 'none', height: 'calc(100dvh - 24px)' }}
        unmountOnExit
      >
        {preview && previewKind(preview.ext, preview.sizeBytes) === 'excel' && (
          <Suspense fallback={<PreviewFallback tip="加载 Excel 渲染器…" />}>
            <WatermarkedPreview key={preview.id} employeeNo={user?.employeeNo} realName={user?.userType === 'INTERNAL' ? user.realName : undefined}><ExcelPreview fileId={preview.id} ext={preview.ext} /></WatermarkedPreview>
          </Suspense>
        )}
        {preview && previewKind(preview.ext, preview.sizeBytes) === 'pdf' && <WatermarkedPreview key={preview.id} employeeNo={user?.employeeNo} realName={user?.userType === 'INTERNAL' ? user.realName : undefined}><PdfPreview fileId={preview.id} toolbarContainer={previewToolbar} /></WatermarkedPreview>}
        {preview && previewKind(preview.ext, preview.sizeBytes) === 'image' && (
          <Suspense fallback={<PreviewFallback tip="加载图片预览…" />}>
            <WatermarkedPreview key={preview.id} employeeNo={user?.employeeNo} realName={user?.userType === 'INTERNAL' ? user.realName : undefined}><ImagePreview fileId={preview.id} name={preview.originalName} toolbarContainer={previewToolbar} /></WatermarkedPreview>
          </Suspense>
        )}
        {preview && previewKind(preview.ext, preview.sizeBytes) === 'pptx' && (
          <Suspense fallback={<PreviewFallback tip="加载 PPTX 渲染器…" />}>
            <WatermarkedPreview key={preview.id} employeeNo={user?.employeeNo} realName={user?.userType === 'INTERNAL' ? user.realName : undefined}><PptxPreview fileId={preview.id} toolbarContainer={previewToolbar} /></WatermarkedPreview>
          </Suspense>
        )}
        {preview && previewKind(preview.ext, preview.sizeBytes) === 'docx' && (
          <Suspense fallback={<PreviewFallback tip="加载 Word 渲染器…" />}>
            <WatermarkedPreview key={preview.id} employeeNo={user?.employeeNo} realName={user?.userType === 'INTERNAL' ? user.realName : undefined}><DocxPreview fileId={preview.id} toolbarContainer={previewToolbar} /></WatermarkedPreview>
          </Suspense>
        )}
        {preview && previewKind(preview.ext, preview.sizeBytes) === 'video' && (
          <Suspense fallback={<PreviewFallback tip="加载视频播放器…" />}>
            <WatermarkedPreview key={preview.id} employeeNo={user?.employeeNo} realName={user?.userType === 'INTERNAL' ? user.realName : undefined}><VideoPreview fileId={preview.id} /></WatermarkedPreview>
          </Suspense>
        )}
      </Modal>
    </div>
  )
}
