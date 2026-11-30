import { useState } from 'react'
import { Checkbox, Message, Modal, Radio, Space } from '@arco-design/web-react'
import http from '../../../api/client'
import type { ApiResponses } from '../../../api/types'
import { busyModalProps, type ContactRow, type ContactVendor, type OnChanged, type RunAction } from './shared'

type Props = {
  rowIds: number[]
  rowById: Map<number, ContactRow>
  vendors: ContactVendor[]
  saving: boolean
  runAction: RunAction
  onClose: () => void
  onChanged: OnChanged
}

/** 设置一行或多行「给谁看」。 */
export default function VisibilityDialog({ rowIds, rowById, vendors, saving, runAction, onClose, onChanged }: Props) {
  const first = rowById.get(rowIds[0])
  const [visibility, setVisibility] = useState(first?.visibility ?? 'INTERNAL_ONLY')
  const [vendorIds, setVendorIds] = useState<number[]>(() => first?.vendorIds ? [...first.vendorIds] : [])

  const save = () => runAction(async () => {
    await http.put<ApiResponses['PUT /outsource/contacts/rows/visibility']>('/outsource/contacts/rows/visibility', {
      rows: rowIds.map((id) => ({ rowId: id, expectedVersion: rowById.get(id)?.version ?? 1 })),
      visibility,
      vendorIds: visibility === 'SPECIFIC_VENDORS' ? vendorIds : [],
    })
    onClose()
    Message.success('已更新可见范围')
    await onChanged()
  })

  return (
    <Modal
      title={rowIds.length > 1 ? `批量设置给谁看（共 ${rowIds.length} 行）` : '设置这一行给谁看'}
      visible
      onOk={() => void save()}
      {...busyModalProps(saving, onClose)}
    >
      <Space direction="vertical" style={{ width: '100%' }} size="medium">
        <Radio.Group direction="vertical" value={visibility} onChange={(v) => setVisibility(String(v))}>
          <Radio value="ALL_VENDORS">全部外包可见</Radio>
          <Radio value="SPECIFIC_VENDORS">仅勾选的外包厂商可见</Radio>
          <Radio value="INTERNAL_ONLY">仅公司内部可见（对所有外包隐藏）</Radio>
        </Radio.Group>
        {visibility === 'SPECIFIC_VENDORS' && (
          <Checkbox.Group value={vendorIds} onChange={(vals) => setVendorIds(vals as number[])}>
            <Space wrap>
              {vendors.filter((v) => v.status === 'ACTIVE').map((v) => (
                <Checkbox key={v.id} value={v.id}>{v.name}</Checkbox>
              ))}
            </Space>
          </Checkbox.Group>
        )}
      </Space>
    </Modal>
  )
}
