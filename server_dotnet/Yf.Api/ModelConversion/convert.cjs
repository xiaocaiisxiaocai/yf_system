'use strict'

// Run in a short-lived process. Never load textures, material libraries or external assembly files.
const fs = require('node:fs')
const MiB = 1024 * 1024
const maxTriangles = 2_000_000
const maxBytes = 64 * MiB
const maxParts = 5000
const invalid = () => { throw 2 }
const tooLarge = () => { throw 3 }
const unsupported = () => { throw 4 }
const nameOf = text => String(text ?? '').replace(/[\u0000-\u001f\u007f]/g, '').trim().slice(0, 128)
const segments = []
const header = { unit: 'unit', parts: [] }
let byteLength = 0
let triangleCount = 0

function addPart(name, positions, indices, path, color) {
  const vertices = positions.length / 3
  if (!Number.isInteger(vertices) || !vertices || !indices.length || indices.length % 3) invalid()
  triangleCount += indices.length / 3
  byteLength += 4 * (positions.length + indices.length)
  if (byteLength > maxBytes || triangleCount > maxTriangles || segments.length >= maxParts) tooLarge()
  const xyz = positions instanceof Float32Array ? positions : Float32Array.from(positions)
  for (const x of xyz) if (!Number.isFinite(x) || Math.abs(x) > 1e15) invalid()
  if (!(indices instanceof Uint32Array)) {
    for (const i of indices) if (!Number.isInteger(i) || i < 0 || i >= vertices) invalid()
  }
  const ids = indices instanceof Uint32Array ? indices : Uint32Array.from(indices)
  const part = { name: nameOf(name) || '零件 ' + (segments.length + 1), vertices, indices: ids.length }
  if (path?.length) part.path = path
  if (color?.length === 3 && color.every(c => c >= 0 && c <= 1)) part.color = color
  header.parts.push(part)
  segments.push([xyz, ids])
}

async function step(data) {
  if (!data.subarray(0, 4096).includes('ISO-10303-21;')) invalid()
  // OCC only sees the supplied bytes and its in-memory filesystem. Do not attach NODEFS.
  const silent = () => {}
  const occt = await require('occt-import-js')({ print: silent, printErr: silent })
  const result = occt.ReadStepFile(data, {
    linearUnit: 'millimeter', linearDeflectionType: 'bounding_box_ratio',
    linearDeflection: 0.001, angularDeflection: 0.5,
  })
  if (!result.success || !result.meshes?.length) invalid()
  if (result.meshes.length > maxParts) tooLarge()
  header.unit = 'mm'
  function visit(node, parents) {
    if (parents.length > 48) tooLarge()
    const name = nameOf(node.name)
    for (const id of node.meshes) {
      const mesh = result.meshes[id]
      if (!mesh.index.array.length) continue
      addPart(mesh.name || name, mesh.attributes.position.array, mesh.index.array, parents, mesh.color)
    }
    const path = name ? [...parents, name] : parents
    for (const child of node.children) visit(child, path)
  }
  visit(result.root, [])
}

// Scan one line at a time, without a multi-million-element array of strings.
function eachLine(data, consume) {
  let start = 0
  while (start < data.length) {
    let end = data.indexOf(10, start)
    if (end === -1) end = data.length
    if (end - start > 256 * 1024) tooLarge()
    const line = data.toString('utf8', start, end).trim()
    if (line) consume(line)
    start = end + 1
  }
}

function stl(data) {
  // Some binary exporters write "solid" in the 80-byte header. Use record length first.
  const count = data.length >= 84 ? data.readUInt32LE(80) : 0
  if (count && 84 + count * 50 === data.length) {
    if (count > maxTriangles || count * 48 > maxBytes) tooLarge()
    const xyz = new Float32Array(count * 9)
    const ids = new Uint32Array(count * 3)
    for (let face = 0; face < count; face++) {
      const offset = 96 + face * 50
      for (let k = 0; k < 9; k++) xyz[face * 9 + k] = data.readFloatLE(offset + k * 4)
    }
    for (let i = 0; i < ids.length; i++) ids[i] = i
    addPart('', xyz, ids)
    return
  }

  let solid = null
  let xyz = []
  let state = 'solid'
  eachLine(data, line => {
    const fields = line.split(/\s+/)
    const op = fields[0].toLowerCase()
    if (op === 'endsolid' && state === 'facet') {
      if (xyz.length) {
        const ids = new Uint32Array(xyz.length / 3)
        for (let i = 0; i < ids.length; i++) ids[i] = i
        addPart(solid, xyz, ids)
      }
      state = 'solid'
      xyz = []
      return
    }
    if (op !== state) invalid()
    switch (op) {
      case 'solid': solid = line.slice(5); state = 'facet'; break
      case 'facet': state = 'outer'; break
      case 'outer': state = 'vertex'; break
      case 'vertex':
        if (fields.length !== 4) invalid()
        xyz.push(Number(fields[1]), Number(fields[2]), Number(fields[3]))
        if (xyz.length % 9 === 0) state = 'endloop'
        break
      case 'endloop': state = 'endfacet'; break
      case 'endfacet': state = 'facet'; break
      default: invalid()
    }
  })
  if (state !== 'solid') invalid()
}

// Project a planar polygon along its dominant normal and clip ears. A triangle fan alone
// would cover the notch in concave profiles and yield incorrect measurement picks.
function triangulate(face, xyz, indices) {
  if (face.length === 3) { indices.push(...face); return }
  if (face.length > 512) tooLarge()
  const normal = [0, 0, 0]
  for (let j = 0; j < face.length; j++) {
    const p = face[j] * 3, q = face[(j + 1) % face.length] * 3
    for (let k = 0; k < 3; k++) {
      const u = (k + 1) % 3, v = (k + 2) % 3
      normal[k] += (xyz[p + u] - xyz[q + u]) * (xyz[p + v] + xyz[q + v])
    }
  }
  const axis = normal.map(Math.abs).indexOf(Math.max(...normal.map(Math.abs)))
  const sign = Math.sign(normal[axis])
  if (!sign) invalid()
  const u = (axis + 1) % 3, v = (axis + 2) % 3
  function side(a, b, c) {
    const x = xyz[a * 3 + u], y = xyz[a * 3 + v]
    return sign * ((xyz[b * 3 + u] - x) * (xyz[c * 3 + v] - y) -
      (xyz[b * 3 + v] - y) * (xyz[c * 3 + u] - x))
  }
  while (face.length > 3) {
    const i = face.findIndex((b, k) => {
      const a = face[(k + face.length - 1) % face.length], c = face[(k + 1) % face.length]
      if (side(a, b, c) <= 0) return false
      if (face.some(t => t !== a && t !== b && t !== c &&
        side(a, b, t) >= 0 && side(b, c, t) >= 0 && side(c, a, t) >= 0)) return false
      indices.push(a, b, c)
      return true
    })
    if (i < 0) invalid()
    face.splice(i, 1)
  }
  indices.push(...face)
}

function obj(data) {
  const source = []
  let name = ''
  let xyz = [], indices = []
  const local = new Map()
  function finish() {
    if (indices.length) addPart(name, xyz, indices)
    xyz = []
    indices = []
    local.clear()
  }
  eachLine(data, line => {
    const hash = line.indexOf('#')
    if (hash >= 0) line = line.slice(0, hash).trimEnd()
    if (!line) return
    if (/^[og]\s/.test(line)) {
      finish()
      name = line.slice(2)
    } else if (/^v\s/.test(line)) {
      const fields = line.split(/\s+/, 4)
      if (fields.length !== 4) invalid()
      if (source.length >= 12_000_000) tooLarge()
      source.push(Number(fields[1]), Number(fields[2]), Number(fields[3]))
    } else if (/^f\s/.test(line)) {
      const fields = line.split(/\s+/)
      if (fields.length < 4) invalid()
      if (fields.length > 513) tooLarge()
      const face = []
      for (let i = 1; i < fields.length; i++) {
        const index = Number(fields[i].split('/', 1)[0])
        const global = index < 0 ? source.length / 3 + index : index - 1
        if (!Number.isInteger(global) || global < 0 || global * 3 >= source.length) invalid()
        let id = local.get(global)
        if (id === undefined) {
          id = xyz.length / 3
          local.set(global, id)
          const offset = global * 3
          xyz.push(source[offset], source[offset + 1], source[offset + 2])
        }
        face.push(id)
      }
      triangulate(face, xyz, indices)
      if (triangleCount + indices.length / 3 > maxTriangles || byteLength + 4 * (xyz.length + indices.length) > maxBytes) tooLarge()
    }
    // mtllib/usemtl and other directives are intentionally ignored.
  })
  finish()
}

async function main() {
  const [, , input, ext, output] = process.argv
  if (!input || !output) invalid()
  if (fs.statSync(input).size > 50 * MiB) tooLarge()
  const data = fs.readFileSync(input)
  switch (ext) {
    case 'step': case 'stp': await step(data); break
    case 'obj': obj(data); break
    case 'stl': stl(data); break
    default: unsupported()
  }
  if (!segments.length) invalid()
  const meta = Buffer.from(JSON.stringify(header))
  const size = (meta.length + 3) & ~3
  if (size > MiB || size + 4 + byteLength > maxBytes) tooLarge()
  const prefix = Buffer.alloc(size + 4, 32)
  prefix.writeUInt32LE(size)
  meta.copy(prefix, 4)
  const fd = fs.openSync(output, 'wx')
  try {
    fs.writeFileSync(fd, prefix)
    for (const [xyz, ids] of segments) {
      fs.writeFileSync(fd, xyz)
      fs.writeFileSync(fd, ids)
    }
  } finally { fs.closeSync(fd) }
}

main().catch(error => {
  if ([2, 3, 4].includes(error)) { process.exitCode = error; return }
  // An unexpected failure: the server logs the end of stderr, the user only sees the general message.
  process.stderr.write(String(error?.stack ?? error) + '\n')
  process.exitCode = 2
})
