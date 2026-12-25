import { forwardRef, useEffect, useImperativeHandle, useRef, useState } from 'react'
import { Button, Message, Progress, Space, Typography } from '@arco-design/web-react'
import { IconClose, IconRefresh, IconUpload } from '@arco-design/web-react/icon'
import { createChunkHasher, fileMd5, type ChunkHasher } from '../../api/file-hash'
import { fmtSize } from '../../api/types'
import { oemRequestError } from '../api/requestError'
import { isQuietRequestError } from '../../api/quietRequest'
import { waitOutRateLimit } from '../../utils/waitOutRateLimit'
import { useOem } from '../OemContext'
import { acceptAttribute, splitSupported, unsupportedMessage } from '../../utils/uploadExtensions'
import { retainActiveUpload } from '../../components/uploadActivity'
import type { BackgroundUploadItem } from '../../components/BackgroundUploadChip'

type Phase = 'queued' | 'hashing' | 'uploading' | 'merging' | 'cancelling' | 'done' | 'failed'

interface Entry {
  key: number
  file: File
  phase: Phase
  percent: number
  error?: string
  /** 超过每分钟上传限次，正在等下一轮。 */
  throttled?: boolean
  md5?: string
  session?: {
    id: string
    chunkSize: number
    totalChunks: number
    uploadedChunks: number[]
    mergeReady: boolean
  }
}

/** `cancelled`: the user cancelled a file while it was uploading, which is not a failure. */
export type UploadAllResult = 'done' | 'failed' | 'cancelled'

export interface OemUploaderHandle {
  /** Uploads queued and failed files only. Successfully merged files are never repeated. */
  uploadAll(transferId?: number): Promise<UploadAllResult>
  /** Forgets server sessions after the draft was deleted; every local file is queued again. */
  resetForNewDraft(): void
  hasFiles(): boolean
  isBusy(): boolean
}

interface Props {
  /** Detail pages provide an existing draft id. Creation dialogs provide it to uploadAll after creating the draft. */
  transferId?: number
  deferred?: boolean
  disabled?: boolean
  onUploaded?: () => void
  onBusyChange?: (busy: boolean) => void
  onQueueChange?: (fileCount: number) => void
  /** 每个文件当前的进度，供弹窗收起后在页面角落显示。 */
  onProgressChange?: (items: BackgroundUploadItem[]) => void
}

let nextKey = 0

const CHUNK_RETRIES = 2
const CHUNK_RETRY_BASE_MS = 500
const ABORT_RETRY_DELAYS = [500, 1000, 2000, 3000]
const TRANSIENT_CODES = new Set(['ERR_NETWORK', 'ECONNABORTED', 'ETIMEDOUT', 'ECONNRESET'])

function statusOf(error: unknown): number | undefined {
  return (error as { response?: { status?: number } })?.response?.status
}

/** Network drops, timeouts and gateway/server hiccups are worth an automatic chunk retry. */
function isTransient(error: unknown): boolean {
  const status = statusOf(error)
  if (status !== undefined) return status === 408 || status === 429 || status >= 500
  return TRANSIENT_CODES.has((error as { code?: string })?.code ?? '')
}

/**
 * The server rejected the chunk because its bytes did not match the declared `X-Chunk-SHA256`
 * (corrupted in transit or the local file changed while being read). Worth one re-read and resend.
 */
function isDigestMismatch(error: unknown): boolean {
  const response = (error as { response?: { status?: number; data?: { message?: string } } })?.response
  return response?.status === 400 && /SHA-?256.*(校验失败|不一致|不匹配|mismatch)/i.test(response.data?.message ?? '')
}

/** The server no longer knows the upload session (expired and purged, or its draft is gone). */
function isSessionGone(error: unknown): boolean {
  const status = statusOf(error)
  return status === 404 || status === 410
}

function wait(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal.aborted) {
      reject(new Error('aborted'))
      return
    }
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', onAbort)
      resolve()
    }, ms)
    const onAbort = () => {
      clearTimeout(timer)
      reject(new Error('aborted'))
    }
    signal.addEventListener('abort', onAbort, { once: true })
  })
}

/** 会话正在合并时服务端用 409 拒绝放弃：客户端断开后合并很快停下，隔一会儿再试。 */
async function abortOnceMergeStops(abort: () => Promise<unknown>) {
  for (let attempt = 0; ; attempt++) {
    try {
      await abort()
      return
    } catch (error) {
      if (statusOf(error) !== 409 || attempt >= ABORT_RETRY_DELAYS.length) throw error
      await new Promise((resolve) => setTimeout(resolve, ABORT_RETRY_DELAYS[attempt]))
    }
  }
}

function errorMessage(error: unknown): string {
  return oemRequestError(error, '上传失败，可重试同一文件并从断点续传')
}

/**
 * Resumable upload queue. Creation dialogs keep files local until the user submits;
 * existing draft pages upload immediately. Both paths retry only failed files and
 * let the server identify already uploaded chunks by the whole-file MD5.
 */
const OemUploader = forwardRef<OemUploaderHandle, Props>(function OemUploader({
  transferId,
  deferred = false,
  disabled = false,
  onUploaded,
  onBusyChange,
  onQueueChange,
  onProgressChange,
}, ref) {
  const { api } = useOem()
  const input = useRef<HTMLInputElement>(null)
  const entriesRef = useRef<Entry[]>([])
  const chooseLocked = useRef(false)
  // Files the user cancelled while they were being processed (uploadAll must not report those as failures).
  const cancelledKeys = useRef(new Set<number>())
  const [entries, setEntries] = useState<Entry[]>([])
  const [dragging, setDragging] = useState(false)
  const [allowedExtensions, setAllowedExtensions] = useState<string[] | null>(null)
  const busy = entries.some((entry) => ['hashing', 'uploading', 'merging', 'cancelling'].includes(entry.phase))

  useEffect(() => {
    // Unknown rules (request failed / not loaded) never block a pick; the server still validates.
    let cancelled = false
    void Promise.resolve(api.uploadRules?.()).then((rules) => { if (!cancelled && rules) setAllowedExtensions(rules.allowedExtensions) }).catch(() => undefined)
    return () => { cancelled = true }
  }, [api])
  useEffect(() => { entriesRef.current = entries }, [entries])
  useEffect(() => { onBusyChange?.(busy) }, [busy, onBusyChange])
  useEffect(() => { onQueueChange?.(entries.length) }, [entries.length, onQueueChange])
  useEffect(() => {
    onProgressChange?.(entries.map((entry) => ({
      key: entry.key, name: entry.file.name, percent: entry.phase === 'done' ? 100 : entry.percent,
      status: { queued: '等待发送', hashing: '校验中', uploading: '上传中', merging: '合并中', cancelling: '取消中', done: '已完成', failed: '失败' }[entry.phase],
      failed: entry.phase === 'failed',
    })))
  }, [entries, onProgressChange])
  useEffect(() => (busy ? retainActiveUpload() : undefined), [busy])

  // One controller per active file: cancelling a single file or unmounting aborts in-flight work.
  const unmounted = useRef(false)
  const controllers = useRef<Map<number, AbortController>>(new Map())
  useEffect(() => {
    unmounted.current = false
    const activeControllers = controllers.current
    return () => {
      unmounted.current = true
      for (const controller of activeControllers.values()) controller.abort()
      activeControllers.clear()
    }
  }, [])

  const patch = (key: number, value: Partial<Entry>) => {
    if (unmounted.current) return
    setEntries((list) => {
      const next = list.map((entry) => (entry.key === key ? { ...entry, ...value } : entry))
      entriesRef.current = next
      return next
    })
  }

  /**
   * Sends one chunk with its SHA-256 digest. Transient failures back off and retry; a digest
   * mismatch re-reads the slice from the file, re-hashes and resends once. Every attempt is
   * quiet: the global HTTP toast stays silent and uploadOne reports the item's final failure once.
   */
  const putChunkWithRetry = async (
    sessionId: string, index: number, file: File, start: number, end: number, hasher: ChunkHasher, signal: AbortSignal,
  ) => {
    let transientRetries = 0
    let digestRetried = false
    for (;;) {
      const blob = file.slice(start, end)
      const sha256 = await hasher.sha256(blob)
      if (signal.aborted) throw new Error('aborted')
      try {
        await api.putChunk(sessionId, index, blob, sha256, signal, { quietNetworkError: true, quietClientError: true })
        return
      } catch (error) {
        if (signal.aborted) throw error
        if (isDigestMismatch(error) && !digestRetried) {
          digestRetried = true
          continue
        }
        if (transientRetries >= CHUNK_RETRIES || !isTransient(error)) throw error
        await wait(CHUNK_RETRY_BASE_MS * 2 ** transientRetries, signal)
        transientRetries++
      }
    }
  }

  const uploadOne = async (file: File, key: number, draftId: number): Promise<boolean> => {
    const controller = new AbortController()
    controllers.current.set(key, controller)
    const { signal } = controller
    const saved = entriesRef.current.find((entry) => entry.key === key)
    let md5 = saved?.md5
    let session = saved?.session
    // A resumed session the server no longer knows (404/410) is dropped and re-initialised once.
    // Merged-ready sessions are never re-created: their merge may already have produced the file.
    let mayRecreateSession = Boolean(session && !session.mergeReady)
    let hasher: ChunkHasher | undefined
    const onAbort = () => { hasher?.dispose() }
    signal.addEventListener('abort', onAbort, { once: true })
    try {
      for (;;) {
        try {
          if (!md5) {
            patch(key, { phase: 'hashing', error: undefined, percent: 0 })
            // Cancelling the item or unmounting aborts the signal, which also terminates the hashing worker.
            md5 = await fileMd5(file, () => signal.aborted, (fraction) => {
              if (!signal.aborted) patch(key, { percent: Math.round(fraction * 100) })
            })
            if (signal.aborted) return false
            patch(key, { md5 })
          }
          if (!session) {
            patch(key, { phase: 'uploading', error: undefined, percent: 0 })
            const body = { fileName: file.name, fileSize: file.size, fileMd5: md5 }
            const init = await waitOutRateLimit(
              () => api.initUpload(draftId, body, signal, { quietNetworkError: true }),
              () => patch(key, { throttled: true }), (ms) => wait(ms, signal))
            patch(key, { throttled: false })
            if (signal.aborted) {
              void api.abortUpload(init.sessionId).catch(() => undefined)
              return false
            }
            session = {
              id: init.sessionId,
              chunkSize: init.chunkSize,
              totalChunks: init.totalChunks,
              uploadedChunks: [...init.uploadedChunks],
              mergeReady: false,
            }
            patch(key, { session })
          }
          const done = new Set(session.uploadedChunks)
          if (!session.mergeReady) {
            const initialPercent = session.totalChunks === 0 ? 100 : Math.round((done.size / session.totalChunks) * 100)
            patch(key, { phase: 'uploading', error: undefined, percent: initialPercent })
            for (let index = 0; index < session.totalChunks; index++) {
              if (!done.has(index)) {
                hasher ??= createChunkHasher()
                await putChunkWithRetry(session.id, index, file, index * session.chunkSize,
                  Math.min(file.size, (index + 1) * session.chunkSize), hasher, signal)
                if (signal.aborted) return false
                done.add(index)
                session = { ...session, uploadedChunks: [...done] }
                patch(key, { session })
              }
              patch(key, { percent: session.totalChunks === 0 ? 100 : Math.round((done.size / session.totalChunks) * 100) })
            }
            session = { ...session, mergeReady: true }
            patch(key, { session })
          }
          patch(key, { phase: 'merging' })
          // Merge is idempotent for a session. Reusing this id is essential when its response is lost.
          await api.merge(session.id, signal)
          if (signal.aborted) return false
          patch(key, { phase: 'done', percent: 100 })
          onUploaded?.()
          return true
        } catch (error) {
          if (signal.aborted) return false
          if (mayRecreateSession && isSessionGone(error)) {
            mayRecreateSession = false
            session = undefined
            patch(key, { session: undefined, percent: 0 })
            continue
          }
          const message = errorMessage(error)
          // Quieted chunk requests left the user-facing report to us: one toast per failed item.
          if (isQuietRequestError(error) && !unmounted.current) Message.error(`「${file.name}」${message}`)
          patch(key, { phase: 'failed', error: message })
          return false
        }
      }
    } finally {
      signal.removeEventListener('abort', onAbort)
      hasher?.dispose()
      if (controllers.current.get(key) === controller) controllers.current.delete(key)
    }
  }

  const uploadSelected = async (selected: Entry[], draftId: number) => {
    for (const entry of selected) {
      if (!entriesRef.current.some((item) => item.key === entry.key)) continue
      await uploadOne(entry.file, entry.key, draftId)
    }
  }

  const uploadAll = async (draftId = transferId): Promise<UploadAllResult> => {
    if (!draftId) throw new Error('请重新提交')
    if (entriesRef.current.some((entry) => ['hashing', 'uploading', 'merging', 'cancelling'].includes(entry.phase))) return 'failed'
    const pending = entriesRef.current.filter((entry) => entry.phase === 'queued' || entry.phase === 'failed')
    let failed = false
    let cancelled = false
    for (const entry of pending) {
      if (!entriesRef.current.some((item) => item.key === entry.key)) { cancelled = true; continue }
      if (!await uploadOne(entry.file, entry.key, draftId)) {
        // A cancelled file is removed from the queue; a failed one stays with its error.
        if (cancelledKeys.current.delete(entry.key) || !entriesRef.current.some((item) => item.key === entry.key)) cancelled = true
        else failed = true
      }
    }
    return failed ? 'failed' : cancelled ? 'cancelled' : 'done'
  }

  const resetForNewDraft = () => {
    if (unmounted.current) return
    setEntries((list) => {
      const next = list.map((entry) => ({ key: entry.key, file: entry.file, md5: entry.md5, phase: 'queued' as const, percent: 0 }))
      entriesRef.current = next
      return next
    })
  }

  useImperativeHandle(ref, () => ({
    uploadAll,
    resetForNewDraft,
    hasFiles: () => entriesRef.current.length > 0,
    isBusy: () => entriesRef.current.some((entry) => ['hashing', 'uploading', 'merging', 'cancelling'].includes(entry.phase)),
  }))

  const choose = async (files: FileList | File[] | null) => {
    if (!files?.length || chooseLocked.current || busy || disabled) return
    chooseLocked.current = true
    try {
      const { accepted, rejected } = splitSupported(Array.from(files), allowedExtensions)
      if (rejected.length > 0) Message.error(unsupportedMessage(rejected))
      if (input.current) input.current.value = ''
      if (accepted.length === 0) return
      const queued = accepted.map((file) => ({ key: ++nextKey, file, phase: 'queued' as const, percent: 0 }))
      const next = [...entriesRef.current, ...queued]
      entriesRef.current = next
      setEntries(next)
      if (input.current) input.current.value = ''
      if (!deferred && transferId) await uploadSelected(queued, transferId)
    } finally {
      chooseLocked.current = false
    }
  }

  const removeLocal = (key: number) => {
    if (unmounted.current) return
    setEntries((list) => {
      const next = list.filter((entry) => entry.key !== key)
      entriesRef.current = next
      return next
    })
  }

  const remove = async (entry: Entry) => {
    if (entry.session) {
      patch(entry.key, { phase: 'cancelling', error: undefined })
      try {
        await api.abortUpload(entry.session.id)
      } catch (error) {
        // A session the server no longer knows has nothing left to cancel.
        if (!isSessionGone(error)) {
          // A completed merge is rejected here; the merged file stays on the draft and can be removed there.
          patch(entry.key, { phase: 'failed', error: `取消上传失败：${errorMessage(error)}` })
          return
        }
      }
    }
    removeLocal(entry.key)
  }

  const cancelActive = async (entry: Entry) => {
    cancelledKeys.current.add(entry.key)
    controllers.current.get(entry.key)?.abort()
    const latest = entriesRef.current.find((item) => item.key === entry.key)
    if (!latest) return
    if (latest.session && !latest.session.mergeReady) {
      patch(latest.key, { phase: 'cancelling', error: undefined })
      try {
        await api.abortUpload(latest.session.id)
      } catch (error) {
        if (!isSessionGone(error)) {
          patch(latest.key, { phase: 'failed', error: `取消上传失败：${errorMessage(error)}` })
          return
        }
      }
    } else if (latest.session?.mergeReady && deferred) {
      // 新建弹窗里取消后整张草稿会被删掉，合并结果随之清除，不必等放弃的结果。
      void api.abortUpload(latest.session.id).catch(() => undefined)
    } else if (latest.session?.mergeReady) {
      // 已有草稿上，文件可能已经或即将挂上去：确认放弃之前条目留在“正在取消”，发送按钮随之停用。
      patch(latest.key, { phase: 'cancelling', error: undefined })
      const sessionId = latest.session.id
      try {
        await abortOnceMergeStops(() => api.abortUpload(sessionId, { quietConflict: true }))
      } catch (error) {
        if (!isSessionGone(error)) {
          const message = `取消上传失败：${errorMessage(error)}`
          if (!unmounted.current) Message.warning(`「${latest.file.name}」${message}。请在附件列表中核对`)
          patch(latest.key, { phase: 'failed', error: message })
          onUploaded?.()
          return
        }
      }
    }
    removeLocal(latest.key)
  }

  const retry = (entry: Entry) => {
    if (transferId && !busy && !disabled) void uploadSelected([entry], transferId)
  }

  const label = (entry: Entry) => ({
    queued: '等待提交',
    hashing: entry.percent > 0 ? `正在校验文件 ${entry.percent}%` : '正在校验文件…',
    uploading: entry.throttled ? '文件较多，稍后自动继续…' : `上传中 ${entry.percent}%`,
    merging: '服务端合并中…',
    cancelling: '正在取消上传…',
    done: '上传完成',
    failed: entry.error ?? '上传失败',
  })[entry.phase]

  const canChoose = !busy && !disabled
  return (
    <div className="oem-uploader">
      <input ref={input} aria-label="选择文件" type="file" multiple hidden disabled={!canChoose}
        accept={acceptAttribute(allowedExtensions)}
        onChange={(event) => void choose(event.target.files)} />
      <div
        className={`upload-dropzone${dragging ? ' is-active' : ''}${canChoose ? '' : ' is-disabled'}`}
        role="button"
        tabIndex={canChoose ? 0 : -1}
        aria-label="拖放或点击选择文件"
        aria-disabled={!canChoose}
        onClick={() => { if (canChoose) input.current?.click() }}
        onKeyDown={(event) => {
          if (canChoose && (event.key === 'Enter' || event.key === ' ')) {
            event.preventDefault()
            input.current?.click()
          }
        }}
        onDragOver={(event) => { event.preventDefault(); if (canChoose) setDragging(true) }}
        onDragLeave={() => setDragging(false)}
        onDrop={(event) => {
          event.preventDefault()
          setDragging(false)
          if (canChoose) void choose(event.dataTransfer.files)
        }}
        style={{ cursor: canChoose ? 'pointer' : 'not-allowed' }}
      >
        <span>
          <IconUpload style={{ marginRight: 8 }} />
          <Typography.Text>{busy ? '正在上传，请稍候' : '拖放文件到这里，或点击选择多个文件'}</Typography.Text>
        </span>
      </div>
      <Space direction="vertical" style={{ width: '100%', marginTop: entries.length ? 12 : 0 }}>
        {entries.map((entry) => (
          <div key={entry.key}>
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8 }}>
              <span style={{ flex: '1 1 0', minWidth: 0, overflowWrap: 'anywhere' }}>
                <Typography.Text>{entry.file.name}</Typography.Text>
                <Typography.Text type="secondary" style={{ marginLeft: 8 }}>{fmtSize(entry.file.size)}</Typography.Text>
              </span>
              {(entry.phase === 'hashing' || entry.phase === 'uploading' || entry.phase === 'merging') && (
                <Button type="text" size="mini" status="danger" icon={<IconClose />}
                  aria-label={`取消「${entry.file.name}」`} onClick={(event) => { event.stopPropagation(); void cancelActive(entry) }}>取消</Button>
              )}
              {(entry.phase === 'queued' || entry.phase === 'failed') && !busy && !disabled && (
                <Space size={4}>
                  {entry.phase === 'failed' && !deferred && transferId && (
                    <Button type="text" size="mini" icon={<IconRefresh />}
                      aria-label={`重试「${entry.file.name}」`} onClick={(event) => { event.stopPropagation(); retry(entry) }}>重试</Button>
                  )}
                  <Button type="text" size="mini" status="danger" icon={<IconClose />}
                    aria-label={`移除「${entry.file.name}」`} onClick={(event) => { event.stopPropagation(); void remove(entry) }} />
                </Space>
              )}
            </div>
            <Progress
              percent={entry.phase === 'done' ? 100 : entry.percent}
              status={entry.phase === 'failed' ? 'error' : entry.phase === 'done' ? 'success' : 'normal'}
              formatText={() => (entry.phase === 'failed' ? '失败' : label(entry))}
            />
            {entry.phase === 'failed' && <Typography.Text type="error" role="alert" style={{ overflowWrap: 'anywhere' }}>{entry.error ?? '上传失败'}</Typography.Text>}
            {entry.phase === 'failed' && entry.session?.mergeReady && (
              <Typography.Text type="secondary">合并结果尚未确认，请重试。移除前请确认附件列表中没有该文件。</Typography.Text>
            )}
          </div>
        ))}
      </Space>
    </div>
  )
})

export default OemUploader
