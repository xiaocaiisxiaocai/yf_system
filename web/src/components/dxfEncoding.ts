/** Windows code pages a pre-2007 drawing names in $DWGCODEPAGE, as the browser's TextDecoder labels them. */
const CODE_PAGES: Record<string, string> = {
  ANSI_936: 'gbk', ANSI_950: 'big5', ANSI_932: 'shift_jis', ANSI_949: 'euc-kr', ANSI_874: 'windows-874',
  ANSI_1250: 'windows-1250', ANSI_1251: 'windows-1251', ANSI_1252: 'windows-1252', ANSI_1253: 'windows-1253',
  ANSI_1254: 'windows-1254', ANSI_1255: 'windows-1255', ANSI_1256: 'windows-1256', ANSI_1257: 'windows-1257',
  ANSI_1258: 'windows-1258',
}

function headerValue(header: string, name: string, code: number) {
  const match = new RegExp(`\\$${name}[ \\t]*\\r?\\n[ \\t]*${code}[ \\t]*\\r?\\n([^\\r\\n]*)`).exec(header)
  return match?.[1].trim()
}

/**
 * dxf-viewer reads every DXF as UTF-8, but a DXF older than AutoCAD 2007 (before AC1021) is written in the code page its
 * header names, so Chinese text would show as garbage. Such a file is decoded with that code page and handed on as UTF-8;
 * anything else (newer files, already valid UTF-8, binary DXF, an unknown code page) is returned as it is.
 */
export function dxfAsUtf8(buffer: ArrayBuffer): ArrayBuffer {
  const header = new TextDecoder('latin1').decode(new Uint8Array(buffer, 0, Math.min(buffer.byteLength, 256 * 1024)))
  if (header.startsWith('AutoCAD Binary DXF')) return buffer
  const version = headerValue(header, 'ACADVER', 1)
  if (version && /^AC\d{4}$/.test(version) && version >= 'AC1021') return buffer
  const encoding = CODE_PAGES[headerValue(header, 'DWGCODEPAGE', 3)?.toUpperCase() ?? '']
  if (!encoding) return buffer
  try {
    new TextDecoder('utf-8', { fatal: true }).decode(buffer)
    return buffer
  } catch { /* not UTF-8: decode with the drawing's code page */ }
  try {
    return new TextEncoder().encode(new TextDecoder(encoding).decode(buffer)).buffer as ArrayBuffer
  } catch {
    return buffer
  }
}
