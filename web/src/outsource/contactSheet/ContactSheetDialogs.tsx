import { useState } from 'react'
import { Checkbox, Message, Modal, Select, Space } from '@arco-design/web-react'
import { sheetApi } from './sheetApi'

/** 从其他厂商复制：联络行（项目、窗口/主管、群聊名、串接工作）。 */
export function CopyDialog({ vendorId, vendors, onClose, onSaved }: {
  vendorId: number
  vendors: { id: number; name: string }[]
  onClose: () => void
  onSaved: () => Promise<void>
}) {
  const [source, setSource] = useState<number | undefined>()
  const [replaceRows, setReplaceRows] = useState(false)
  const [saving, setSaving] = useState(false)
  const save = async () => {
    if (saving) return
    if (!source) { Message.warning('请选择来源厂商'); return }
    setSaving(true)
    try {
      await sheetApi.copyFrom(vendorId, { sourceVendorId: source, replaceRows })
      Message.success('已复制，可继续修改')
      await onSaved()
    } catch { /* 请求层已提示 */ } finally { setSaving(false) }
  }
  return (
    <Modal className="form-dialog" title="从其他厂商复制" visible confirmLoading={saving} closable={!saving} maskClosable={false}
      escToExit={!saving} onOk={() => void save()} onCancel={() => { if (!saving) onClose() }} unmountOnExit>
      <Space direction="vertical" size="medium" style={{ width: '100%' }}>
        <Select showSearch placeholder="来源厂商" value={source} onChange={setSource}>
          {vendors.filter((v) => v.id !== vendorId).map((v) => <Select.Option key={v.id} value={v.id}>{v.name}</Select.Option>)}
        </Select>
        <Checkbox checked={replaceRows} onChange={setReplaceRows}>先清空本厂商现有联络行</Checkbox>
      </Space>
    </Modal>
  )
}
