import { useEffect, useState } from 'react'
import { Empty, Modal } from '@arco-design/web-react'
import { fmtTime } from '../../api/types'
import ResizableTable from '../../components/ResizableTable'
import LoadError from '../../components/LoadError'
import { DEFAULT_PAGE_SIZE } from '../../components/tablePagination'
import { useOem } from '../../oem/OemContext'

type Reader = { id: number; employeeNo?: string | null; actorRealm?: string | null; detail?: Record<string, unknown> | null }

export function SpecReadTable({ rows, loading, total, page, pageSize, onPageChange, singleFile = false }: {
  rows: Reader[]; loading: boolean; total: number; page: number; pageSize: number
  onPageChange: (page: number, size: number) => void; singleFile?: boolean
}) {
  return <ResizableTable<Reader> tableId={singleFile ? 'spec-read-details' : 'spec-read-log'}
    className={singleFile ? undefined : 'page-table audit-table'} rowKey="id" data={rows} loading={loading}
    noDataElement={<Empty description="暂无阅读记录" />} scroll={{ x: singleFile ? 825 : 1150 }}
    columns={[
      ...singleFile ? [] : [
        { title: '工令编号', width: 135, render: (_: unknown, row: Reader) => String(row.detail?.workOrderNo ?? '-') },
        { title: '文件名称', width: 200, render: (_: unknown, row: Reader) => String(row.detail?.fileName ?? '-') },
      ],
      { title: '账号类型', width: 105, render: (_, row) => row.actorRealm === 'internal' ? '内部账号' : 'ODM/OEMA' },
      { title: '所属厂商', width: 130, render: (_, row) => row.actorRealm === 'internal' ? '-' : String(row.detail?.vendorName ?? '-') },
      { title: '登录账号', dataIndex: 'employeeNo', width: 125 },
      { title: '显示姓名', width: 115, render: (_, row) => String(row.detail?.actorName || row.employeeNo || '-') },
      { title: '首次打开时间', width: 175, render: (_, row) => fmtTime(String(row.detail?.firstReadAt)) },
      { title: '最近打开时间', width: 175, render: (_, row) => fmtTime(String(row.detail?.lastReadAt)) },
    ]} pagination={{ current: page, pageSize, total, onChange: onPageChange }} />
}

export function SpecReadDetails({ itemId, file, onClose }: {
  itemId: number; file: { id: number; name: string; entryId?: number; archiveVersion?: string }; onClose: () => void
}) {
  const { api } = useOem()
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [data, setData] = useState<{ list: Reader[]; total: number }>()
  const [failed, setFailed] = useState(false)
  const [retry, setRetry] = useState(0)
  useEffect(() => {
    let active = true
    void api.auditLogs({ action: 'OEM_SPEC', itemId, fileId: file.id, entryId: file.entryId, archiveVersion: file.archiveVersion, page, pageSize })
      .then(result => { if (active) setData(result) })
      .catch(() => { if (active) setFailed(true) })
    return () => { active = false }
  }, [api, itemId, file.id, file.entryId, file.archiveVersion, page, pageSize, retry])
  return <Modal visible title={'阅读明细 · ' + file.name} onCancel={onClose} footer={null} style={{ width: 'min(940px, 96vw)' }}>
    {failed ? <LoadError message="阅读明细加载失败" onRetry={() => { setFailed(false); setRetry(n => n + 1) }} /> :
      <SpecReadTable singleFile rows={data?.list ?? []} loading={!data} total={data?.total ?? 0} page={page} pageSize={pageSize}
        onPageChange={(next, size) => {
          const requested = size === pageSize ? next : 1
          if (requested === page && size === pageSize) return
          setData(undefined)
          setPage(requested)
          setPageSize(size)
        }} />}
  </Modal>
}
