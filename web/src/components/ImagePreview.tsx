import { usePreviewOutcome } from './previewOutcome'
import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { Button, Result, Spin } from '@arco-design/web-react'
import http, { type QuietRequestConfig } from '../api/client'
import './ImagePreview.css'
import { createPreviewDeadline, type PreviewDeadline } from './previewDeadline'
import { wheelZoomFactor } from '../../vendor/preview-wheel.js'

function ImageDocument({ fileId, contentUrl, sourceUrl, name, toolbarContainer, onRetry }: {
  fileId?: number; contentUrl?: string; sourceUrl?: string; name: string; toolbarContainer?: HTMLElement | null; onRetry?: () => void
}) {
  const viewport = useRef<HTMLDivElement>(null)
  const imageRef = useRef<HTMLImageElement>(null)
  const zoomAnchor = useRef<{ x: number; y: number; fractionX: number; fractionY: number } | null>(null)
  const deadline = useRef<PreviewDeadline | undefined>(undefined)
  const drag = useRef<{ x: number; y: number; left: number; top: number } | null>(null)
  const [source, setSource] = useState(() => sourceUrl ?? '')
  const [status, setStatus] = useState<'loading' | 'ready' | 'error'>('loading')
  usePreviewOutcome(status)
  const [attempt, setAttempt] = useState(0)
  const [natural, setNatural] = useState({ width: 0, height: 0 })
  const [size, setSize] = useState({ width: 0, height: 0 })
  const [zoom, setZoom] = useState<number | 'fit'>('fit')
  const fit = natural.width && natural.height && size.width && size.height
    ? Math.min(1, Math.max(1, size.width - 32) / natural.width, Math.max(1, size.height - 32) / natural.height) : 1
  const scale = zoom === 'fit' ? fit : zoom

  useEffect(() => {
    const element = viewport.current
    if (!element || status !== 'ready') return
    const wheel = (event: WheelEvent) => {
      const factor = wheelZoomFactor(event)
      if (factor === 1) return
      event.preventDefault(); event.stopPropagation()
      const rect = imageRef.current?.getBoundingClientRect()
      if (!rect?.width || !rect.height) return
      zoomAnchor.current = { x: event.clientX, y: event.clientY,
        fractionX: (event.clientX - rect.left) / rect.width, fractionY: (event.clientY - rect.top) / rect.height }
      setZoom(current => Math.max(0.01, Math.min(8, (current === 'fit' ? fit : current) * factor)))
    }
    element.addEventListener('wheel', wheel, { passive: false })
    return () => element.removeEventListener('wheel', wheel)
  }, [status, fit])

  // 触屏双指捏合缩放：按两指间距相对起始距离的比例调整缩放；单指仍是原生滚动。
  const scaleRef = useRef(scale)
  useEffect(() => { scaleRef.current = scale }, [scale])
  useEffect(() => {
    const element = viewport.current
    if (!element || status !== 'ready') return
    const touches = new Map<number, { x: number; y: number }>()
    let startDistance = 0
    let startScale = 1
    const distance = () => {
      const [a, b] = [...touches.values()]
      return Math.hypot(a.x - b.x, a.y - b.y)
    }
    const down = (event: PointerEvent) => {
      if (event.pointerType !== 'touch') return
      touches.set(event.pointerId, { x: event.clientX, y: event.clientY })
      if (touches.size === 2) { startDistance = distance(); startScale = scaleRef.current }
    }
    const move = (event: PointerEvent) => {
      if (!touches.has(event.pointerId)) return
      touches.set(event.pointerId, { x: event.clientX, y: event.clientY })
      if (touches.size === 2 && startDistance > 0) setZoom(Math.max(0.01, Math.min(8, startScale * distance() / startDistance)))
    }
    const up = (event: PointerEvent) => {
      touches.delete(event.pointerId)
      if (touches.size < 2) startDistance = 0
    }
    element.addEventListener('pointerdown', down)
    element.addEventListener('pointermove', move)
    element.addEventListener('pointerup', up)
    element.addEventListener('pointercancel', up)
    return () => {
      element.removeEventListener('pointerdown', down)
      element.removeEventListener('pointermove', move)
      element.removeEventListener('pointerup', up)
      element.removeEventListener('pointercancel', up)
    }
  }, [status])

  useLayoutEffect(() => {
    const anchor = zoomAnchor.current
    const element = viewport.current
    const rect = imageRef.current?.getBoundingClientRect()
    zoomAnchor.current = null
    if (anchor && element && rect) {
      element.scrollLeft += rect.left + anchor.fractionX * rect.width - anchor.x
      element.scrollTop += rect.top + anchor.fractionY * rect.height - anchor.y
    }
  }, [scale])

  useEffect(() => {
    const element = viewport.current
    if (!element) return
    const measure = () => setSize({ width: element.clientWidth, height: element.clientHeight })
    const observer = new ResizeObserver(measure)
    observer.observe(element); measure()
    return () => observer.disconnect()
  }, [])

  useEffect(() => {
    let active = true
    let objectUrl = ''
    const controller = sourceUrl ? undefined : new AbortController()
    const current = createPreviewDeadline(() => {
      active = false; controller?.abort(); setSource(''); setStatus('error')
    })
    deadline.current = current
    // 已有本地地址时没有下载阶段，直接按渲染时限计时。
    if (sourceUrl) current.downloaded()
    else {
      const requestUrl = contentUrl ?? `/files/${fileId}/content`
      void http.get<Blob>(requestUrl, {
        responseType: 'blob', signal: controller?.signal, quietNetworkError: true,
        timeout: 0, onDownloadProgress: (event) => current.progress(event.loaded),
      } as QuietRequestConfig).then(response => {
        if (!active) return
        current.downloaded()
        objectUrl = URL.createObjectURL(response.data)
        setSource(objectUrl)
      }).catch(() => { if (active) { current.clear(); setStatus('error') } })
    }
    return () => {
      active = false; controller?.abort(); current.clear()
      if (objectUrl) URL.revokeObjectURL(objectUrl)
    }
  }, [fileId, contentUrl, sourceUrl, attempt])

  const changeZoom = (value: number | 'fit') => {
    zoomAnchor.current = null
    setZoom(value)
    // Center the newly sized image while leaving normal wheel/drag scrolling local.
    requestAnimationFrame(() => {
      const element = viewport.current
      if (element) {
        element.scrollLeft = (element.scrollWidth - element.clientWidth) / 2
        element.scrollTop = (element.scrollHeight - element.clientHeight) / 2
      }
    })
  }
  const toolbar = status === 'ready' && <div className="image-preview-toolbar" role="group" aria-label="图片预览控制">
    <Button size="small" aria-label="缩小图片" disabled={scale <= 0.01} onClick={() => changeZoom(Math.max(0.01, scale / 1.25))}>缩小</Button>
    <span aria-live="polite">{Math.round(scale * 100)}%</span>
    <Button size="small" aria-label="放大图片" disabled={scale >= 8} onClick={() => changeZoom(Math.min(8, scale * 1.25))}>放大</Button>
    <Button size="small" onClick={() => changeZoom(1)}>原始大小</Button>
    <Button size="small" aria-label="重置图片缩放" onClick={() => changeZoom('fit')}>重置</Button>
  </div>

  const stageWidth = Math.max(size.width, natural.width * scale + 32)
  const stageHeight = Math.max(size.height, natural.height * scale + 32)
  const pannable = status === 'ready' && zoom !== 'fit' && (stageWidth > size.width || stageHeight > size.height)

  return <section className="image-preview">
    {toolbarContainer ? createPortal(toolbar, toolbarContainer) : toolbar}
    <div ref={viewport} className="image-preview-viewport" tabIndex={0} role="region" aria-label="图片预览内容"
      style={{ overflow: zoom === 'fit' ? 'hidden' : 'auto' }}
      onPointerDown={event => {
        if (event.pointerType !== 'mouse' || event.button !== 0 || !pannable) return
        const element = event.currentTarget
        drag.current = { x: event.clientX, y: event.clientY, left: element.scrollLeft, top: element.scrollTop }
        element.setPointerCapture(event.pointerId); event.preventDefault()
      }} onPointerMove={event => {
        if (!drag.current) return
        event.currentTarget.scrollLeft = drag.current.left + drag.current.x - event.clientX
        event.currentTarget.scrollTop = drag.current.top + drag.current.y - event.clientY
      }} onPointerUp={() => { drag.current = null }} onPointerCancel={() => { drag.current = null }}
      onLostPointerCapture={() => { drag.current = null }}>
      {source && <div className={`image-preview-stage${pannable ? ' is-pannable' : ''}`} style={{
        width: stageWidth, height: stageHeight,
      }}>
        <img key={attempt} ref={imageRef} src={source} alt={name} draggable={false} onContextMenu={event => event.preventDefault()}
          style={{ width: natural.width ? natural.width * scale : undefined, height: natural.height ? natural.height * scale : undefined, visibility: status === 'ready' ? 'visible' : 'hidden' }}
          onLoad={event => {
            const image = event.currentTarget
            deadline.current?.clear()
            if (!image.naturalWidth || !image.naturalHeight) { setStatus('error'); return }
            setNatural({ width: image.naturalWidth, height: image.naturalHeight }); setStatus('ready')
          }} onError={() => { deadline.current?.clear(); setStatus('error') }} />
      </div>}
    </div>
    {status === 'loading' && <div className="image-preview-status" role="status"><Spin />正在加载图片…</div>}
    {status === 'error' && <div className="image-preview-status" role="alert"><Result status="error" title="图片预览失败"
      subTitle="图片可能损坏或读取失败，请重试。" extra={<Button onClick={() => {
        if (onRetry) { onRetry(); return }
        setSource(sourceUrl ?? ''); setNatural({ width: 0, height: 0 }); setZoom('fit'); setStatus('loading'); setAttempt(value => value + 1)
      }}>重试图片预览</Button>} /></div>}
  </section>
}

type ImagePreviewProps = {
  name: string
  toolbarContainer?: HTMLElement | null
  onRetry?: () => void
} & (
  | { fileId: number; contentUrl?: never }
  | { fileId?: never; contentUrl: string }
  | { fileId?: never; contentUrl?: never; sourceUrl: string }
)

export default function ImagePreview(props: ImagePreviewProps) {
  const sourceUrl = 'sourceUrl' in props ? props.sourceUrl : undefined
  return <ImageDocument key={sourceUrl ?? props.contentUrl ?? props.fileId} {...props} />
}
