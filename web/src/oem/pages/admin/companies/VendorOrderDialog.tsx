import { useEffect, useRef, useState } from 'react'
import { Alert, Button, Empty, Modal, Space, Spin, Tooltip } from '@arco-design/web-react'
import { IconArrowDown, IconArrowUp, IconDragDotVertical } from '@arco-design/web-react/icon'
import StatusTag from '../../../../components/StatusTag'
import { isVersionConflict } from '../../../../api/versionConflict'
import { oemRequestError } from '../../../api/requestError'
import type { CompanyOrderItem } from '../../../api/types'
import { useOem } from '../../../OemContext'

/** Moves the row with id `source` to where `target` is. */
function moveVendor(rows: CompanyOrderItem[], source: number, target: number): CompanyOrderItem[] {
  const from = rows.findIndex(row => row.id === source)
  const to = rows.findIndex(row => row.id === target)
  if (from < 0 || to < 0 || from === to) return rows
  const next = [...rows]
  const [moved] = next.splice(from, 1)
  next.splice(to, 0, moved)
  return next
}

/** 调整厂商顺序：外发工令、文件传递单、公告等处的厂商页签和下拉都按这里的顺序排列。 */
export default function VendorOrderDialog({ onClose, onSaved }: { onClose: () => void; onSaved: () => void }) {
  const { api } = useOem()
  const [baseline, setBaseline] = useState<CompanyOrderItem[] | null>(null)
  const [rows, setRows] = useState<CompanyOrderItem[]>([])
  const [loadError, setLoadError] = useState('')
  const [error, setError] = useState('')
  const [conflict, setConflict] = useState(false)
  const [busy, setBusy] = useState(false)
  const dragging = useRef<number | null>(null)
  const [over, setOver] = useState<number | null>(null)

  async function load() {
    setBusy(true)
    setLoadError('')
    try {
      const list = await api.companyOrder()
      setBaseline(list)
      setRows(list)
      setConflict(false)
      setError('')
    } catch (e) {
      setLoadError(oemRequestError(e, '厂商顺序加载失败'))
    } finally {
      setBusy(false)
    }
  }
  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => { void load() }, [])

  const changed = baseline !== null && rows.some((row, index) => baseline[index]?.id !== row.id)
  const locked = busy || conflict

  async function save() {
    if (!changed || locked) return
    setBusy(true)
    setError('')
    try {
      await api.saveCompanyOrder(rows.map(row => row.id))
      onSaved()
    } catch (e) {
      setConflict(isVersionConflict(e))
      setError(oemRequestError(e, '保存厂商顺序失败'))
    } finally {
      setBusy(false)
    }
  }

  return (
    <Modal visible title="调整厂商顺序" style={{ width: 'min(520px, 96vw)' }} maskClosable={false} closable={!busy}
      onCancel={() => { if (!busy) onClose() }}
      footer={<Space>
        <Button disabled={busy} onClick={onClose}>取消</Button>
        {conflict
          ? <Button type="primary" loading={busy} onClick={() => void load()}>刷新并重新排序</Button>
          : <Button type="primary" loading={busy} disabled={!changed} onClick={() => void save()}>保存</Button>}
      </Space>}>
      {error && <Alert type="error" style={{ marginBottom: 12 }} content={error} />}
      {loadError ? <Alert type="error" content={loadError} action={<Button size="small" onClick={() => void load()}>重试</Button>} />
        : baseline === null ? <Spin style={{ display: 'block', textAlign: 'center' }} />
        : rows.length === 0 ? <Empty description="暂无厂商" />
        : (
          <ol className="oem-vendor-order" aria-label="厂商顺序">
            {rows.map((row, index) => (
              // The whole row is the drag source and drop target, so nothing (a tooltip, the handle) gets in the way.
              <li key={row.id} className={`oem-vendor-order-row${over === row.id ? ' is-drop-target' : ''}`}
                draggable={!locked} title="拖动调整顺序"
                onDragStart={(event) => { dragging.current = row.id; event.dataTransfer.effectAllowed = 'move'; event.dataTransfer.setData('text/plain', String(row.id)) }}
                onDragEnd={() => { dragging.current = null; setOver(null) }}
                onDragOver={(event) => {
                  if (locked || dragging.current === null) return
                  event.preventDefault()
                  event.dataTransfer.dropEffect = 'move'
                  if (over !== row.id) setOver(row.id)
                }}
                onDrop={(event) => {
                  event.preventDefault()
                  if (!locked && dragging.current !== null) setRows(moveVendor(rows, dragging.current, row.id))
                  dragging.current = null
                  setOver(null)
                }}>
                <IconDragDotVertical className="oem-vendor-order-handle" aria-hidden />
                <span className="oem-vendor-order-index">{index + 1}</span>
                <span className="oem-vendor-order-name" title={row.name}>{row.name}</span>
                <StatusTag status={row.status} size="small" />
                <Space size={0}>
                  <Tooltip content="上移"><Button type="text" size="mini" icon={<IconArrowUp />} aria-label={`${row.name}上移`}
                    disabled={index === 0 || locked} onClick={() => setRows(moveVendor(rows, row.id, rows[index - 1].id))} /></Tooltip>
                  <Tooltip content="下移"><Button type="text" size="mini" icon={<IconArrowDown />} aria-label={`${row.name}下移`}
                    disabled={index === rows.length - 1 || locked} onClick={() => setRows(moveVendor(rows, row.id, rows[index + 1].id))} /></Tooltip>
                </Space>
              </li>
            ))}
          </ol>
        )}
    </Modal>
  )
}
