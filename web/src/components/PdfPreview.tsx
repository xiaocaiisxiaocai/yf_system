import { usePreviewOutcome } from './previewOutcome'
import { useEffect, useRef, useState, type KeyboardEvent } from 'react'
import { createPortal } from 'react-dom'
import { Button, InputNumber, Result, Select, Spin } from '@arco-design/web-react'
import http, { type QuietRequestConfig } from '../api/client'
import { init } from '../../vendor/vue-office-pdf/src/main'
import type { PdfPreviewInstance, PdfZoom } from '../../vendor/vue-office-pdf/src/main'
import { createPreviewDeadline } from './previewDeadline'

const LOAD_FAILED_MESSAGE = 'PDF 加载失败，文件可能损坏或网络暂时不可用，请重试。'

function PreviewError({ message, onRetry }: { message: string; onRetry: () => void }) {
  return <div className="pdf-preview-status" role="alert">
    <Result
      status="error"
      title="PDF 预览失败"
      subTitle={message}
      extra={<Button type="primary" onClick={onRetry} aria-label="重试 PDF 预览">重试预览</Button>}
    />
  </div>
}

function parseZoom(value: string): PdfZoom {
  return value === 'page' || value === 'fit' ? value : Number(value)
}

/** Loads the PDF bytes for a non-collaboration source (e.g. OEM files); defaults to `/files/{id}/content`. */
export type PdfContentLoader = (signal: AbortSignal, onProgress?: (loaded: number) => void) => Promise<ArrayBuffer>

function PdfDocument({ fileId, loadContent, onRetry, toolbarContainer }: {
  fileId: number
  loadContent?: PdfContentLoader
  onRetry: () => void
  toolbarContainer?: HTMLElement | null
}) {
  const [error, setError] = useState('')
  const [pageNumber, setPageNumber] = useState(1)
  const [pageCount, setPageCount] = useState(0)
  const [zoom, setZoom] = useState('page')
  const [scale, setScale] = useState(1)
  const [ready, setReady] = useState(false)
  const [rendered, setRendered] = useState(false)
  usePreviewOutcome(error ? 'error' : rendered ? 'ready' : 'loading')
  const viewportRef = useRef<HTMLDivElement>(null)
  const viewerRef = useRef<PdfPreviewInstance | null>(null)
  const scaleRef = useRef(1)

  useEffect(() => {
    const container = viewportRef.current
    if (!container) return
    const previewContainer: HTMLElement = container
    let active = true
    let viewer: PdfPreviewInstance | null = null
    const controller = new AbortController()
    // 下载按“无进度”计时、渲染另计时，并关掉 HTTP 客户端 60 秒整体超时，大文件慢网也能加载完。
    const deadline = createPreviewDeadline(() => { controller.abort(); if (active) setError(LOAD_FAILED_MESSAGE) })

    async function load() {
      try {
        const [data, engine] = await Promise.all([
          loadContent
            ? loadContent(controller.signal, (loaded) => deadline.progress(loaded))
            : http.get<ArrayBuffer>(`/files/${fileId}/content`, {
              responseType: 'arraybuffer',
              signal: controller.signal,
              quietNetworkError: true,
              timeout: 0,
              onDownloadProgress: event => deadline.progress(event.loaded),
            } as QuietRequestConfig).then(response => response.data),
          import('./pdfEngine'),
        ])
        if (!active) return
        deadline.downloaded()
        viewer = init(previewContainer, {
          openPdf: engine.openPdf,
          onDocumentLoaded: total => {
            if (!active) return
            setPageCount(total)
            setReady(true)
          },
          onPageChange: page => {
            if (active) setPageNumber(page)
          },
          onScaleChange: value => {
            if (active) {
              scaleRef.current = value
              setScale(value)
            }
          },
          onPageRendered: () => { if (active) setRendered(true) },
          onPageError: () => {
            if (active) setError('PDF 页面渲染失败，请重试。')
          },
        })
        viewerRef.current = viewer
        await viewer.preview(new Uint8Array(data))
        deadline.clear()
      } catch (cause) {
        deadline.clear()
        if (active) {
          setError(cause instanceof Error && cause.name === 'PasswordException'
            ? '此 PDF 受密码保护，暂不支持在线预览。'
            : LOAD_FAILED_MESSAGE)
        }
      }
    }

    void load()
    return () => {
      active = false
      deadline.clear()
      controller.abort()
      if (viewerRef.current === viewer) viewerRef.current = null
      void viewer?.destroy()
    }
    // The loader is fixed for a mounted document; PdfPreview remounts it per file and retry.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [fileId])

  const changePage = (value: number | undefined) => {
    if (pageCount === 0 || value === undefined || !Number.isFinite(value)) return
    viewerRef.current?.goToPage(value)
  }
  const changeZoom = (value: string) => {
    setZoom(value)
    setError('')
    viewerRef.current?.setZoom(parseZoom(value))
  }
  const stepZoom = (direction: number) => {
    const next = Math.min(4, Math.max(0.1,
      Math.round(scaleRef.current * (direction > 0 ? 1.25 : 0.8) * 100) / 100))
    changeZoom(String(next))
  }
  // Ctrl + wheel (also a trackpad pinch) zooms like a PDF viewer; a plain wheel keeps scrolling the pages. Wheel ticks arriving
  // within one frame are summed, so the pages are laid out once per frame, not once per tick.
  const zoomByWheel = useRef<(deltaY: number) => void>(() => {})
  zoomByWheel.current = (deltaY) => {
    const next = Math.min(4, Math.max(0.1, Math.round(scaleRef.current * Math.exp(-deltaY * 0.002) * 100) / 100))
    if (next !== scaleRef.current) changeZoom(String(next))
  }
  useEffect(() => {
    const element = viewportRef.current
    if (!element || !ready || error) return
    let pending = 0
    let frame = 0
    const onWheel = (event: WheelEvent) => {
      if (!event.ctrlKey && !event.metaKey) return
      event.preventDefault()
      pending += event.deltaY
      if (frame) return
      frame = requestAnimationFrame(() => {
        frame = 0
        const delta = pending
        pending = 0
        zoomByWheel.current(delta)
      })
    }
    element.addEventListener('wheel', onWheel, { passive: false })
    return () => {
      element.removeEventListener('wheel', onWheel)
      if (frame) cancelAnimationFrame(frame)
    }
  }, [ready, error])
  const handleViewportKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const target = event.target as HTMLElement | null
    if (target && (
      target.tagName === 'INPUT'
      || target.tagName === 'TEXTAREA'
      || target.tagName === 'SELECT'
      || target.tagName === 'BUTTON'
      || target.isContentEditable
    )) return
    if (!ready || error) return

    if ((event.ctrlKey || event.metaKey) && !event.altKey) {
      if (event.key === '+' || event.key === '=') {
        event.preventDefault()
        stepZoom(1)
      } else if (event.key === '-' || event.key === '_') {
        event.preventDefault()
        stepZoom(-1)
      } else if (event.key === '0') {
        event.preventDefault()
        changeZoom('page')
      }
      return
    }
    if (event.ctrlKey || event.metaKey || event.altKey) return

    const scroller = viewportRef.current?.querySelector<HTMLElement>('.vue-office-pdf') ?? viewportRef.current
    if (!scroller) return
    const scrollByDelta = (delta: number) => {
      if (typeof scroller.scrollBy === 'function') scroller.scrollBy({ top: delta })
      else scroller.scrollTop = Math.max(0, scroller.scrollTop + delta)
    }
    const pageStep = Math.max(120, Math.round(scroller.clientHeight * 0.85))

    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault()
        scrollByDelta(80)
        break
      case 'ArrowUp':
        event.preventDefault()
        scrollByDelta(-80)
        break
      case 'PageDown':
        event.preventDefault()
        scrollByDelta(pageStep)
        break
      case 'PageUp':
        event.preventDefault()
        scrollByDelta(-pageStep)
        break
      case ' ':
        event.preventDefault()
        scrollByDelta(event.shiftKey ? -pageStep : pageStep)
        break
      case 'Home':
        event.preventDefault()
        scroller.scrollTop = 0
        break
      case 'End':
        event.preventDefault()
        scroller.scrollTop = scroller.scrollHeight
        break
      case 'ArrowLeft':
        if (pageCount > 1) {
          event.preventDefault()
          if (pageNumber > 1) changePage(pageNumber - 1)
        }
        break
      case 'ArrowRight':
        if (pageCount > 1) {
          event.preventDefault()
          if (pageNumber < pageCount) changePage(pageNumber + 1)
        }
        break
      default:
        break
    }
  }
  const toolbar = ready && !error && <div className="pdf-preview-toolbar" role="group" aria-label="PDF 阅读控制">
      <Button size="small" aria-label="上一页" disabled={pageNumber <= 1} onClick={() => changePage(pageNumber - 1)}>上一页</Button>
      <InputNumber size="small" aria-label="PDF 页码" min={1} max={pageCount} precision={0} value={pageNumber} onChange={changePage} style={{ width: 76 }} />
      <span role="status">/ {pageCount} 页</span>
      <Button size="small" aria-label="下一页" disabled={pageNumber >= pageCount} onClick={() => changePage(pageNumber + 1)}>下一页</Button>
      <Button size="small" aria-label="缩小 PDF" disabled={scale <= 0.1} onClick={() => stepZoom(-1)}>缩小</Button>
      <Select size="small" aria-label="PDF 缩放" value={zoom} onChange={changeZoom} style={{ width: 120 }}
        getPopupContainer={trigger => trigger.closest<HTMLElement>('.file-preview-modal') ?? trigger.parentElement ?? trigger}
        options={[{ value: 'page', label: '适合整页' }, { value: 'fit', label: '适合宽度' },
          ...[...new Set([0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3, 4, ...(Number.isFinite(Number(zoom)) ? [Number(zoom)] : [])])]
            .sort((a, b) => a - b).map(value => ({ value: String(value), label: `${Math.round(value * 100)}%` }))]} />
      <Button size="small" aria-label="放大 PDF" disabled={scale >= 4} onClick={() => stepZoom(1)}>放大</Button>
      <Button size="small" aria-label="重置 PDF 缩放" onClick={() => changeZoom('page')}>重置</Button>
    </div>

  return <section className="pdf-preview" aria-label="PDF 预览">
    {toolbarContainer ? createPortal(toolbar, toolbarContainer) : toolbar}
    <div className="pdf-preview-viewport" tabIndex={0} role="region" aria-label="PDF 页面内容" onKeyDown={handleViewportKeyDown} style={{ position: 'relative' }}>
      <div ref={viewportRef} style={{ height: '100%', minHeight: 0 }} />
      {error
        ? <div style={{ background: 'var(--color-fill-2)', inset: 0, position: 'absolute', zIndex: 1 }}><PreviewError message={error} onRetry={onRetry} /></div>
        : !ready && <div className="pdf-preview-status" role="status" style={{ inset: 0, position: 'absolute', zIndex: 1 }}><Spin />正在加载 PDF…</div>}
    </div>
  </section>
}

export default function PdfPreview({ fileId, loadContent, toolbarContainer }: {
  fileId: number
  /** Optional byte source replacing the collaboration content endpoint; `fileId` still keys the document. */
  loadContent?: PdfContentLoader
  toolbarContainer?: HTMLElement | null
}) {
  const [attempt, setAttempt] = useState(0)
  // Every file/retry owns a fresh request, loading task, virtual canvas list and worker.
  return <PdfDocument key={`${fileId}:${attempt}`} fileId={fileId} loadContent={loadContent} toolbarContainer={toolbarContainer} onRetry={() => setAttempt(value => value + 1)} />
}
