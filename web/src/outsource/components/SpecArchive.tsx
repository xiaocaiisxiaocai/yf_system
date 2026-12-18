import { useEffect, useMemo, useRef, useState } from 'react'
import { Button, Empty, Input, Message, Modal, Pagination, Spin, Tag } from '@arco-design/web-react'
import { IconDown, IconFile, IconFolder, IconRight, IconSearch } from '@arco-design/web-react/icon'
import { fmtSize, type ApiResponses } from '../../api/types'
import { requestErrorMessage } from '../../api/requestError'
import LoadError from '../../components/LoadError'
import { PreviewOutcomeContext } from '../../components/previewOutcome'
import { useOem } from '../../oem/OemContext'
import { specPreviewKind } from './specPreviewKind'
import { FileBlobPreview, type FilePreviewKind } from '../../oem/components/OemFilePreview'
import { OEM_PREVIEW_MAX_BYTES } from '../../oem/components/oemPreview'
import { extensionOf } from '../../utils/uploadExtensions'
import SpecDownload from './SpecDownload'
import { SpecReadDetails } from './SpecReadDetails'
import { useSpecReceipt, type ReportEvent } from './useSpecReceipt'
import './SpecArchive.css'

type Listing = ApiResponses['GET /outsource/items/{id}/function-spec/files/{fileId}/archive']
type Entry = Listing['entries'][number]
type Row = { path: string; name: string; entry?: Entry }
const pageSize = 100

// Many archives only store file paths. Include their implicit parent folders exactly once.
function directoryRows(entries: Entry[]) {
  const directories = new Map<string, Row>()
  const rows: Row[] = []
  for (const entry of entries) {
    const path = entry.path.replaceAll('\\', '/').replace(/\/+$/, '')
    const parts = path.split('/')
    const name = parts.at(-1)!
    if (!entry.directory) {
      rows.push({ path, name, entry })
      parts.pop()
    }
    let parent = ''
    for (const part of parts) {
      parent = parent ? parent + '/' + part : part
      if (!directories.has(parent)) directories.set(parent, { path: parent, name: part })
    }
  }
  const collator = new Intl.Collator('zh-CN', { numeric: true })
  return [...directories.values(), ...rows].sort((a, b) => {
    const left = a.path.split('/')
    const right = b.path.split('/')
    for (let i = 0; i < Math.min(left.length, right.length); i++) {
      const isFile = Number(i === left.length - 1 && !!a.entry) - Number(i === right.length - 1 && !!b.entry)
      if (isFile) return isFile
      if (left[i] !== right[i]) return collator.compare(left[i], right[i]) || (left[i] < right[i] ? -1 : 1)
    }
    return left.length - right.length
  })
}

export default function SpecArchive({ itemId, file, canDownload, canPreview, canReadDetails, reportEvent, onClose }: {
  itemId: number; file: { id: number; name: string }; canReadDetails: boolean; canDownload: boolean; canPreview: boolean; reportEvent: ReportEvent; onClose: () => void
}) {
  const { api, realm } = useOem()
  const [listing, setListing] = useState<{ data: Listing; ticket?: string }>()
  const [error, setError] = useState('')
  const [retry, setRetry] = useState(0)
  const [query, setQuery] = useState('')
  const [collapsed, setCollapsed] = useState(new Set<string>())
  const [page, setPage] = useState(1)
  const [preview, setPreview] = useState<{ entry: Entry; kind: FilePreviewKind }>()
  const [read, setRead] = useState<Entry>()
  useEffect(() => {
    const controller = new AbortController()
    void api.specArchive(realm, itemId, file.id, controller.signal).then(({ data, headers }) => {
      if (!controller.signal.aborted) setListing({ data, ticket: headers?.['x-spec-ticket'] })
    }).catch(reason => {
      if (!controller.signal.aborted) setError(requestErrorMessage(reason, '压缩包目录加载失败'))
    })
    return () => controller.abort()
  }, [api, realm, itemId, file.id, retry])

  const reported = useRef<string>()
  useEffect(() => {
    if (!canPreview || !listing?.ticket || reported.current === listing.ticket) return
    reported.current = listing.ticket
    void reportEvent(file.id, { action: 'preview', result: 'success', ticket: listing.ticket }).catch(() => {})
  }, [listing, file.id, reportEvent, canPreview])
  const { previewBlob, report } = useSpecReceipt(
    (id, signal, progress) => api.specArchiveBlob(realm, itemId, file.id, id, listing!.data.version, signal, progress).catch((reason: unknown) => {
      // The archive changed after the listing was read: the old version can never succeed, so read the listing again.
      if ((reason as { response?: { status?: number } })?.response?.status === 409) {
        setPreview(undefined)
        setListing(undefined)
        setRetry(count => count + 1)
        Message.warning('压缩包已更新，已重新读取目录，请重新预览')
      }
      throw reason
    }),
    (_, event) => reportEvent(file.id, event),
  )
  const rows = useMemo(() => directoryRows(listing?.data.entries ?? []), [listing])
  const term = query.trim().toLowerCase()
  const visible = useMemo(() => rows.filter(row => {
    if (term) return row.entry && row.path.toLowerCase().includes(term)
    for (let i = row.path.indexOf('/'); i >= 0; i = row.path.indexOf('/', i + 1)) {
      if (collapsed.has(row.path.slice(0, i))) return false
    }
    return true
  }), [rows, term, collapsed])
  // Folding a folder can leave fewer pages than the page being shown.
  const current = Math.min(page, Math.max(1, Math.ceil(visible.length / pageSize)))

  return <>
    <Modal visible title={'压缩包目录 · ' + file.name} onCancel={onClose} footer={null}
      style={{ width: 'min(900px, 96vw)' }} className="spec-archive" escToExit={!read && !preview}>
      {error ? <LoadError message={error} onRetry={() => { setError(''); setRetry(count => count + 1) }} />
        : !listing ? <div role="status"><Spin /> 正在读取目录…</div> : <>
          <div className="spec-archive-tools">
            <Input prefix={<IconSearch />} placeholder="搜索文件名或路径" value={query} allowClear
              onChange={text => { setQuery(text); setPage(1) }} />
            <span>{term ? `匹配 ${visible.length} 个文件` : `共 ${rows.filter(row => row.entry).length} 个文件`}</span>
          </div>
          <div className="spec-archive-scroll" key={current}>
            <table>
              <thead><tr><th>名称</th><th>类型</th><th>大小</th><th>操作</th></tr></thead>
              <tbody>{visible.slice((current - 1) * pageSize, current * pageSize).map(({ entry, path, name }) => {
                const ext = extensionOf(name)
                const kind = specPreviewKind(ext, true)
                const reason = entry?.encrypted ? '已加密' : !kind ? '不支持预览'
                  : entry && entry.sizeBytes > OEM_PREVIEW_MAX_BYTES ? '超过 50 MB' : ''
                const open = !collapsed.has(path)
                return <tr key={entry ? 'file:' + entry.id : 'dir:' + path}>
                  <td title={path}>
                    <div style={{ paddingLeft: term ? 0 : Math.min(7, path.split('/').length - 1) * 16 }}>
                      {entry ? <><IconFile /> <bdi>{term ? path : name}</bdi></> :
                        <button type="button" aria-expanded={open} onClick={() => {
                          const next = new Set(collapsed)
                          if (open) next.add(path)
                          else next.delete(path)
                          setCollapsed(next)
                        }}>
                          {open ? <IconDown /> : <IconRight />} <IconFolder /> <bdi>{name}</bdi>
                        </button>}
                    </div>
                  </td>
                  <td>{entry ? ext.toUpperCase() || '文件' : '文件夹'}</td>
                  <td>{entry ? fmtSize(entry.sizeBytes) : '—'}</td>
                  <td>{entry && <>
                    {canPreview && (reason ? <Tag>{reason}</Tag> : <Button type="text" size="mini" aria-label={'预览 ' + path}
                      onClick={() => kind && setPreview({ entry, kind })}>预览</Button>)}
                    {canDownload && !entry.encrypted && entry.sizeBytes <= OEM_PREVIEW_MAX_BYTES &&
                      <SpecDownload itemId={itemId} fileId={file.id} name={path}
                        entry={{ id: entry.id, version: listing.data.version }} onStale={() => {
                          setRead(undefined)
                          setListing(undefined)
                          setRetry(count => count + 1)
                        }} />}
                    {canReadDetails && <Button type="text" size="mini" onClick={() => setRead(entry)}>访问记录</Button>}
                  </>}</td>
                </tr>
              })}</tbody>
            </table>
            {!visible.length && <Empty description={term ? '未找到匹配的文件' : '压缩包为空'} />}
          </div>
          {visible.length > pageSize && <Pagination current={current} total={visible.length} pageSize={pageSize} onChange={setPage} />}
        </>}
    </Modal>
    {canPreview && preview && <PreviewOutcomeContext.Provider value={report}>
      <FileBlobPreview realm={realm} kind={preview.kind} onClose={() => setPreview(undefined)} loadBlob={previewBlob}
        file={{ id: preview.entry.id, originalName: preview.entry.path, ext: extensionOf(preview.entry.path) }} />
    </PreviewOutcomeContext.Provider>}
    {canReadDetails && read && listing && <SpecReadDetails itemId={itemId} onClose={() => setRead(undefined)}
      file={{ id: file.id, entryId: read.id, archiveVersion: listing.data.version, name: read.path }} />}
  </>
}
