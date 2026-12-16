import { describe, expect, it } from 'vitest'
import { dxfAsUtf8 } from '../../components/dxfEncoding'
import { specPreviewKind } from '../../outsource/components/specPreviewKind'

const dxf = (version: string, codePage: string, text: string) =>
  `0\r\nSECTION\r\n2\r\nHEADER\r\n9\r\n$ACADVER\r\n1\r\n${version}\r\n9\r\n$DWGCODEPAGE\r\n3\r\n${codePage}\r\n0\r\nENDSEC\r\n`
  + `0\r\nSECTION\r\n2\r\nENTITIES\r\n0\r\nTEXT\r\n1\r\n${text}\r\n0\r\nENDSEC\r\n0\r\nEOF\r\n`

// GBK bytes of 中文 / Big5 bytes of 圖紙, built by hand so the test does not need an encoder for them.
const encode = (prefix: string, bytes: number[], suffix: string) =>
  new Uint8Array([...new TextEncoder().encode(prefix), ...bytes, ...new TextEncoder().encode(suffix)]).buffer
const split = (source: string) => { const at = source.indexOf('@@'); return [source.slice(0, at), source.slice(at + 2)] as const }

describe('DXF preview', () => {
  it('previews a standalone DXF like one inside an archive', () => {
    expect(specPreviewKind('dxf')).toBe('cad')
    expect(specPreviewKind('DXF', true)).toBe('cad')
  })

  it('turns an old GBK or Big5 drawing into UTF-8', () => {
    const [gbkHead, gbkTail] = split(dxf('AC1015', 'ANSI_936', '@@'))
    expect(new TextDecoder().decode(dxfAsUtf8(encode(gbkHead, [0xd6, 0xd0, 0xce, 0xc4], gbkTail)))).toContain('\n中文\r\n')
    const [big5Head, big5Tail] = split(dxf('AC1018', 'ansi_950', '@@'))
    expect(new TextDecoder().decode(dxfAsUtf8(encode(big5Head, [0xb9, 0xcf, 0xaf, 0xc8], big5Tail)))).toContain('\n圖紙\r\n')
  })

  it('leaves new, already UTF-8 and unknown code page drawings as they are', () => {
    for (const source of [
      new TextEncoder().encode(dxf('AC1032', 'ANSI_936', '中文')).buffer,
      new TextEncoder().encode(dxf('AC1015', 'ANSI_936', '中文')).buffer,
      new TextEncoder().encode(dxf('AC1015', 'ANSI_999', 'abc')).buffer,
      new TextEncoder().encode('AutoCAD Binary DXF\r\n\x1a\0').buffer,
    ]) expect(dxfAsUtf8(source)).toBe(source)
  })
})
