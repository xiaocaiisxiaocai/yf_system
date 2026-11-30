import { useCallback, useRef, useState } from 'react'
import { Alert, Button, Drawer, Empty, Input, Message, Modal, Tag } from '@arco-design/web-react'
import { DEFAULT_PAGE_SIZE } from '../../../../components/tablePagination'
import ResizableTable from '../../../../components/ResizableTable'
import DangerPopconfirm from '../../../../components/DangerPopconfirm'
import type { InternalRecipient } from '../../../api/types'
import { useOem } from '../../../OemContext'
import { useLoadEffect } from '../../../useLoadEffect'

/**
 * The notification list, the same for every vendor. Everyone with ODM/OEMA view + download is on it by default;
 * people removed here are no longer offered to a vendor when it sends files.
 */
export default function InternalRecipientsDrawer({ open, onClose }: { open: boolean; onClose: () => void }) {
  const { api } = useOem()
  const [rows, setRows] = useState<InternalRecipient[]>([])
  const [keyword, setKeyword] = useState('')
  const [loading, setLoading] = useState(false)
  const [failed, setFailed] = useState(false)
  const [busyId, setBusyId] = useState<number | null>(null)
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [importOpen, setImportOpen] = useState(false)
  const [importing, setImporting] = useState(false)
  const [picked, setPicked] = useState<number[]>([])
  const loadId = useRef(0)

  const load = useCallback(async () => {
    const current = ++loadId.current
    if (!open) { setRows([]); setFailed(false); setLoading(false); return }
    setLoading(true)
    try {
      const result = await api.allInternalRecipients()
      if (loadId.current !== current) return
      setRows(result)
      setFailed(false)
    } catch {
      if (loadId.current === current) setFailed(true)
    } finally {
      if (loadId.current === current) setLoading(false)
    }
  }, [api, open])
  useLoadEffect(load)

  const toggle = async (person: InternalRecipient) => {
    if (busyId !== null) return
    setBusyId(person.userId)
    try {
      const result = await api.setRecipientRemovedFromAll(person.userId, !person.removed)
      loadId.current += 1
      setRows(result)
    } catch {
      // The request layer displays the reason.
    } finally {
      setBusyId(null)
    }
  }

  const removedRows = rows.filter(person => person.removed)
  const openImport = () => { setPicked([]); setImportOpen(true) }
  /** Re-import: the removed people the administrator ticks go back on the list. */
  const reimport = async () => {
    if (importing || picked.length === 0) return
    setImporting(true)
    try {
      const result = await api.restoreRecipients(picked)
      loadId.current += 1
      setRows(result)
      setImportOpen(false)
      Message.success(`已重新导入 ${picked.length} 人`)
    } catch {
      // The request layer displays the reason.
    } finally {
      setImporting(false)
    }
  }

  const term = keyword.trim().toLowerCase()
  const shown = rows
    .filter(person => !term || [person.realName, person.employeeNo, person.departmentName ?? ''].some(value => value.toLowerCase().includes(term)))
    .sort((a, b) => Number(a.removed) - Number(b.removed))
  return (
    <Drawer width="min(760px, 100vw)" title="可通知人员" visible={open}
      onCancel={onClose} unmountOnExit footer={<Button onClick={onClose}>关闭</Button>}>
      {failed && <Alert type="error" style={{ marginBottom: 12 }} content="可通知人员加载失败，请重试。" action={<Button size="small" loading={loading} onClick={() => void load()}>重试</Button>} />}
      <div style={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'space-between', alignItems: 'center', gap: 12, marginBottom: 12 }}>
        <Input.Search allowClear placeholder="姓名、工号或组织" style={{ width: 'min(260px, 100%)' }} value={keyword} onChange={(value) => { setKeyword(value); setPage(1) }} />
        <Button disabled={loading || removedRows.length === 0} onClick={openImport}>重新导入</Button>
      </div>
      <Modal title="重新导入" visible={importOpen} onCancel={() => !importing && setImportOpen(false)} onOk={() => void reimport()}
        okText="导入" confirmLoading={importing} closable={!importing} maskClosable={!importing} escToExit={!importing}
        cancelButtonProps={{ disabled: importing }} okButtonProps={{ disabled: picked.length === 0 }} unmountOnExit>
        <ResizableTable tableId="oem-internal-recipients-reimport" rowKey="userId" size="small" pagination={false} data={removedRows}
          scroll={{ y: 320 }}
          rowSelection={{ type: 'checkbox', selectedRowKeys: picked, onChange: (keys) => setPicked(keys as number[]) }}
          columns={[
            { title: '姓名', render: (_: unknown, person: InternalRecipient) => `${person.realName}（${person.employeeNo}）` },
            { title: '组织', render: (_: unknown, person: InternalRecipient) => person.departmentName ?? '-' },
          ]}
        />
      </Modal>
      <ResizableTable tableId="oem-internal-recipients" rowKey="userId" size="small" loading={loading} data={shown}
        scroll={{ y: 'max(200px, calc(100dvh - 330px))' }}
        pagination={{ total: shown.length, current: page, pageSize,
          onChange: (nextPage, nextSize) => { setPage(nextPage); setPageSize(nextSize) } }}
        noDataElement={<Empty description="没有具备 ODM/OEMA 查看和下载权限的人员" />}
        columns={[
          { title: '姓名', width: 160, render: (_: unknown, person: InternalRecipient) => `${person.realName}（${person.employeeNo}）` },
          { title: '组织', width: 140, render: (_: unknown, person: InternalRecipient) => person.departmentName ?? '-' },
          { title: '邮箱', width: 180, render: (_: unknown, person: InternalRecipient) => person.email ?? '-' },
          {
            title: '状态', width: 110, render: (_: unknown, person: InternalRecipient) => person.removed
              ? <Tag>已移除</Tag>
              : person.canReceive ? <Tag color="green">可通知</Tag> : <Tag color="orange">{person.unavailableReason ?? '无法接收'}</Tag>,
          },
          {
            title: '操作', width: 80, render: (_: unknown, person: InternalRecipient) => (
              person.removed
                ? <Button size="mini" type="text" loading={busyId === person.userId}
                  disabled={busyId !== null && busyId !== person.userId} onClick={() => void toggle(person)}>恢复</Button>
                : <DangerPopconfirm title={`确认将「${person.realName}」移出可通知人员？`} okText="确认移除" onOk={() => toggle(person)}>
                  <Button size="mini" type="text" status="danger" loading={busyId === person.userId}
                    disabled={busyId !== null && busyId !== person.userId}>移除</Button>
                </DangerPopconfirm>
            ),
          },
        ]}
      />
    </Drawer>
  )
}
