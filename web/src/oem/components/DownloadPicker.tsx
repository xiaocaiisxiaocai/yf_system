import { useState } from 'react'
import { Button, Modal } from '@arco-design/web-react'
import { IconDownload, IconEye } from '@arco-design/web-react/icon'
import { fmtSize } from '../../api/types'
import type { TransferFile } from '../api/types'
import { downloadOemFile } from './downloadOemFile'
import { actionSlots } from '../../components/ActionSlots'
import { useOem } from '../OemContext'
import ResizableTable from '../../components/ResizableTable'
import { canPreview } from './oemPreview'

/** Lists a transfer's readable files when there is more than one: each previews or starts its own browser download. */
export default function DownloadPicker({ title, files, onPreview, onClose }: {
  title: string; files: TransferFile[]; onPreview: (file: TransferFile) => void; onClose: () => void
}) {
  const { api } = useOem()
  const [busyId, setBusyId] = useState<number | null>(null)
  const download = async (file: TransferFile) => {
    setBusyId(file.id)
    try {
      await downloadOemFile(api, file.id)
    } catch {
      // The HTTP client already shows the reason.
    } finally {
      setBusyId(null)
    }
  }
  return (
    <Modal title={title} visible footer={null} onCancel={onClose} unmountOnExit style={{ width: 640 }}>
      <ResizableTable<TransferFile>
        tableId="oem-download-picker"
        growKey="name"
        rowKey="id"
        size="small"
        pagination={false}
        data={files}
        columns={[
          { key: 'name', title: '文件名', dataIndex: 'originalName', align: 'left' as const, ellipsis: true },
          { key: 'size', title: '大小', width: 96, render: (_: unknown, file: TransferFile) => fmtSize(file.sizeBytes) },
          {
            key: 'actions', title: '操作', width: 176,
            render: (_: unknown, file: TransferFile) => actionSlots([
              canPreview(file) && (
                <Button key="preview" size="mini" icon={<IconEye />} aria-label={`预览 ${file.originalName}`} onClick={() => onPreview(file)}>预览</Button>
              ),
              file.downloadable && <Button key="download" size="mini" icon={<IconDownload />} aria-label={`下载 ${file.originalName}`}
                loading={busyId === file.id} disabled={busyId !== null && busyId !== file.id}
                onClick={() => void download(file)}>下载</Button>,
            ], 'oem-file'),
          },
        ]}
      />
    </Modal>
  )
}
