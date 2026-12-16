import { usePreviewOutcome } from './previewOutcome'
import { useEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { Button, Result, Spin } from '@arco-design/web-react'
import { Color } from 'three'
import { DxfViewer } from 'dxf-viewer'
import { createPreviewDeadline } from './previewDeadline'
import { dxfAsUtf8 } from './dxfEncoding'

export type CadContentLoader = (signal: AbortSignal, onProgress?: (loaded: number) => void) => Promise<ArrayBuffer>

/** Open-source CJK font (SIL OFL, public/fonts) so Chinese labels in drawings render; the browser caches it after the first preview. */
const FONTS = ['/fonts/NotoSansSC-Regular.otf']

type Point = { x: number; y: number }
type DxfEntity = { vertices?: Point[]; position?: Point; startPoint?: Point }

/**
 * Fits the view to where the drawing really is: the 1st–99th percentile of its entity positions, so one stray insert a
 * million units away does not shrink everything to nothing. Falls back to the viewer's own bounds without entities.
 */
function fitToDrawing(viewer: DxfViewer | null) {
  const bounds = viewer?.GetBounds()
  const origin = viewer?.GetOrigin()
  if (!viewer || !bounds || !origin) return
  const entities = ((viewer.GetDxf() as { entities?: DxfEntity[] } | undefined)?.entities ?? [])
  const xs: number[] = []
  const ys: number[] = []
  for (const entity of entities) {
    for (const point of [...(entity.vertices ?? []), entity.position, entity.startPoint]) {
      if (point && Number.isFinite(point.x) && Number.isFinite(point.y)) { xs.push(point.x); ys.push(point.y) }
    }
  }
  const range = (values: number[], low: number, high: number) => {
    values.sort((a, b) => a - b)
    return [values[Math.floor((values.length - 1) * low)], values[Math.ceil((values.length - 1) * high)]] as const
  }
  if (xs.length < 20) {
    viewer.FitView(bounds.minX - origin.x, bounds.maxX - origin.x, bounds.minY - origin.y, bounds.maxY - origin.y)
    return
  }
  const [minX, maxX] = range(xs, 0.01, 0.99)
  const [minY, maxY] = range(ys, 0.01, 0.99)
  viewer.FitView(minX - origin.x, maxX - origin.x, minY - origin.y, maxY - origin.y, 0.1)
}

/**
 * AutoCAD drawing preview. The server converts .dwg to .dxf (ACadSharp) and this draws it with dxf-viewer on a white
 * sheet; dark-background colours are corrected so lines stay visible. Pan with the mouse, zoom with the wheel.
 */
export default function CadPreview({ fileId, loadContent, toolbarContainer }: {
  fileId: number
  loadContent: CadContentLoader
  toolbarContainer?: HTMLElement | null
}) {
  const host = useRef<HTMLDivElement>(null)
  const viewer = useRef<DxfViewer | null>(null)
  const [state, setState] = useState<'loading' | 'ready' | 'error'>('loading')
  usePreviewOutcome(state)
  const [attempt, setAttempt] = useState(0)

  useEffect(() => {
    let active = true
    let url = ''
    const controller = new AbortController()
    const deadline = createPreviewDeadline(() => { controller.abort(); if (active) setState('error') })
    const container = host.current!
    const instance = new DxfViewer(container, {
      autoResize: true, clearColor: new Color('#ffffff'), colorCorrection: true, antialias: true,
    })
    viewer.current = instance
    void (async () => {
      try {
        const buffer = await loadContent(controller.signal, (loaded) => deadline.progress(loaded))
        if (!active) return
        deadline.downloaded()
        url = URL.createObjectURL(new Blob([dxfAsUtf8(buffer)], { type: 'application/dxf' }))
        await instance.Load({
          url, fonts: FONTS, progressCbk: null,
          workerFactory: () => new Worker(new URL('./cadPreview.worker.ts', import.meta.url), { type: 'module' }),
        })
        deadline.clear()
        // The viewer fits the whole bounds, which a few stray blocks far from the drawing blow up; fit to the drawing itself.
        fitToDrawing(instance)
        if (active) setState('ready')
      } catch {
        deadline.clear()
        if (active && !controller.signal.aborted) setState('error')
      }
    })()
    return () => {
      active = false
      deadline.clear()
      controller.abort()
      instance.Destroy()
      viewer.current = null
      if (url) URL.revokeObjectURL(url)
    }
  }, [fileId, loadContent, attempt])

  const fit = () => fitToDrawing(viewer.current)

  return <div className="cad-preview" style={{ position: 'relative', width: '100%', height: '100%', minHeight: 360 }}>
    {/* dxf-viewer forces its container to position: relative, so the sized box is the wrapper and the container fills it. */}
    <div style={{ position: 'absolute', inset: 0 }}>
      <div ref={host} style={{ width: '100%', height: '100%' }} aria-label="图纸预览" role="img" />
    </div>
    {state === 'loading' && <div role="status" style={{ position: 'absolute', inset: 0, display: 'grid', placeItems: 'center' }}>
      <Spin tip="正在加载图纸…" />
    </div>}
    {state === 'error' && <div style={{ position: 'absolute', inset: 0, display: 'grid', placeItems: 'center', background: '#fff' }}>
      <Result status="error" title="图纸预览失败" subTitle="文件可能损坏或包含暂不支持的内容，请重试。"
        extra={<Button onClick={() => { setState('loading'); setAttempt((value) => value + 1) }}>重试图纸预览</Button>} />
    </div>}
    {toolbarContainer && state === 'ready' && createPortal(<Button size="small" onClick={fit}>适合窗口</Button>, toolbarContainer)}
  </div>
}
