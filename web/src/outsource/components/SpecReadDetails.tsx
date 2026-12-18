import { useEffect, useState } from 'react'
import { Empty, Modal, Tabs, Tag } from '@arco-design/web-react'
import { fmtTime } from '../../api/types'
import ResizableTable from '../../components/ResizableTable'
import LoadError from '../../components/LoadError'
import { DEFAULT_PAGE_SIZE } from '../../components/tablePagination'
import { useOem } from '../../oem/OemContext'

type Reader = { id: number; createdAt: string; employeeNo?: string | null; actorRealm?: string | null; detail?: Record<string, unknown> | null }

export function SpecReadTable({ rows, loading, total, page, pageSize, onPageChange, downloads = false, singleFile = false }: {
  rows: Reader[]; loading: boolean; total: number; page: number; pageSize: number
  onPageChange: (page: number, size: number) => void; singleFile?: boolean; downloads?: boolean
}) {
  return <ResizableTable<Reader> tableId={`spec-${downloads ? 'download' : 'read'}-${singleFile ? 'details' : 'log'}`}
    className={singleFile ? undefined : 'page-table audit-table'} rowKey="id" data={rows} loading={loading}
    noDataElement={<Empty description={downloads ? '暂无下载记录' : '暂无阅读记录'} />} scroll={{ x: singleFile ? 900 : 1235 }}
    columns={[
      ...singleFile ? [] : [
        { title: '工令编号', width: 135, render: (_: unknown, row: Reader) => String(row.detail?.workOrderNo ?? '-') },
        { title: '文件名称', width: 200, render: (_: unknown, row: Reader) => String(row.detail?.fileName ?? '-') },
      ],
      { title: '账号类型', width: 105, render: (_, row) => row.actorRealm === 'internal' ? '内部账号' : 'ODM/OEMA' },
      { title: '所属厂商', width: 130, render: (_, row) => row.actorRealm === 'internal' ? '-' : String(row.detail?.vendorName ?? '-') },
      { title: '登录账号', dataIndex: 'employeeNo', width: 125 },
      { title: '显示姓名', width: 115, render: (_, row) => String(row.detail?.actorName || row.employeeNo || '-') },
      ...downloads ? [
        { title: '下载时间', width: 175, render: (_: unknown, row: Reader) => fmtTime(row.createdAt) },
        { title: '下载结果', width: 110, render: (_: unknown, row: Reader) => row.detail?.result === 'success'
          ? <Tag color="green">成功</Tag> : row.detail?.result === 'failure' ? <Tag color="red">失败</Tag> : '-' },
      ] : [
        { title: '阅读次数', width: 88, render: (_: unknown, row: Reader) => String(row.detail?.readCount ?? '-') },
        { title: '首次打开时间', width: 175, render: (_: unknown, row: Reader) => fmtTime(String(row.detail?.firstReadAt)) },
        { title: '最近打开时间', width: 175, render: (_: unknown, row: Reader) => fmtTime(String(row.detail?.lastReadAt)) },
      ],
    ]} pagination={{ current: page, pageSize, total, onChange: onPageChange }} />
}

type SpecFile = { id: number; name: string; entryId?: number; archiveVersion?: string }

export function SpecReadDetails({ itemId, file, onClose }: { itemId: number; file: SpecFile; onClose: () => void }) {
  const { permissions } = useOem()
  const read = permissions.has('outsource:spec_read_log')
  const download = permissions.has('outsource:spec_download_log')
  const [selected, setSelected] = useState('read')
  if (!read && !download) return null
  const active = download && (!read || selected === 'download') ? 'download' : 'read'
  return <Modal visible title={'访问记录 · ' + file.name} onCancel={onClose} footer={null} style={{ width: 'min(980px, 96vw)' }}>
    <Tabs activeTab={active} onChange={setSelected}>
      {read && <Tabs.TabPane key="read" title="阅读记录" />}
      {download && <Tabs.TabPane key="download" title="下载记录" />}
    </Tabs>
    <FileLog key={active} itemId={itemId} file={file} downloads={active === 'download'} />
  </Modal>
}

function FileLog({ itemId, file, downloads }: { itemId: number; file: SpecFile; downloads: boolean }) {
  const { api } = useOem()
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [data, setData] = useState<{ list: Reader[]; total: number }>()
  const [failed, setFailed] = useState(false)
  const [retry, setRetry] = useState(0)
  useEffect(() => {
    let active = true
    void api.auditLogs({ action: downloads ? 'OEM_SPEC_DOWNLOAD' : 'OEM_SPEC', itemId, fileId: file.id, entryId: file.entryId, archiveVersion: file.archiveVersion, page, pageSize })
      .then(result => { if (active) setData(result) })
      .catch(() => { if (active) setFailed(true) })
    return () => { active = false }
  }, [api, downloads, itemId, file.id, file.entryId, file.archiveVersion, page, pageSize, retry])
  return failed ? <LoadError message="访问记录加载失败" onRetry={() => { setFailed(false); setRetry(n => n + 1) }} /> :
    <SpecReadTable singleFile downloads={downloads} rows={data?.list ?? []} loading={!data} total={data?.total ?? 0}
      page={page} pageSize={pageSize} onPageChange={(next, size) => {
        const requested = size === pageSize ? next : 1
        if (requested === page && size === pageSize) return
        setData(undefined)
        setPage(requested)
        setPageSize(size)
      }} />
}
