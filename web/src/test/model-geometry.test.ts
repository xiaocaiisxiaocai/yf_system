import { describe, expect, it } from 'vitest'
import { Box3, BoxGeometry, DoubleSide, Mesh, MeshBasicMaterial, OrthographicCamera, Vector3 } from 'three'
import { measure, pickSurface, readModel, sectionPlane } from '../components/modelGeometry'

function binaryModel() {
  const header = new TextEncoder().encode(JSON.stringify({
    unit: 'mm', parts: [{ name: '盖板', path: ['治具'], vertices: 3, indices: 3 }],
  }))
  const length = Math.ceil(header.length / 4) * 4
  const buffer = new ArrayBuffer(4 + length + 48)
  new DataView(buffer).setUint32(0, length, true)
  new Uint8Array(buffer, 4, length).fill(32).set(header)
  new Float32Array(buffer, length + 4, 9).set([0, 0, 0, 3, 0, 0, 3, 4, 0])
  new Uint32Array(buffer, length + 40).set([0, 1, 2])
  return buffer
}

describe('三维预览几何', () => {
  it('零件使用原始响应缓冲区，保留中文路径和单位，拒绝越界索引', () => {
    const data = binaryModel()
    const { parts, unit } = readModel(data)
    expect(unit).toBe('mm')
    expect(parts[0].positions.buffer).toBe(data)
    expect(parts[0].path).toEqual(['治具'])
    expect(parts[0].name).toBe('盖板')
    expect(measure([new Vector3(), new Vector3().fromArray(parts[0].positions, 6)])).toEqual({ length: 5, dx: 3, dy: 4, dz: 0 })
    parts[0].indices[1] = 3
    expect(() => readModel(data)).toThrow()
    expect(() => readModel(data.slice(0, -4))).toThrow()
  })

  it('沿模型坐标剖切并反向，不会选中隐藏零件或已裁去的近侧表面', () => {
    const camera = new OrthographicCamera(-2, 2, 2, -2, 0.1, 100)
    camera.position.z = 10
    camera.updateMatrixWorld()
    const mesh = new Mesh(new BoxGeometry(2, 2, 2), new MeshBasicMaterial({ side: DoubleSide }))
    const bounds = new Box3().setFromObject(mesh)
    const plane = sectionPlane(bounds, { axis: 'z', fraction: 0.75, flip: true })
    const viewport = new DOMRect(30, 10, 400, 400)
    expect(plane.distanceToPoint(new Vector3(0, 0, 0.5))).toBe(0)
    expect(pickSurface([mesh], camera, viewport, 230, 210, plane, true)?.z).toBe(-1)
    expect(pickSurface([mesh], camera, viewport, 230, 210, plane.negate(), false)?.z).toBe(1)
    expect(pickSurface([mesh], camera, viewport, 133, 112, null, true)?.toArray()).toEqual([-1, 1, 1])
    expect(pickSurface([mesh], camera, viewport, 133, 112, null, false)?.x).toBeCloseTo(-0.97)
    mesh.visible = false
    expect(pickSurface([mesh], camera, viewport, 230, 210, null, false)).toBeNull()
    mesh.geometry.dispose()
    mesh.material.dispose()
  })
})
