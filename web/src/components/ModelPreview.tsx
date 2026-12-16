import { Button, Result, Spin } from '@arco-design/web-react'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import type { Vector3 } from 'three'
import { createPreviewDeadline } from './previewDeadline'
import { usePreviewOutcome } from './previewOutcome'
import { measure, readModel, type CutAxis, type Model } from './modelGeometry'
import { createModelScene, viewNames, type Mode, type SceneOptions } from './modelScene'
import './ModelPreview.css'

type Props = {
  fileId: number
  ext: string
  toolbarContainer: HTMLElement | null
  loadContent: (signal: AbortSignal, progress?: (loaded: number) => void) => Promise<ArrayBuffer>
}
type Group = { folders: Map<string, Group>; members: number[] }

function groupParts(model: Model) {
  const root: Group = { folders: new Map(), members: [] }
  model.parts.forEach((part, i) => {
    let group = root
    for (const name of part.path) {
      if (!group.folders.has(name)) group.folders.set(name, { folders: new Map(), members: [] })
      group = group.folders.get(name)!
    }
    group.members.push(i)
  })
  return root
}

function Parts({ model, hidden, toggle, isolate }: {
  model: Model; hidden: Set<number>; toggle: (n: number) => void; isolate: (n: number) => void
}) {
  const root = useMemo(() => groupParts(model), [model])
  function render(group: Group) {
    return <>
      {Array.from(group.folders, ([name, folder]) => <details key={name} open>
        <summary title={name}>{name}</summary>{render(folder)}
      </details>)}
      {group.members.map(i => {
        const name = model.parts[i].name
        return <div className="model-row" key={i}>
          <label title={name}><input type="checkbox" checked={!hidden.has(i)} onChange={() => toggle(i)} />
            <span>{name}</span></label>
          {model.parts.length > 1 && <button onClick={() => isolate(i)} aria-label={'单独显示 ' + name}>单显</button>}
        </div>
      })}
    </>
  }
  return render(root)
}

function initial(): SceneOptions {
  return { hidden: new Set(), measuring: false, points: [], snap: true, mode: '实体', cut: null }
}
const format = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 3 })
const n = (value: number) => value > 0 && value < 0.001 ? value.toPrecision(3) : format.format(value)
const axes: CutAxis[] = ['x', 'y', 'z']
const modes: Mode[] = ['实体', '线框', '透明']

export default function ModelPreview(props: Props) {
  const [retry, setRetry] = useState(0)
  return <Viewer {...props} key={props.fileId + '-' + retry} retry={() => setRetry(i => i + 1)} />
}

function Viewer({ loadContent, toolbarContainer, retry }: Props & { retry: () => void }) {
  const host = useRef<HTMLDivElement>(null)
  const scene = useRef<ReturnType<typeof createModelScene> | null>(null)
  const [model, setModel] = useState<Model & { size: Vector3 }>()
  const [error, setError] = useState('')
  const [received, setReceived] = useState(0)
  const [options, setOptions] = useState(initial)
  const [tree, setTree] = useState(false)
  const [fullscreen, setFullscreen] = useState(false)
  const [units, setUnits] = useState('模型单位')
  const pick = useCallback((point: Vector3) => {
    setOptions(prev => ({ ...prev, points: prev.points.length === 1 ? [prev.points[0], point] : [point] }))
  }, [])
  usePreviewOutcome(error ? 'error' : model ? 'ready' : 'loading')

  useEffect(() => {
    const ctrl = new AbortController()
    const deadline = createPreviewDeadline(() => { ctrl.abort(); setError('模型加载超时，请重试') })
    const contextError = () => setError('浏览器无法绘制三维模型，请确认已启用 WebGL 2 和硬件加速')
    void (async () => {
      let rendering = false
      try {
        const buffer = await loadContent(ctrl.signal, loaded => { deadline.progress(loaded); setReceived(loaded) })
        if (ctrl.signal.aborted) return
        deadline.downloaded()
        const data = readModel(buffer)
        rendering = true
        scene.current = createModelScene(host.current!, data, pick, contextError)
        setModel({ ...data, size: scene.current.size })
      } catch {
        if (!ctrl.signal.aborted) {
          if (rendering) contextError()
          else setError('模型转换或读取失败，请确认文件格式与大小后重试')
        }
      } finally { deadline.clear() }
    })()
    return () => {
      ctrl.abort()
      deadline.clear()
      scene.current?.dispose()
      scene.current = null
    }
  }, [loadContent, pick])
  useEffect(() => { scene.current?.update(options) }, [model, options])
  useEffect(() => {
    const target = host.current?.closest('.file-preview-modal')
    const changed = () => setFullscreen(document.fullscreenElement === target)
    document.addEventListener('fullscreenchange', changed)
    return () => { document.removeEventListener('fullscreenchange', changed) }
  }, [])

  const { cut, hidden, measuring, points, mode, snap } = options
  const patch = (update: Partial<SceneOptions>) => setOptions(prev => ({ ...prev, ...update }))
  const unitsLabel = model?.unit === 'mm' ? 'mm' : units
  const distance = measure(points)
  const size = model?.size
  function toggle(i: number) {
    const next = new Set(hidden)
    if (next.has(i)) next.delete(i)
    else next.add(i)
    patch({ hidden: next, points: [] })
  }
  function isolate(i: number) {
    if (!model || !scene.current) return
    const next = { ...options, hidden: new Set(model.parts.map((_, k) => k).filter(k => k !== i)), points: [] }
    scene.current.update(next)
    scene.current.fit()
    setOptions(next)
  }
  function reset() {
    const next = initial()
    scene.current?.update(next)
    scene.current?.fit('等轴测')
    setOptions(next)
  }
  async function expand() {
    const target = host.current?.closest<HTMLElement>('.file-preview-modal')
    if (!target) return
    try {
      if (fullscreen) await document.exitFullscreen()
      else await target.requestFullscreen()
    } catch {
      target.classList.toggle('model-expanded')
      setFullscreen(target.classList.contains('model-expanded'))
    }
  }
  useEffect(() => {
    const target = host.current?.closest('.file-preview-modal')
    return () => { target?.classList.remove('model-expanded') }
  }, [])

  return <section className="model-preview" aria-label="三维模型预览">
    {model && !error && <>
      <div className="model-tools">
        <button aria-pressed={tree} onClick={() => setTree(!tree)}>零件 ({model.parts.length})</button>
        <div>{viewNames.map(v => <button key={v} onClick={() => scene.current?.fit(v)}>{v}</button>)}</div>
        <div>{modes.map(v => <button key={v} aria-pressed={mode === v} onClick={() => patch({ mode: v })}>{v}</button>)}</div>
        <button aria-pressed={measuring} onClick={() => patch({ measuring: !measuring, points: [] })}>测距</button>
        <button aria-pressed={!!cut} onClick={() => patch({ cut: cut ? null : { axis: 'x', flip: false, fraction: 0.5 }, points: [] })}>剖切</button>
        <button onClick={reset}>重置</button>
      </div>
      {toolbarContainer && createPortal(<Button size="small" onClick={expand}>{fullscreen ? '退出全屏' : '全屏'}</Button>, toolbarContainer)}
      {cut && <div className="model-settings">
        <span>剖切轴</span>
        {axes.map(v => <button key={v} aria-pressed={cut.axis === v}
          onClick={() => patch({ cut: { ...cut, axis: v }, points: [] })}>{v.toUpperCase()}</button>)}
        <input type="range" aria-label="剖切位置" min="0" max="1000" value={Math.round(cut.fraction * 1000)}
          onChange={e => patch({ cut: { ...cut, fraction: Number(e.target.value) / 1000 }, points: [] })} />
        <output>{n(cut.fraction * 100)}%</output>
        <button onClick={() => patch({ cut: { ...cut, flip: !cut.flip }, points: [] })}>反向</button>
      </div>}
      {measuring && <div className="model-settings">
        <label><input type="checkbox" checked={snap} onChange={() => patch({ snap: !snap })} />吸附顶点</label>
        {model.unit === 'unit' && <label>每单位 <select aria-label="模型单位" value={units} onChange={e => setUnits(e.target.value)}>
          <option>模型单位</option>{['mm', 'cm', 'm', 'in'].map(u => <option key={u} value={u}>1 {u}</option>)}
        </select></label>}
        <output aria-live="polite">{distance
          ? <><strong>直线距离 ≈ {n(distance.length)} {unitsLabel}</strong>　ΔX {n(distance.dx)}　ΔY {n(distance.dy)}　ΔZ {n(distance.dz)}</>
          : points.length ? '请选择终点' : '点击模型表面选取起点和终点'}</output>
        <button disabled={!points.length} onClick={() => patch({ points: [] })}>清除</button>
      </div>}
    </>}
    <div className="model-workspace">
      {tree && model && <aside>
        <div className="model-head"><span>可见 {model.parts.length - hidden.size} / {model.parts.length}</span>
          <button onClick={() => patch({ hidden: new Set(), points: [] })}>显示全部</button></div>
        <Parts model={model} hidden={hidden} toggle={toggle} isolate={isolate} />
      </aside>}
      <div ref={host} className={'model-stage' + (measuring ? ' is-measuring' : '')} aria-label="三维视图">
        <svg className="model-ruler" aria-hidden="true">
          <line stroke="#d74913" strokeWidth="2.5" />
          {['A', 'B'].map(label => <g key={label}><circle r="5" fill="#d74913" stroke="white" strokeWidth="2" />
            <text x="8" y="-6" stroke="white" strokeWidth="3" paintOrder="stroke" fill="#923100">{label}</text></g>)}
        </svg>
        <svg className="model-axis" viewBox="-42 -42 84 84" aria-hidden="true">
          {['#c94e40', '#238550', '#216cca'].map((c, i) => <g key={c}>
            <line stroke={c} strokeWidth="2" /><circle r="9" fill={c} />
            <text fill="white" y="4" fontSize="11" textAnchor="middle">{axes[i].toUpperCase()}</text>
          </g>)}
        </svg>
        {model && hidden.size === model.parts.length && <div className="model-blank">已隐藏全部零件 <button onClick={reset}>恢复显示</button></div>}
      </div>
    </div>
    {size && !error && <footer>
      <span>外形尺寸 ≈ {n(size.x)} × {n(size.y)} × {n(size.z)} {unitsLabel}</span>
      <span>左键旋转　右键平移　滚轮缩放</span>
    </footer>}
    {!model && !error && <div className="model-blank" role="status"><Spin />{received ? '正在载入三维模型…' : '正在准备三维模型…'}</div>}
    {error && <div className="model-blank"><Result status="error" title="三维模型预览失败" subTitle={error}
      extra={<Button onClick={retry}>重试三维预览</Button>} /></div>}
  </section>
}
