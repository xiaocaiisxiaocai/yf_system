import { SpecReadDetails } from './SpecReadDetails'
import { useCallback, useLayoutEffect, useRef, useState } from 'react'
import { Button, Empty, Popover, Space, Spin, Tag, Tooltip } from '@arco-design/web-react'
import type { OutsourceFunctionSpecResponse } from '../../api/generated/api-types'
import { requestErrorMessage } from '../../api/requestError'
import { fmtSize } from '../../api/types'
import LoadError from '../../components/LoadError'
import { PreviewOutcomeContext } from '../../components/previewOutcome'
import { FileBlobPreview, type FilePreviewKind, type OemPreviewFile } from '../../oem/components/OemFilePreview'
import { OEM_PREVIEW_MAX_BYTES, oemPreviewKind } from '../../oem/components/oemPreview'
import { useOem } from '../../oem/OemContext'
import { extensionOf } from '../../utils/uploadExtensions'

type SpecLoad = { status: 'loading' } | { status: 'error'; message: string } | { status: 'ready'; response: OutsourceFunctionSpecResponse }
type LoadBlob = (fileId: number, signal: AbortSignal, onProgress?: (loaded: number) => void) => Promise<{ data: Blob; headers: Record<string, unknown> }>
type ReportEvent = (fileId: number, event: { action: 'preview' | 'download'; result: 'success' | 'failure'; ticket: string }) => Promise<unknown>

/** The server sends legacy Word as the PDF IPMS's preview service makes of it and AutoCAD drawings converted to DXF. */
function specPreviewKind(ext: string): FilePreviewKind | null {
  const normalized = ext.toLowerCase()
  if (normalized === 'doc') return 'pdf'
  if (normalized === 'dwg') return 'cad'
  return oemPreviewKind(normalized)
}

/**
 * 功能规范书 cell (外协清单契约 → 功能规范书): the IPMS specification's name; clicking it lists the specification as IPMS
 * exports it and its attachments. The server fetches each file from IPMS the first time it is opened, so the first
 * preview can take a while. Files are only previewed in the page, never offered for download.
 */
export default function FunctionSpecPopover({ itemId, name, loadSpec, loadBlob, reportEvent }: {
  itemId?: number
  name: string | null | undefined
  loadSpec: () => Promise<OutsourceFunctionSpecResponse>
  loadBlob: LoadBlob
  reportEvent: ReportEvent
}) {
  const { realm, permissions } = useOem()
  const [readerFile, setReaderFile] = useState<{ id: number; name: string } | null>(null)
  const canReadDetails = itemId != null && realm === 'internal' && permissions.has('oem:audit_view')
  const [visible, setVisible] = useState(false)
  const [load, setLoad] = useState<SpecLoad>({ status: 'loading' })
  const [preview, setPreview] = useState<(OemPreviewFile & { kind: FilePreviewKind }) | null>(null)
  const request = useRef(0)

  const fetchSpec = async () => {
    const sequence = ++request.current
    setLoad({ status: 'loading' })
    try {
      const response = await loadSpec()
      if (sequence === request.current) setLoad({ status: 'ready', response })
    } catch (error) {
      if (sequence === request.current) setLoad({ status: 'error', message: requestErrorMessage(error, '功能规范书加载失败') })
    }
  }

  const changeVisibility = (next: boolean) => {
    setVisible(next)
    if (next) void fetchSpec()
    else request.current += 1
  }

  const pending = useRef<{ fileId: number; ticket: string } | null>(null)
  // Table refreshes recreate the per-row callbacks. Keep the open renderer and its receipt intact.
  const actions = useRef({ loadBlob, reportEvent })
  useLayoutEffect(() => { actions.current = { loadBlob, reportEvent } }, [loadBlob, reportEvent])
  const previewBlob = useCallback(async (fileId: number, signal: AbortSignal, onProgress?: (loaded: number) => void) => {
    pending.current = null
    const { data, headers } = await actions.current.loadBlob(fileId, signal, onProgress)
    const ticket = headers?.['x-spec-ticket']
    if (!signal.aborted && typeof ticket === 'string' && ticket) pending.current = { fileId, ticket }
    return data
  }, [])
  const report = useCallback((result: 'success' | 'failure') => {
    const attempt = pending.current
    if (!attempt) return
    pending.current = null
    // One receipt per delivered file, including retries. Reporting must not interrupt the preview.
    void actions.current.reportEvent(attempt.fileId, { action: 'preview', result, ticket: attempt.ticket }).catch(() => {})
  }, [])

  if (!name) return <>-</>
  return <>
    <Popover trigger="click" position="bottom" title="功能规范书" popupVisible={visible} onVisibleChange={changeVisibility}
      triggerProps={{ escToClose: true }} style={{ maxWidth: 'none' }} content={<div className="outsource-files-popover">
        {load.status === 'loading' && <div role="status" aria-label="正在加载功能规范书"><Spin /></div>}
        {load.status === 'error' && <LoadError message={load.message} onRetry={() => void fetchSpec()} />}
        {load.status === 'ready' && (load.response.files.length === 0 ? <Empty description="暂无功能规范书" />
          : <ul className="outsource-files-list">
            {load.response.files.map((file) => {
              const ext = extensionOf(file.name)
              const kind = specPreviewKind(ext)
              const previewDisabledReason = !kind
                ? '暂不支持在线预览该格式'
                : (file.sizeBytes ?? 0) > OEM_PREVIEW_MAX_BYTES
                  ? `文件超过 ${fmtSize(OEM_PREVIEW_MAX_BYTES)}，无法在线预览`
                  : undefined
              return <li key={file.id} className="outsource-files-row">
                <div className="outsource-files-summary">
                  <span>{file.name}</span>
                  {file.kind === 'EXPORT' && <Tag size="small" color="arcoblue">规范书</Tag>}
                </div>
                <div className="outsource-files-details">
                  <span>{file.sizeBytes == null ? '' : fmtSize(file.sizeBytes)}</span>
                  <Space size={4} className="outsource-files-actions">
                    <Tooltip content={previewDisabledReason} disabled={!previewDisabledReason} trigger={['hover', 'click']}>
                      <Button type="text" size="mini" aria-label={`预览 ${file.name}`} disabled={Boolean(previewDisabledReason)}
                        onClick={() => kind && setPreview({ id: file.id, originalName: file.name, ext, kind })}>预览</Button>
                    </Tooltip>
                    {canReadDetails && <Button type="text" size="mini" onClick={() => { setVisible(false); setReaderFile(file) }}>阅读明细</Button>}
                  </Space>
                </div>
              </li>
            })}
          </ul>)}
      </div>}>
      <Button type="text" size="mini" aria-label={`功能规范书：${name}`} aria-expanded={visible} className="outsource-spec-trigger">
        <span className="table-cell-text">{name}</span>
      </Button>
    </Popover>
    {canReadDetails && readerFile && <SpecReadDetails itemId={itemId} file={readerFile} onClose={() => setReaderFile(null)} />}
    {preview && <PreviewOutcomeContext.Provider value={report}>
      <FileBlobPreview file={preview} kind={preview.kind} realm={realm} loadBlob={previewBlob} onClose={() => setPreview(null)} />
    </PreviewOutcomeContext.Provider>}
  </>
}
