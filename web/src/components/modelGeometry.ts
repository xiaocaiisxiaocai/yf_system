import { Box3, Plane, Raycaster, Vector2, Vector3, type Camera, type Mesh } from 'three'

export type CutAxis = 'x' | 'y' | 'z'
export type Cut = { axis: CutAxis; fraction: number; flip: boolean }

export function sectionPlane(box: Box3, cut: Cut) {
  const normal = new Vector3()
  normal[cut.axis] = cut.flip ? -1 : 1
  const position = box.min[cut.axis] + cut.fraction * (box.max[cut.axis] - box.min[cut.axis])
  return new Plane(normal, -position * normal[cut.axis])
}

export function measure(points: Vector3[]) {
  if (points.length !== 2) return null
  const delta = points[1].clone().sub(points[0])
  return { length: delta.length(), dx: Math.abs(delta.x), dy: Math.abs(delta.y), dz: Math.abs(delta.z) }
}

// Raycasting uses the original triangles, so explicitly reject hidden parts and clipped hits.
// Snap only to a vertex of the picked triangle, in screen pixels independent of model units.
export function pickSurface(meshes: Mesh[], camera: Camera, viewport: DOMRect, clientX: number, clientY: number,
  plane: Plane | null, snap: boolean) {
  const x = clientX - viewport.left
  const y = clientY - viewport.top
  const ray = new Raycaster()
  ray.setFromCamera(new Vector2(x * 2 / viewport.width - 1, 1 - y * 2 / viewport.height), camera)
  const hit = ray.intersectObjects(meshes.filter(m => m.visible), false)
    .find(item => !plane || plane.distanceToPoint(item.point) >= 0)
  if (!hit) return null
  let selected = hit.point
  let nearest = snap ? 10 : 0
  if (hit.face && snap) {
    const mesh = hit.object as Mesh
    for (const index of [hit.face.a, hit.face.b, hit.face.c]) {
      const point = mesh.localToWorld(new Vector3().fromBufferAttribute(mesh.geometry.getAttribute('position'), index))
      if (plane && plane.distanceToPoint(point) < 0) continue
      const p = point.clone().project(camera)
      const distance = Math.hypot((p.x + 1) * viewport.width / 2 - x, (1 - p.y) * viewport.height / 2 - y)
      if (distance < nearest) { nearest = distance; selected = point }
    }
  }
  return selected
}

export type Part = {
  name: string; color?: [number, number, number]; path: string[]
  positions: Float32Array; indices: Uint32Array
}
export type Model = { unit: 'mm' | 'unit'; parts: Part[] }

function invalid(): never { throw new Error('三维预览数据不完整，请重试') }

// Both arrays are views over the HTTP response; no full-size JSON array or duplicate geometry.
export function readModel(buffer: ArrayBuffer): Model {
  if (buffer.byteLength < 8) invalid()
  const length = new DataView(buffer).getUint32(0, true)
  if (length % 4 || length > buffer.byteLength - 4) invalid()
  let offset = 4 + length
  const header = JSON.parse(new TextDecoder().decode(new Uint8Array(buffer, 4, length)))
  if (!header || !['unit', 'mm'].includes(header.unit) || !Array.isArray(header.parts) || !header.parts.length) invalid()
  const parts: Part[] = []
  for (const part of header.parts) {
    const { vertices, indices, color, name, path } = part
    if (!Number.isSafeInteger(vertices) || vertices < 3 || !Number.isSafeInteger(indices) || indices < 3 || indices % 3 ||
        offset + vertices * 12 + indices * 4 > buffer.byteLength) invalid()
    const positions = new Float32Array(buffer, offset, vertices * 3)
    offset += vertices * 12
    const faces = new Uint32Array(buffer, offset, indices)
    offset += indices * 4
    for (let i = 0; i < faces.length; i++) if (faces[i] >= vertices) invalid()
    parts.push({
      name: typeof name === 'string' && name.trim() ? name : '零件 ' + (parts.length + 1),
      color: Array.isArray(color) && color.length === 3 && color.every(Number.isFinite) ? color as Part['color'] : undefined,
      path: Array.isArray(path) ? path.filter(v => typeof v === 'string' && v.trim()).slice(0, 32) : [],
      positions, indices: faces,
    })
  }
  if (offset !== buffer.byteLength) invalid()
  return { unit: header.unit, parts }
}
