import SpecDownload from './SpecDownload'
import { downloadName } from './specDownloadName'
import SpecArchive from './SpecArchive'
import { SpecReadDetails } from './SpecReadDetails'
import { useSpecReceipt, type ReportEvent, type LoadBlob } from './useSpecReceipt'
import { useEffect, useRef, useState } from 'react'
import { Button, Checkbox, Empty, Message, Popover, Space, Spin, Tag, Tooltip } from '@arco-design/web-react'
import type { OutsourceFunctionSpecResponse } from '../../api/generated/api-types'
import { requestErrorMessage } from '../../api/requestError'
import { fmtSize } from '../../api/types'
import LoadError from '../../components/LoadError'
import { PreviewOutcomeContext } from '../../components/previewOutcome'
import { specPreviewKind } from './specPreviewKind'
import { FileBlobPreview, type FilePreviewKind, type OemPreviewFile } from '../../oem/components/OemFilePreview'
import { OEM_PREVIEW_MAX_BYTES } from '../../oem/components/oemPreview'
import { useOem } from '../../oem/OemContext'
import { extensionOf } from '../../utils/uploadExtensions'
import { saveBlob } from '../../utils/saveBlob'

type SpecLoad = { status: 'loading' } | { status: 'error'; message: string } | { status: 'ready'; response: OutsourceFunctionSpecResponse }

const MAX_BATCH_FILES = 100

/**
 * 功能规范书 cell (外协清单契约 → 功能规范书): the IPMS specification's name; clicking it lists the specification as IPMS
 * exports it and its attachments. The server fetches each file from IPMS the first time it is opened, so the first
 * preview can take a while.
 */
export default function FunctionSpecPopover({ itemId, workOrderNo, name, loadSpec, loadBlob, reportEvent }: {
  itemId?: number
  /** Shown in the title, so the list stays identifiable while a file (or its preview) is open. */
  workOrderNo?: string | null
  name: string | null | undefined
  loadSpec: () => Promise<OutsourceFunctionSpecResponse>
  loadBlob: LoadBlob
  reportEvent: ReportEvent
}) {
  const { api, realm, permissions } = useOem()
  const [archive, setArchive] = useState<{ id: number; name: string } | null>(null)
  const [readerFile, setReaderFile] = useState<{ id: number; name: string } | null>(null)
  const canReadDetails = itemId != null && realm === 'internal' && (permissions.has('outsource:spec_read_log') || permissions.has('outsource:spec_download_log'))
  const [visible, setVisible] = useState(false)
  const [load, setLoad] = useState<SpecLoad>({ status: 'loading' })
  const [preview, setPreview] = useState<(OemPreviewFile & { kind: FilePreviewKind }) | null>(null)
  const request = useRef(0)
  const [selected, setSelected] = useState<number[]>([])
  const [downloading, setDownloading] = useState(false)
  const downloadRequest = useRef<AbortController | null>(null)
  const canDownload = load.status === 'ready' && load.response.canDownload && (realm === 'oem' || permissions.has('outsource:spec_download'))
  const canPreview = load.status === 'ready' && load.response.canPreview && (realm === 'oem' || permissions.has('outsource:spec_view'))
  const fileIds = load.status === 'ready' ? load.response.files.map(file => file.id) : []
  const selectedIds = fileIds.filter(id => selected.includes(id))
  const hasBatchDownload = canDownload && itemId != null && fileIds.length > 1
  const overBatchLimit = selectedIds.length > MAX_BATCH_FILES

  useEffect(() => () => { downloadRequest.current?.abort() }, [])

  const downloadSelected = async () => {
    if (!hasBatchDownload || itemId == null || !selectedIds.length || overBatchLimit || downloadRequest.current) return
    const controller = new AbortController()
    downloadRequest.current = controller
    setDownloading(true)
    try {
      const response = await api.downloadSpecBatch(realm, itemId, selectedIds, controller.signal)
      if (!controller.signal.aborted) {
        const fallback = workOrderNo ? `功能规范书-${workOrderNo}.zip` : '功能规范书.zip'
        saveBlob(response.data, downloadName(response.headers?.['content-disposition'], fallback))
      }
    } catch (error) {
      if (!controller.signal.aborted) Message.error(requestErrorMessage(error, '批量下载失败'))
    } finally {
      if (downloadRequest.current === controller) {
        downloadRequest.current = null
        setDownloading(false)
      }
    }
  }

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
    // A preview, archive or read-detail window is outside the popover: clicking in it must not close the list behind it.
    if (!next && (preview || archive || readerFile)) return
    setVisible(next)
    if (next) {
      setSelected([])
      void fetchSpec()
    }
    else request.current += 1
  }

  const { previewBlob, report } = useSpecReceipt(loadBlob, reportEvent)

  if (!name) return <>-</>
  return <>
    <Popover trigger="click" position="bottom" title={workOrderNo ? `功能规范书 · 工令 ${workOrderNo}` : '功能规范书'} popupVisible={visible} onVisibleChange={changeVisibility}
      triggerProps={{ escToClose: true }} style={{ maxWidth: 'none' }} content={<div className="outsource-files-popover">
        {load.status === 'loading' && <div role="status" aria-label="正在加载功能规范书"><Spin /></div>}
        {load.status === 'error' && <LoadError message={load.message} onRetry={() => void fetchSpec()} />}
        {load.status === 'ready' && (load.response.files.length === 0 ? <Empty description="暂无功能规范书" />
          : <>
          {hasBatchDownload && <Space className="outsource-files-batch">
            <Checkbox checked={selectedIds.length === fileIds.length} indeterminate={selectedIds.length > 0 && selectedIds.length < fileIds.length}
              disabled={downloading} onChange={checked => setSelected(checked ? fileIds : [])}>全选文件</Checkbox>
            <Button size="mini" type="primary" loading={downloading} disabled={!selectedIds.length || overBatchLimit}
              onClick={() => void downloadSelected()}>批量下载{selectedIds.length > 0 ? `（${selectedIds.length}）` : ''}</Button>
            {overBatchLimit && <span role="status">每次最多下载 {MAX_BATCH_FILES} 份文件</span>}
          </Space>}
          <ul className="outsource-files-list">
            {load.response.files.map((file) => {
              const ext = extensionOf(file.name)
              const kind = specPreviewKind(ext)
              const isArchive = itemId != null && ['zip', 'rar', '7z'].includes(ext)
              const limit = isArchive ? 500 * 1024 * 1024 : OEM_PREVIEW_MAX_BYTES
              const previewDisabledReason = !kind && !isArchive
                ? '暂不支持在线预览该格式'
                : (file.sizeBytes ?? 0) > limit
                  ? `文件超过 ${fmtSize(limit)}，无法在线预览`
                  : undefined
              return <li key={file.id} className="outsource-files-row">
                <div className="outsource-files-summary">
                  {hasBatchDownload && <Checkbox aria-label={`选择 ${file.name}`} disabled={downloading} checked={selectedIds.includes(file.id)}
                    onChange={checked => setSelected(current => checked ? [...current, file.id] : current.filter(id => id !== file.id))} />}
                  <span>{file.name}</span>
                  {file.kind === 'EXPORT' && <Tag size="small" color="arcoblue">规范书</Tag>}
                </div>
                <div className="outsource-files-details">
                  <span>{file.sizeBytes == null ? '' : fmtSize(file.sizeBytes)}</span>
                  <Space size={4} className="outsource-files-actions">
                    {(canPreview || (canDownload && isArchive)) && <Tooltip content={previewDisabledReason} disabled={!previewDisabledReason} trigger={['hover', 'click']}>
                      <Button type="text" size="mini" aria-label={`${canPreview ? '预览' : '目录'} ${file.name}`} disabled={Boolean(previewDisabledReason)}
                        onClick={() => {
                          if (isArchive) setArchive(file)
                          else if (kind) setPreview({ id: file.id, originalName: file.name, ext, kind })
                        }}>{canPreview ? '预览' : '目录'}</Button>
                    </Tooltip>}
                    {canDownload && itemId != null && <SpecDownload itemId={itemId} fileId={file.id} name={file.name} />}
                    {canReadDetails && <Button type="text" size="mini" onClick={() => setReaderFile(file)}>访问记录</Button>}
                  </Space>
                </div>
              </li>
            })}
          </ul></>)}
      </div>}>
      <Button type="text" size="mini" aria-label={`功能规范书：${name}`} aria-expanded={visible} className="outsource-spec-trigger">
        <span className="table-cell-text">{name}</span>
      </Button>
    </Popover>
    {(canDownload || canPreview) && archive && itemId != null && <SpecArchive itemId={itemId} file={archive} onClose={() => setArchive(null)}
      canDownload={canDownload} canPreview={canPreview} reportEvent={reportEvent} canReadDetails={canReadDetails} />}
    {canReadDetails && readerFile && <SpecReadDetails itemId={itemId} file={readerFile} onClose={() => setReaderFile(null)} />}
    {canPreview && preview && <PreviewOutcomeContext.Provider value={report}>
      <FileBlobPreview file={preview} kind={preview.kind} realm={realm} loadBlob={previewBlob} onClose={() => setPreview(null)} />
    </PreviewOutcomeContext.Provider>}
  </>
}
