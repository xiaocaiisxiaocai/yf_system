import {
  Box3, BufferAttribute, BufferGeometry, Color, DirectionalLight, DoubleSide, HemisphereLight, Mesh, MeshStandardMaterial,
  OrthographicCamera, Scene, Vector3, WebGLRenderer, type Plane,
} from 'three'
import { OrbitControls } from 'three/addons/controls/OrbitControls.js'
import { pickSurface, sectionPlane, type Cut, type Model } from './modelGeometry'

export type Mode = '实体' | '线框' | '透明'
const views = {
  等轴测: [1, -1, 1], 前视: [0, -1, 0], 俯视: [0, -0.00001, 1], 右视: [1, 0, 0],
}
export type View = keyof typeof views
export const viewNames = Object.keys(views) as View[]
export type SceneOptions = { mode: Mode; cut: Cut | null; hidden: Set<number>; measuring: boolean; points: Vector3[]; snap: boolean }

export function createModelScene(host: HTMLElement, model: Model, onPick: (point: Vector3) => void, onError: () => void) {
  const scene = new Scene()
  const camera = new OrthographicCamera()
  camera.up.set(0, 0, 1)
  const bounds = new Box3()
  const meshes = model.parts.map(({ positions, indices, color }) => {
    const geometry = new BufferGeometry()
    geometry.setAttribute('position', new BufferAttribute(positions, 3))
    geometry.setIndex(new BufferAttribute(indices, 1))
    geometry.computeBoundingBox()
    bounds.union(geometry.boundingBox!)
    // Share indexed vertices for the GPU; only the normals are allocated here.
    geometry.computeVertexNormals()
    const material = new MeshStandardMaterial({
      side: DoubleSide, roughness: 0.62, metalness: 0.15,
      color: color ? new Color().setRGB(...color) : new Color('#799fbf'),
    })
    const mesh = new Mesh(geometry, material)
    scene.add(mesh)
    return mesh
  })
  const center = bounds.getCenter(new Vector3())
  const size = bounds.getSize(new Vector3())
  const extent = size.length()
  if (!Number.isFinite(extent) || !extent) throw new Error('模型尺寸无效')
  for (const mesh of meshes) mesh.position.sub(center)
  bounds.translate(center.negate())
  camera.near = extent / 1000
  camera.far = extent * 10
  const key = new DirectionalLight(0xfff9ed, 2.2)
  key.position.set(3, -4, 6)
  const rim = new DirectionalLight(0xe5f4ff, 1.5)
  rim.position.set(-5, 4, 2)
  const fill = new HemisphereLight(0xffffff, 0xcedfea, 1.75)
  fill.position.set(0, 0, 1)
  scene.add(key, rim, fill)

  const renderer = new WebGLRenderer({ antialias: true, alpha: true })
  const canvas = renderer.domElement
  host.prepend(canvas)
  const orbit = new OrbitControls(camera, canvas)
  orbit.minZoom = 0.02
  orbit.maxZoom = 500
  orbit.zoomToCursor = true
  const axes = host.querySelectorAll<SVGGElement>('.model-axis g')
  const markers = host.querySelectorAll<SVGGElement>('.model-ruler g')
  const line = host.querySelector<SVGLineElement>('.model-ruler line')!
  const unitAxes = [new Vector3(1, 0, 0), new Vector3(0, 1, 0), new Vector3(0, 0, 1)]
  let plane: Plane | null = null
  let options: SceneOptions | undefined
  let view: View = '等轴测'
  let frame = 0
  let disposed = false
  function render() {
    if (disposed) return
    renderer.render(scene, camera)
    for (const [i, axis] of unitAxes.entries()) {
      const direction = axis.clone().transformDirection(camera.matrixWorldInverse)
      axes[i].setAttribute('transform', 'translate(' + direction.x * 26 + ' ' + -direction.y * 26 + ')')
      axes[i].querySelector('line')!.setAttribute('x1', String(-direction.x * 26))
      axes[i].querySelector('line')!.setAttribute('y1', String(direction.y * 26))
    }
    const points = options?.points ?? []
    line.style.display = points.length === 2 ? '' : 'none'
    markers.forEach((marker, i) => {
      marker.style.display = points[i] ? '' : 'none'
      if (!points[i]) return
      const projected = points[i].clone().project(camera)
      const x = (1 + projected.x) * host.clientWidth / 2
      const y = (1 - projected.y) * host.clientHeight / 2
      marker.setAttribute('transform', 'translate(' + x + ' ' + y + ')')
      line.setAttribute('x' + (i + 1), String(x))
      line.setAttribute('y' + (i + 1), String(y))
    })
  }
  function redraw() {
    if (disposed || frame) return
    frame = requestAnimationFrame(() => { frame = 0; render() })
  }
  function fit(next = view) {
    view = next
    const box = new Box3()
    for (const mesh of meshes) if (mesh.visible) box.union(mesh.geometry.boundingBox!.clone().translate(mesh.position))
    if (box.isEmpty()) box.copy(bounds)
    const target = box.getCenter(new Vector3())
    camera.position.fromArray(views[view]).setLength(extent * 2).add(target)
    orbit.target.copy(target)
    camera.zoom = Math.min(orbit.maxZoom, extent / (box.getSize(new Vector3()).length() || extent))
    camera.updateProjectionMatrix()
    orbit.update()
    redraw()
  }
  function resize() {
    const width = Math.max(1, host.clientWidth), height = Math.max(1, host.clientHeight)
    const scale = extent * 0.57 / Math.min(width, height)
    camera.left = -scale * width
    camera.right = scale * width
    camera.top = scale * height
    camera.bottom = -scale * height
    camera.updateProjectionMatrix()
    renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2))
    renderer.setSize(width, height, false)
    redraw()
  }
  function update(next: SceneOptions) {
    if (options?.cut !== next.cut) {
      plane = next.cut ? sectionPlane(bounds, next.cut) : null
      renderer.clippingPlanes = plane ? [plane] : []
    }
    if (options?.hidden !== next.hidden || options.mode !== next.mode) {
      meshes.forEach((mesh, i) => {
        mesh.visible = !next.hidden.has(i)
        const mat = mesh.material
        mat.wireframe = next.mode === '线框'
        mat.transparent = next.mode === '透明'
        mat.opacity = mat.transparent ? 0.35 : 1
        mat.depthWrite = !mat.transparent
        mat.needsUpdate = true
      })
    }
    options = next
    redraw()
  }
  let start: number[] | null = null
  function down(e: PointerEvent) {
    start = e.isPrimary && e.button === 0 ? [e.clientX, e.clientY] : null
  }
  function up(e: PointerEvent) {
    if (options?.measuring && start && Math.hypot(e.clientX - start[0], e.clientY - start[1]) < 4) {
      camera.updateMatrixWorld()
      const hit = pickSurface(meshes, camera, canvas.getBoundingClientRect(), e.clientX, e.clientY, plane, options.snap)
      if (hit) onPick(hit)
    }
    start = null
  }
  function dispose() {
    if (disposed) return
    disposed = true
    cancelAnimationFrame(frame)
    observer.disconnect()
    canvas.removeEventListener('pointerdown', down)
    canvas.removeEventListener('pointerup', up)
    canvas.removeEventListener('webglcontextlost', onError)
    orbit.removeEventListener('change', redraw)
    orbit.dispose()
    for (const mesh of meshes) { mesh.geometry.dispose(); mesh.material.dispose() }
    renderer.dispose()
    renderer.forceContextLoss()
    canvas.remove()
  }
  const observer = new ResizeObserver(resize)
  try {
    observer.observe(host)
    orbit.addEventListener('change', redraw)
    canvas.addEventListener('pointerdown', down)
    canvas.addEventListener('pointerup', up)
    canvas.addEventListener('webglcontextlost', onError)
    resize()
    fit()
    render()
    if (renderer.getContext().isContextLost() || renderer.info.render.triangles === 0) throw new Error('未能绘制模型')
  } catch (error) {
    dispose()
    throw error
  }
  return { fit, update, dispose, size }
}
