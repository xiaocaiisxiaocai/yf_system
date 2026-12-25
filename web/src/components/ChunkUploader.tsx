import { useEffect, useRef, useState, type DragEvent as ReactDragEvent } from 'react'
import { Alert, Button, Input, Modal, Progress, Typography, Message, Space } from '@arco-design/web-react'
import { IconUpload, IconClose } from '@arco-design/web-react/icon'
import { fmtSize } from '../api/types'
import { acceptAttribute, splitSupported, unsupportedMessage } from '../utils/uploadExtensions'
import { createChunkHasher, fileMd5, uploadFingerprint } from '../api/file-hash'
import {
  abortUpload,
  fetchAllowedExtensions,
  initUpload,
  mergeUpload,
  putUploadChunk,
  submitUploadMd5,
} from '../api/uploads'
import { hasRequiredMaterial, isRequiredMaterial } from '../utils/uploadMaterialRules'
import UploadMaterialGuide, { type UploadDirection } from './UploadMaterialGuide'
import { retainActiveUpload } from './uploadActivity'
import BackgroundUploadChip from './BackgroundUploadChip'

interface Props {
  projectId: number
  visible: boolean
  onClose: () => void
  /** 每个文件合并成功后触发一次，用于刷新文件列表。 */
  onDone: () => void
  /** 整批文件全部确认上传成功、且没有取消或移除时触发一次。 */
  onAllUploaded?: () => void
  /** 供应商共用账号上传时显示签名框（提供人姓名）；每次打开对话框都是空的，需要重新输入。 */
  requireSignature?: boolean
  /** 上传方向：C2S（公司发给供应商）校验资料要求，S2C（供应商发给公司）只展示资料示例。 */
  direction?: UploadDirection
}

type Phase =
  | 'queued' | 'interrupted' | 'hashing' | 'uploading' | 'merging'
  | 'merge-uncertain' | 'merge-invalid' | 'cancelling' | 'cancel-failed'
  | 'done' | 'cancelled' | 'rejected'

const LOCKING_PHASES: Phase[] = ['merging', 'cancelling']

interface Attempt {
  running: boolean
  cancelled: boolean
  cancelling: boolean
  /** 上一次放弃请求没有得到确认。 */
  cancelFailed?: boolean
  merging: boolean
  mergePending?: boolean
  mergeInvalid?: boolean
  sessionId?: string
  controller: AbortController
  finished: Promise<void>
  finish: () => void
}

interface Entry {
  key: string
  file: File
  phase: Phase
  percent: number
  /** 已开始但在等待并发名额，尚未计算校验值。 */
  waiting?: boolean
  /** 等待同批必需资料（Excel、STEP/压缩文件）建立上传会话或完成合并（公司发给供应商时服务端要求先有这些资料）。 */
  awaitingMaterial?: boolean
  /** 服务端业务规则拒绝（初始化或合并时的 4xx）的提示；此状态不可续传。 */
  rejectedMessage?: string
}

interface RunOptions {
  /** 必需资料以外的文件在此之后才初始化上传。 */
  materialGate?: Promise<void>
  /** 必需资料以外的文件在此之后才请求合并：服务端合并时只认已合并的资料文件，不认进行中的会话。 */
  mergeGate?: Promise<void>
  /** 必需资料的上传会话建立后调用。 */
  onInitialized?: () => void
}

function waitForGate(gate: Promise<void>, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    if (signal.aborted) return resolve()
    const done = () => { signal.removeEventListener('abort', done); resolve() }
    signal.addEventListener('abort', done, { once: true })
    void gate.then(done)
  })
}

let nextEntryKey = 0

/** 同一批次最多同时上传的文件数；其余文件排队，避免挤占浏览器连接与主线程。 */
const MAX_CONCURRENT_FILES = 2
/** 所有文件合计的分片请求上限，给普通 API 与实时连接保留浏览器连接。 */
const MAX_CONCURRENT_CHUNKS = 4
/** 单个分片遇到网络抖动等暂时性错误时的总尝试次数（含首次）。 */
const CHUNK_ATTEMPTS = 3

type Release = () => void

/** 可中止的并发名额：等待中的尝试被取消时立即返回 undefined，不占用名额。 */
function createUploadSlots(limit: number) {
  let active = 0
  const waiters = new Set<() => void>()
  const release = () => {
    active--
    const next = waiters.values().next().value
    if (next) { waiters.delete(next); next() }
  }
  const grant = (): Release => {
    active++
    let released = false
    return () => { if (!released) { released = true; release() } }
  }
  return {
    /** immediate 为 false 时表示需要排队等待。 */
    acquire(signal: AbortSignal, onWait: () => void): Promise<Release | undefined> {
      if (signal.aborted) return Promise.resolve(undefined)
      if (active < limit) return Promise.resolve(grant())
      onWait()
      return new Promise((resolve) => {
        const onAbort = () => { waiters.delete(waiter); resolve(undefined) }
        const waiter = () => { signal.removeEventListener('abort', onAbort); resolve(grant()) }
        waiters.add(waiter)
        signal.addEventListener('abort', onAbort, { once: true })
      })
    },
  }
}

/** 断网、超时、限流和服务端错误可以重试；业务拒绝（4xx）与主动取消不重试。分片写入在服务端是幂等的。 */
function isTransientUploadError(error: unknown): boolean {
  const failure = error as { code?: string; response?: { status?: number } }
  if (failure?.code === 'ERR_CANCELED') return false
  const status = failure?.response?.status
  if (typeof status === 'number') return status === 408 || status === 429 || status >= 500
  return failure?.code === 'ERR_NETWORK' || failure?.code === 'ECONNABORTED' || failure?.code === 'ETIMEDOUT'
}

function abortableDelay(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    const done = () => { clearTimeout(timer); signal.removeEventListener('abort', done); resolve() }
    const timer = setTimeout(done, ms)
    signal.addEventListener('abort', done, { once: true })
  })
}

function isDefinitiveIntegrityFailure(error: unknown): boolean {
  const response = (error as { response?: { status?: number; data?: { message?: unknown } } })?.response
  const message = response?.data?.message
  return response?.status === 400
    && typeof message === 'string'
    && /^(合并文件大小不符|文件 MD5 校验失败)/.test(message)
}

/** 服务端按业务规则拒绝的错误：初始化或合并阶段出现即终止，续传不会改变结果。 */
class UploadRejectedError extends Error {}

const REJECTION_STATUSES = new Set([400, 403, 404, 413, 422])

/** 初始化或合并返回的业务拒绝（4xx，不含会话冲突、限流、超时和完整性失败）；返回服务端提示。 */
function businessRejectionMessage(error: unknown, stage: 'init' | 'merge'): string | undefined {
  const failure = error as { code?: string; response?: { status?: number; data?: { message?: unknown } } }
  if (failure?.code === 'ERR_CANCELED') return undefined
  const status = failure?.response?.status
  if (typeof status !== 'number' || !REJECTION_STATUSES.has(status)) return undefined
  // 合并时 404 表示会话状态未知（可能已过期或已提交），保留“结果待确认”流程。
  if (stage === 'merge' && status === 404) return undefined
  if (isDefinitiveIntegrityFailure(error)) return undefined
  const message = failure.response?.data?.message
  return typeof message === 'string' && message.trim() ? message : '服务端拒绝了该文件'
}

function phaseLabel(phase: Phase, percent: number, waiting = false, awaitingMaterial = false): string {
  switch (phase) {
    case 'queued':
      if (awaitingMaterial) return '等待同批 Excel 与 STEP/压缩文件开始上传'
      return waiting ? '排队中，前面的文件完成后自动开始' : '待上传'
    case 'interrupted': return '上传中断，可点击重新上传从断点续传'
    case 'hashing': return `正在校验文件内容 ${percent}%`
    case 'uploading':
      if (awaitingMaterial) return '等待同批 Excel 与 STEP/压缩文件上传完成'
      return `分片上传中 ${percent}%（中断后可续传）`
    case 'merging': return '服务端合并校验中…'
    case 'merge-uncertain': return '结果待确认，重试不会重复上传'
    case 'merge-invalid': return '完整性校验失败，需清理后重新上传'
    case 'cancelling': return '正在取消…'
    case 'cancel-failed': return '取消未确认，请重试'
    case 'done': return '已完成'
    case 'cancelled': return '已取消'
    case 'rejected': return '服务端拒绝，未上传'
    default: return ''
  }
}

const UPLOAD_DONE_MESSAGE_ID = 'chunk-upload-done'

export default function ChunkUploader({ projectId, visible, onClose, onDone, onAllUploaded, requireSignature, direction }: Props) {
  const [signerName, setSignerName] = useState('')
  // 初始化在异步流程里读取签名，用 ref 取到点击上传时的最新值。
  // 共用账号每次打开对话框都要重新签名，不沿用上一次的姓名。
  useEffect(() => { if (visible) setSignerName('') }, [visible])
  const signerRef = useRef(signerName)
  useEffect(() => { signerRef.current = signerName }, [signerName])
  const [entries, setEntries] = useState<Entry[]>([])
  // 同一批的完成提示合并成一条并原地更新，避免多文件上传时堆满页面。
  const entriesRef = useRef<Entry[]>([])
  useEffect(() => { entriesRef.current = entries }, [entries])
  const completedRef = useRef(0)
  const attemptsRef = useRef<Map<string, Attempt>>(new Map())
  const fileInputRef = useRef<HTMLInputElement>(null)
  const batchNotifiedRef = useRef(false)
  const batchStartedRef = useRef(false)
  const batchCancelledRef = useRef(false)
  const closingRef = useRef(false)
  const mountedRef = useRef(true)
  /** 本批已提示过的拒绝原因：同一原因只弹一次，逐个文件的原因显示在各自行内。 */
  const rejectionToastsRef = useRef<Set<string>>(new Set())
  const [closing, setClosing] = useState(false)
  // 上传进行中关闭弹窗不会中断上传：弹窗收起，右下角留一个入口。
  const [minimized, setMinimized] = useState(false)
  const [dragOver, setDragOver] = useState(false)
  const [allowedExtensions, setAllowedExtensions] = useState<string[] | null>(null)
  useEffect(() => {
    // Unknown rules (request failed / not loaded) never block a pick; the server still validates.
    let cancelled = false
    void Promise.resolve(fetchAllowedExtensions?.()).then((list) => { if (!cancelled && list) setAllowedExtensions(list) }).catch(() => undefined)
    return () => { cancelled = true }
  }, [])
  const dragDepth = useRef(0)
  const uploadSlots = useRef(createUploadSlots(MAX_CONCURRENT_FILES)).current
  const chunkUploadSlots = useRef(createUploadSlots(MAX_CONCURRENT_CHUNKS)).current

  const locking = closing || entries.some((e) => LOCKING_PHASES.includes(e.phase))
  // 正在校验或传输时关闭弹窗不会取消上传：弹窗收起到后台继续。
  const backgroundable = !closing && entries.some((e) => e.phase === 'hashing' || e.phase === 'uploading')
  // 收起期间一批文件可能暂时都不在上传（例如等待同批资料就绪）；只有全部停下来（完成、失败、待确认）才把弹窗叫回来。
  const batchRunning = entries.some((e) => e.phase === 'hashing' || e.phase === 'uploading' || e.phase === 'merging' || e.phase === 'queued')
  useEffect(() => { if (minimized && !batchRunning) setMinimized(false) }, [minimized, batchRunning])
  const companyRules = direction === 'C2S'
  const pending = entries.filter((e) => e.phase === 'queued' || e.phase === 'interrupted')
  const hasQueued = pending.length > 0
  // 公司发给供应商：本批（不含已取消或被拒绝的文件）必须同时有动作流程 Excel 与 STEP 或压缩文件才能上传。
  const missingMaterial = companyRules && hasQueued && !hasRequiredMaterial(entries
    .filter((e) => e.phase !== 'cancelled' && e.phase !== 'rejected').map((e) => e.file.name))
  const missingSignature = Boolean(requireSignature && hasQueued && !signerName.trim())
  const canAddMore = !locking && entries.every((e) => e.phase === 'queued' || e.phase === 'interrupted' || e.phase === 'rejected')

  const patchEntry = (key: string, patch: Partial<Entry>) =>
    setEntries((list) => list.map((e) => (e.key === key ? { ...e, ...patch } : e)))

  const resetAll = () => {
    if (fileInputRef.current) fileInputRef.current.value = ''
    attemptsRef.current.clear()
    batchNotifiedRef.current = false
    batchStartedRef.current = false
    batchCancelledRef.current = false
    rejectionToastsRef.current.clear()
    completedRef.current = 0
    setEntries([])
  }

  useEffect(() => {
    mountedRef.current = true
    const attempts = attemptsRef.current
    return () => {
      mountedRef.current = false
      // 离开页面时中止所有进行中的尝试，但保留服务端会话以便其他页面续传。
      for (const attempt of attempts.values()) {
        attempt.cancelled = true
        attempt.controller.abort()
      }
      attempts.clear()
    }
  }, [])

  useEffect(() => {
    const busy = entries.some((entry) => entry.phase === 'hashing' || entry.phase === 'uploading' || entry.phase === 'merging')
    if (!busy) return undefined
    return retainActiveUpload()
  }, [entries])

  // 只有确认成功的文件可以计入整批完成；取消、清理或结果未知不等于交付成功。
  useEffect(() => {
    if (entries.length === 0 || batchNotifiedRef.current || closingRef.current) return
    if (entries.every((e) => e.phase === 'done')) {
      batchNotifiedRef.current = true
      if (!batchCancelledRef.current) onAllUploaded?.()
      resetAll()
      onClose()
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [entries])

  const reject = (key: string, message: string) => {
    patchEntry(key, { phase: 'rejected', rejectedMessage: message, waiting: false, awaitingMaterial: false })
    if (rejectionToastsRef.current.has(message)) return
    rejectionToastsRef.current.add(message)
    Message.error(message)
  }

  const confirmMerge = async (key: string, attempt: Attempt, fileName: string) => {
    if (attemptsRef.current.get(key) !== attempt || attempt.cancelled || attempt.merging || !attempt.sessionId) return
    attempt.merging = true
    attempt.mergePending = true
    attempt.mergeInvalid = false
    patchEntry(key, { phase: 'merging' })
    try {
      await mergeUpload(attempt.sessionId, { quietClientError: true })
      if (attemptsRef.current.get(key) !== attempt || attempt.cancelled) return
      attempt.mergePending = false
      patchEntry(key, { phase: 'done', percent: 100 })
      completedRef.current += 1
      const total = entriesRef.current.length
      Message.success({
        id: UPLOAD_DONE_MESSAGE_ID,
        content: total <= 1
          ? `「${fileName}」上传完成`
          : completedRef.current >= total ? `${total} 个文件已全部上传` : `已上传 ${completedRef.current}/${total} 个文件`,
      })
      onDone()
    } catch (error) {
      if (attemptsRef.current.get(key) === attempt && !attempt.cancelled) {
        const rejection = businessRejectionMessage(error, 'merge')
        if (rejection !== undefined) {
          // 合并时服务端复核业务规则（如资料要求）失败：终态拒绝，不提供重试确认。
          attempt.mergePending = false
          reject(key, rejection)
        } else if (isDefinitiveIntegrityFailure(error)) {
          attempt.mergePending = false
          attempt.mergeInvalid = true
          patchEntry(key, { phase: 'merge-invalid' })
          Message.warning(`「${fileName}」完整性校验失败，请清理后重新上传`)
        } else {
          patchEntry(key, { phase: 'merge-uncertain' })
          Message.warning(`「${fileName}」上传结果待确认，请重试确认`)
        }
      }
    } finally {
      attempt.merging = false
    }
  }

  const runEntry = async (key: string, file: File, options: RunOptions = {}) => {
    const previous = attemptsRef.current.get(key)
    if (closingRef.current || previous?.running || previous?.merging || previous?.cancelling || previous?.mergePending) return
    let finish!: () => void
    const finished = new Promise<void>((resolve) => { finish = resolve })
    const attempt: Attempt = { running: true, sessionId: previous?.sessionId, cancelled: false, cancelling: false, merging: false, controller: new AbortController(), finished, finish }
    attemptsRef.current.set(key, attempt)
    const isCurrent = () => attemptsRef.current.get(key) === attempt && !attempt.cancelled
    let release: Release | undefined
    let chunkHasher: ReturnType<typeof createChunkHasher> | undefined
    try {
      if (options.materialGate) {
        patchEntry(key, { awaitingMaterial: true })
        await waitForGate(options.materialGate, attempt.controller.signal)
        patchEntry(key, { awaitingMaterial: false })
        if (!isCurrent()) return
      }
      release = await uploadSlots.acquire(attempt.controller.signal, () => patchEntry(key, { waiting: true }))
      if (!release || !isCurrent()) return
      chunkHasher = createChunkHasher()
      const activeChunkHasher = chunkHasher
      patchEntry(key, { phase: 'hashing', percent: 0, waiting: false })
      let hashFailure: unknown
      let showHashProgress = true
      const fullMd5 = fileMd5(
        file,
        () => !isCurrent() || attempt.controller.signal.aborted,
        (fraction) => {
          if (showHashProgress && isCurrent()) patchEntry(key, { percent: Math.round(fraction * 100) })
        },
      ).catch((error) => {
        hashFailure = error
        return undefined
      })
      const fingerprint = await uploadFingerprint(file)
      if (!isCurrent()) return
      showHashProgress = false
      patchEntry(key, { phase: 'uploading', percent: 0 })
      const init = await initUpload({
        projectId,
        fileName: file.name,
        fileSize: file.size,
        fileLastModified: file.lastModified,
        fileFingerprint: fingerprint,
        signerName: signerRef.current?.trim() || null,
      }, { quietClientError: true }).catch((error: unknown) => {
        const rejection = businessRejectionMessage(error, 'init')
        if (rejection === undefined) throw error
        if (isCurrent()) reject(key, rejection)
        throw new UploadRejectedError(rejection)
      })
      const sid: string = init.data.sessionId
      attempt.sessionId = sid
      options.onInitialized?.()
      if (!isCurrent()) return
      const chunkSize: number = init.data.chunkSize
      const total: number = init.data.totalChunks
      const remoteDigests = new Map(
        (init.data.uploadedChunks || []).map((chunk) => [chunk.index, chunk.sha256.toLowerCase()]),
      )
      const uploaded = new Set<number>()
      const chunks = Array.from({ length: total }, (_, i) => i)
      let cursor = 0
      let failed = false
      let firstFailure: { reason: unknown } | undefined
      const worker = async () => {
        while (cursor < chunks.length && !failed && isCurrent()) {
          const i = chunks[cursor++]
          const blob = file.slice(i * chunkSize, Math.min((i + 1) * chunkSize, file.size))
          try {
            const chunkDigest = await activeChunkHasher.sha256(blob)
            if (remoteDigests.get(i) !== chunkDigest) {
              for (let attemptNo = 1; ; attemptNo++) {
                let releaseChunk: Release | undefined
                try {
                  releaseChunk = await chunkUploadSlots.acquire(attempt.controller.signal, () => undefined)
                  if (!releaseChunk || !isCurrent()) throw new Error('上传已取消')
                  await putUploadChunk(sid, i, blob, chunkDigest, {
                    signal: attempt.controller.signal,
                    // 仍会自动重试时不弹出错误提示，最后一次失败才提示。
                    quietNetworkError: attemptNo < CHUNK_ATTEMPTS,
                  })
                  break
                } catch (error) {
                  if (attemptNo >= CHUNK_ATTEMPTS || failed || !isCurrent() || !isTransientUploadError(error)) throw error
                  await abortableDelay(1000 * 2 ** (attemptNo - 1), attempt.controller.signal)
                  if (failed || !isCurrent()) throw error
                } finally {
                  releaseChunk?.()
                }
              }
            }
          } catch (error) {
            failed = true
            if (!firstFailure) {
              firstFailure = { reason: error }
              // 一个分片失败即视为本轮并发批次不可用；尽快中止同伴请求，已完成分片保留给下次续传。
              attempt.controller.abort()
            }
            throw error
          }
          if (!isCurrent()) return
          uploaded.add(i)
          patchEntry(key, { percent: Math.round((uploaded.size / total) * 100) })
        }
      }
      const results = await Promise.allSettled(Array.from({ length: Math.min(3, chunks.length) }, () => worker()))
      if (!isCurrent()) return
      if (firstFailure) throw firstFailure.reason
      const failure = results.find((result) => result.status === 'rejected')
      if (failure?.status === 'rejected') throw failure.reason
      const digest = await fullMd5
      if (hashFailure) throw hashFailure
      if (!digest) throw new Error('文件 MD5 计算失败')
      if (!isCurrent()) return
      await submitUploadMd5(sid, digest)
      if (!isCurrent()) return
      if (options.mergeGate) {
        // 等待期间释放并发名额，避免排队中的同批资料文件拿不到名额而互相等待。
        release?.()
        release = undefined
        patchEntry(key, { awaitingMaterial: true })
        await waitForGate(options.mergeGate, attempt.controller.signal)
        patchEntry(key, { awaitingMaterial: false })
        if (!isCurrent()) return
      }
      await confirmMerge(key, attempt, file.name)
    } catch (error) {
      attempt.controller.abort()
      if (isCurrent() && !(error instanceof UploadRejectedError)) {
        patchEntry(key, { phase: 'interrupted' })
      }
    } finally {
      chunkHasher?.dispose()
      release?.()
      patchEntry(key, { waiting: false, awaitingMaterial: false })
      attempt.running = false
      attempt.finish()
    }
  }

  const startAll = async () => {
    if (closingRef.current || locking || missingMaterial || missingSignature) return
    batchStartedRef.current = true
    rejectionToastsRef.current.clear()
    const runnable = entries.filter((entry) => entry.phase === 'queued' || entry.phase === 'interrupted')
    const materials = companyRules ? runnable.filter((entry) => isRequiredMaterial(entry.file.name)) : []
    if (materials.length === 0 || materials.length === runnable.length) {
      await Promise.all(runnable.map((entry) => runEntry(entry.key, entry.file)))
      return
    }
    // 服务端要求公司发给供应商的其它文件初始化时已有 Excel 与 STEP/压缩文件（可用文件或正在上传的会话），
    // 合并时已有合并完成的这两类文件：同批资料文件全部建立会话（或已结束）后其余文件才开始上传，并在同批资料
    // 文件全部结束后再合并；资料文件失败时也放行，由服务端给出明确提示。
    const materialRuns = materials.map((entry) => {
      let initialized!: () => void
      const ready = new Promise<void>((resolve) => { initialized = resolve })
      const run = runEntry(entry.key, entry.file, { onInitialized: initialized }).finally(initialized)
      return { ready, run }
    })
    const materialGate = Promise.all(materialRuns.map((item) => item.ready)).then(() => undefined)
    const mergeGate = Promise.allSettled(materialRuns.map((item) => item.run)).then(() => undefined)
    await Promise.all([
      ...materialRuns.map((item) => item.run),
      ...runnable.filter((entry) => !isRequiredMaterial(entry.file.name))
        .map((entry) => runEntry(entry.key, entry.file, { materialGate, mergeGate })),
    ])
  }

  const cancelEntry = async (key: string): Promise<boolean> => {
    if (batchStartedRef.current) batchCancelledRef.current = true
    const attempt = attemptsRef.current.get(key)
    if (!attempt) {
      setEntries((list) => list.filter((e) => e.key !== key))
      return true
    }
    if (attempt.merging || attempt.cancelling) return false
    if (attempt.mergePending) {
      // 结果未知时只刷新列表；保留可恢复会话，不取消，也不计为成功。
      onDone()
      return true
    }
    attempt.cancelled = true
    attempt.cancelling = true
    attempt.cancelFailed = false
    attempt.controller.abort()
    patchEntry(key, { phase: 'cancelling' })
    await attempt.finished
    if (attemptsRef.current.get(key) !== attempt) return false
    try {
      if (attempt.sessionId) await abortUpload(attempt.sessionId)
      if (attemptsRef.current.get(key) !== attempt) return false
      attemptsRef.current.delete(key)
      patchEntry(key, { phase: 'cancelled' })
      return true
    } catch {
      if (attemptsRef.current.get(key) === attempt) {
        attempt.cancelling = false
        attempt.cancelFailed = true
        patchEntry(key, { phase: 'cancel-failed' })
        Message.warning('无法确认取消结果，请重试取消')
      }
      return false
    }
  }

  const discardInvalid = async (key: string) => {
    const attempt = attemptsRef.current.get(key)
    if (!attempt || !attempt.mergeInvalid || attempt.merging || attempt.cancelling || !attempt.sessionId) return
    batchCancelledRef.current = true
    attempt.cancelled = true
    attempt.cancelling = true
    attempt.controller.abort()
    patchEntry(key, { phase: 'cancelling' })
    await attempt.finished
    if (attemptsRef.current.get(key) !== attempt) return
    try {
      await abortUpload(attempt.sessionId)
      if (attemptsRef.current.get(key) !== attempt) return
      attemptsRef.current.delete(key)
      setEntries((list) => list.filter((e) => e.key !== key))
      Message.info('损坏的上传会话已清理')
    } catch {
      if (attemptsRef.current.get(key) === attempt) {
        attempt.cancelling = false
        patchEntry(key, { phase: 'merge-invalid' })
        Message.warning('清理失败，请重试')
      }
    }
  }

  const removeQueued = async (key: string) => {
    if (closingRef.current) return
    if (await cancelEntry(key)) setEntries((list) => list.filter((e) => e.key !== key))
  }

  const closeAll = async () => {
    if (closingRef.current || locking || [...attemptsRef.current.values()].some((a) => a.merging || a.cancelling)) return
    closingRef.current = true
    batchCancelledRef.current = true
    setClosing(true)
    try {
      const cancellable = entries.filter((e) => e.phase !== 'done' && e.phase !== 'cancelled')
      const results = await Promise.all(cancellable.map((e) => cancelEntry(e.key)))
      if (!mountedRef.current) return
      if (results.some((ok) => !ok)) {
        // 放弃请求可能一直失败（会话已结束、权限已变、断网），重试无效时也要让人能关掉弹窗。
        if ([...attemptsRef.current.values()].some((attempt) => attempt.cancelFailed)) {
          Modal.confirm({
            title: '取消结果未确认，仍要关闭吗？',
            content: '未确认的文件可能已经出现在文件列表里，请关闭后核对；没有传完的上传过期后自动清理。',
            okText: '仍要关闭',
            cancelText: '留在这里',
            onOk: () => { onDone(); resetAll(); onClose() },
          })
        }
        return
      }
      resetAll()
      onClose()
    } finally {
      closingRef.current = false
      if (mountedRef.current) setClosing(false)
    }
  }

  const addFiles = (picked: FileList | File[] | null) => {
    if (!canAddMore || closingRef.current || !picked || picked.length === 0) return
    const { accepted: files, rejected } = splitSupported(Array.from(picked), allowedExtensions)
    if (rejected.length > 0) Message.error(unsupportedMessage(rejected))
    if (files.length === 0) return
    if (entries.length === 0) {
      batchStartedRef.current = false
      batchCancelledRef.current = false
    }
    const additions: Entry[] = Array.from(files).map((file) => ({
      key: `f${++nextEntryKey}`, file, phase: 'queued', percent: 0,
    }))
    setEntries((list) => [...list, ...additions])
    batchNotifiedRef.current = false
  }

  const fileDrag = (event: ReactDragEvent) => {
    const types = event.dataTransfer?.types
    return !!types && Array.from(types).includes('Files')
  }
  const onFileDragEnter = (event: ReactDragEvent<HTMLDivElement>) => {
    if (!fileDrag(event)) return
    event.preventDefault()
    dragDepth.current += 1
    if (canAddMore && !closingRef.current) setDragOver(true)
  }
  const onFileDragOver = (event: ReactDragEvent<HTMLDivElement>) => {
    if (!fileDrag(event)) return
    event.preventDefault()
    event.dataTransfer.dropEffect = canAddMore && !closingRef.current ? 'copy' : 'none'
  }
  const onFileDragLeave = (event: ReactDragEvent<HTMLDivElement>) => {
    if (!fileDrag(event) || dragDepth.current === 0) return
    event.preventDefault()
    dragDepth.current -= 1
    if (dragDepth.current === 0) setDragOver(false)
  }
  const onFileDrop = (event: ReactDragEvent<HTMLDivElement>) => {
    if (!fileDrag(event)) return
    event.preventDefault()
    dragDepth.current = 0
    setDragOver(false)
    addFiles(event.dataTransfer.files)
  }

  const totalCount = entries.length
  const doneCount = entries.filter((e) => e.phase === 'done').length

  return (
    <>
    {minimized && <BackgroundUploadChip title={`文件后台上传中（${doneCount}/${totalCount}）`} onOpen={() => setMinimized(false)}
      items={entries.map((e) => ({ key: e.key, name: e.file.name, percent: e.phase === 'done' ? 100 : e.percent,
        status: e.phase === 'done' ? '已完成' : phaseLabel(e.phase, e.percent, e.waiting, e.awaitingMaterial).split('（')[0], failed: e.phase === 'rejected' || e.phase === 'merge-invalid' }))} />}
    <Modal
      title={totalCount > 0 ? `上传文件（${doneCount}/${totalCount}）` : '上传文件'}
      visible={visible && !minimized}
      onCancel={() => { if (backgroundable) setMinimized(true); else void closeAll() }}
      closable={!locking}
      maskClosable={!locking}
      escToExit={!locking}
      footer={
        locking ? (
          <Button disabled>处理中，请稍候</Button>
        ) : (
          <>
            <Button onClick={closeAll}>关闭</Button>
            {backgroundable && <Button onClick={() => setMinimized(true)}>转入后台继续上传</Button>}
            <Button type="primary" aria-label="上传所选文件" disabled={!hasQueued || missingMaterial || missingSignature} onClick={startAll} icon={<IconUpload />}>
              上传所选文件{hasQueued ? `（${pending.length}）` : ''}
            </Button>
          </>
        )
      }
    >
      <div
        className="upload-dialog-drop"
        onDragEnter={onFileDragEnter}
        onDragOver={onFileDragOver}
        onDragLeave={onFileDragLeave}
        onDrop={onFileDrop}
      >
      {direction && <UploadMaterialGuide direction={direction} />}
      <input
        ref={fileInputRef}
        type="file"
        multiple
        accept={acceptAttribute(allowedExtensions)}
        className="upload-file-input"
        aria-label="选择上传文件"
        hidden
        disabled={!canAddMore}
        onChange={(e) => {
          addFiles(e.target.files)
          if (fileInputRef.current) fileInputRef.current.value = ''
        }}
      />
      <div className={`upload-dropzone${dragOver ? ' is-active' : ''}${canAddMore ? '' : ' is-disabled'}`}>
        <Button icon={<IconUpload />} aria-label="选择文件" disabled={!canAddMore} onClick={() => fileInputRef.current?.click()}>
          {totalCount > 0 ? '继续选择文件' : '选择文件（可多选）'}
        </Button>
        <span className="upload-dropzone-hint">{canAddMore ? '或将文件拖到此处' : '上传进行中，暂不能添加文件'}</span>
      </div>
      {requireSignature && <div style={{ marginTop: 12 }}>
        <Input aria-label="签名" placeholder="签名（提供人姓名）" value={signerName} maxLength={32}
          disabled={!canAddMore} onChange={setSignerName} style={{ maxWidth: 240 }} />
      </div>}
      <div aria-live="polite">
        {missingSignature && (
          <Alert type="info" style={{ marginTop: 12 }}
            content="请先填写签名（提供人姓名），再开始上传文件。" />
        )}
        {missingMaterial && (
          <Alert type="warning" style={{ marginTop: 12 }}
            content="本批需要同时包含动作流程 Excel 和 3D 图（STEP .step/.stp 或 Parasolid .x_t）或压缩文件（.zip/.rar/.7z）。" />
        )}
      </div>
      {totalCount > 0 && (
        <div style={{ marginTop: 16, display: 'flex', flexDirection: 'column', gap: 12 }}>
          {entries.map((entry) => {
            const entryError = entry.phase === 'rejected' ? entry.rejectedMessage ?? null : null
            const errorId = `upload-entry-error-${entry.key}`
            return (
            <div key={entry.key} style={{ overflowWrap: 'anywhere' }} role="group" aria-label={entry.file.name}
              aria-describedby={entryError ? errorId : undefined}>
              <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                <Typography.Text style={{ flex: 1 }}>
                  {entry.file.name}（{fmtSize(entry.file.size)}）
                </Typography.Text>
                <Space size={4}>
                  {entry.phase === 'merge-uncertain' && (
                    <Button size="mini" type="primary" onClick={() => {
                      const attempt = attemptsRef.current.get(entry.key)
                      if (attempt) return confirmMerge(entry.key, attempt, entry.file.name)
                    }}>重试确认</Button>
                  )}
                  {entry.phase === 'merge-invalid' && (
                    <Button size="mini" type="primary" status="danger" onClick={() => discardInvalid(entry.key)}>
                      清理并移除
                    </Button>
                  )}
                  {entry.phase === 'cancel-failed' && (
                    <Button size="mini" status="danger" onClick={() => cancelEntry(entry.key)}>重试取消</Button>
                  )}
                  {(entry.phase === 'hashing' || entry.phase === 'uploading') && (
                    <Button size="mini" status="danger" onClick={() => cancelEntry(entry.key)}>取消</Button>
                  )}
                  {(entry.phase === 'queued' || entry.phase === 'interrupted' || entry.phase === 'rejected') && (
                    <Button size="mini" icon={<IconClose />} aria-label={`移除「${entry.file.name}」`}
                      aria-describedby={entryError ? errorId : undefined}
                      onClick={() => removeQueued(entry.key)} />
                  )}
                </Space>
              </div>
              {entry.phase !== 'queued' && entry.phase !== 'cancelled' && (
                <Progress
                  percent={entry.percent}
                  status={entry.phase === 'merge-invalid' || entry.phase === 'rejected' ? 'error' : entry.phase === 'done' ? 'success' : undefined}
                  style={{ marginTop: 4 }}
                />
              )}
              <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                {phaseLabel(entry.phase, entry.percent, entry.waiting, entry.awaitingMaterial)}
              </Typography.Text>
              <div aria-live="polite">
                {entryError && (
                  <Typography.Text className="upload-entry-error" id={errorId}>{entryError}</Typography.Text>
                )}
              </div>
            </div>
            )
          })}
        </div>
      )}
      </div>
    </Modal>
    </>
  )
}
