'use strict'

const { test } = require('node:test')
const assert = require('node:assert/strict')
const { spawnSync } = require('node:child_process')
const fs = require('node:fs')
const path = require('node:path')
const os = require('node:os')
const { gzipSync } = require('node:zlib')

const dir = path.resolve(__dirname, '../../Yf.Api/ModelConversion')
const samples = path.join(dir, 'node_modules/occt-import-js/test/testfiles')

function convert(ext, data, expected = 0) {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'yf-mesh-test-'))
  try {
    const source = path.join(tmp, '输入.part')
    const output = path.join(tmp, 'preview.bin')
    fs.writeFileSync(source, data)
    const start = performance.now()
    const run = spawnSync(process.execPath, [path.join(dir, 'convert.cjs'), source, ext, output], { timeout: 30000, windowsHide: true })
    const ms = performance.now() - start
    assert.equal(run.status, expected, String(run.stderr).slice(-300))
    if (expected) { assert.equal(fs.existsSync(output), false); return }
    const bytes = fs.readFileSync(output)
    const length = bytes.readUInt32LE()
    assert.equal(length % 4, 0)
    const result = JSON.parse(bytes.toString('utf8', 4, 4 + length))
    let offset = 4 + length
    for (const part of result.parts) {
      part.xyz = new Float32Array(bytes.buffer, bytes.byteOffset + offset, part.vertices * 3)
      offset += part.xyz.byteLength
      part.ids = new Uint32Array(bytes.buffer, bytes.byteOffset + offset, part.indices)
      offset += part.ids.byteLength
      assert.equal(part.indices % 3, 0)
      assert.ok(part.ids.every(i => i < part.vertices))
      assert.ok(part.xyz.every(Number.isFinite))
    }
    assert.equal(offset, bytes.length)
    console.log(ext, data.length, 'input bytes,', ms.toFixed(1), 'ms including launch,', result.parts.length,
      'parts,', bytes.length, 'mesh bytes,', gzipSync(bytes, { level: 1 }).length, 'gzip bytes')
    return result
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true })
  }
}

test('STEP normalizes inch and millimetre input to mm and preserves hierarchy', () => {
  for (const unit of ['mm', 'in']) {
    const data = fs.readFileSync(path.join(samples, 'cube-units', 'cube-' + unit + '.step'))
    const result = convert('step', data)
    assert.equal(result.unit, 'mm')
    assert.equal(result.parts.length, 1)
    const cube = result.parts[0]
    assert.equal(cube.indices, 36)
    assert.equal(Math.max(...cube.xyz) - Math.min(...cube.xyz), 1000)
    assert.ok(cube.path.length)
  }
})

test('multi-part STP assembly produces indexed meshes', () => {
  const data = fs.readFileSync(path.join(samples, 'cax-if/as1-oc-214.stp'))
  const result = convert('stp', data)
  assert.equal(result.unit, 'mm')
  assert.ok(result.parts.length > 1)
})

test('OBJ keeps part names, handles relative vertex references and concave polygons without loading MTL', () => {
  const result = convert('obj', 'mtllib file-does-not-exist.mtl\no 样件\nv 0 0 0\nv 3 0 0\nv 3 3 0\nv 2 1 0\nv 0 3 0\nf 1/1 2/2 3/3 4/4 5/5\ng base\nf -5 -4 -3')
  assert.equal(result.unit, 'unit')
  assert.deepEqual(result.parts.map(p => p.name), ['样件', 'base'])
  assert.deepEqual(result.parts.map(p => p.indices), [9, 3])
})

test('ASCII and binary STL agree, including a binary solid header', () => {
  const ascii = convert('stl', 'solid cube\nfacet normal 0 0 1\nouter loop\nvertex 0 0 0\nvertex 1 0 0\nvertex 0 1 0\nendloop\nendfacet\nendsolid')
  const data = Buffer.alloc(134)
  data.write('solid')
  data.writeUInt32LE(1, 80)
  data.writeFloatLE(1, 108)
  data.writeFloatLE(1, 124)
  const binary = convert('stl', data)
  assert.deepEqual(ascii.parts[0].xyz, binary.parts[0].xyz)
  assert.equal(binary.unit, 'unit')
})

test('rejects missing geometry, invalid meshes, unsupported files and excessive part counts', () => {
  convert('obj', 'mtllib external.mtl', 2)
  convert('obj', 'v 0 0 0\nf 1 2 3', 2)
  convert('stl', 'solid\nendsolid', 2)
  convert('step', 'not a STEP file', 2)
  convert('abc', 'invalid', 4)
  convert('obj', 'v 0 0 0\nv 1 0 0\nv 0 1 0\n' + 'o plate\nf 1 2 3\n'.repeat(5001), 3)
})
