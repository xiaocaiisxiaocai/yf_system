import type { FilePreviewKind } from '../../oem/components/OemFilePreview'
import { oemPreviewKind } from '../../oem/components/oemPreview'

export function specPreviewKind(ext: string, archived = false): FilePreviewKind | null {
  const normalized = ext.toLowerCase()
  if (['step', 'stp', 'stl', 'obj'].includes(normalized)) return 'model'
  if (normalized === 'dwg' || (archived && normalized === 'dxf')) return 'cad'
  // Only a standalone .doc has an IPMS URL for conversion to PDF.
  if (!archived && normalized === 'doc') return 'pdf'
  return oemPreviewKind(normalized)
}
