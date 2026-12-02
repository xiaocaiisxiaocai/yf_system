import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Button, Empty, Form, Input, Message, Modal, Popconfirm, Space, Tooltip, Typography } from '@arco-design/web-react'
import { IconPlus } from '@arco-design/web-react/icon'
import ResizableTable from '../../../../components/ResizableTable'
import EnterSubmit from '../../../../components/EnterSubmit'
import StatusTag from '../../../../components/StatusTag'
import DangerPopconfirm from '../../../../components/DangerPopconfirm'
import type { Company, CompanyContact } from '../../../api/types'
import { useOem } from '../../../OemContext'
import { useDiscardGuard } from '../../../../hooks/useDiscardGuard'
import { useLatestRequest, useLoadEffect } from '../../../useLoadEffect'
import { EllipsisText } from './shared'

interface ContactsPanelProps {
  company: Company
  refreshVersion: number
  onChanged: () => void
}

export default function ContactsPanel({ company, refreshVersion, onChanged }: ContactsPanelProps) {
  const { api } = useOem()
  const [rows, setRows] = useState<CompanyContact[]>([])
  const [loading, setLoading] = useState(true)
  const [failed, setFailed] = useState(false)
  const [adding, setAdding] = useState(false)
  const [editingContact, setEditingContact] = useState<CompanyContact | null>(null)
  const [saving, setSaving] = useState(false)
  const [form] = Form.useForm()
  const confirmDiscard = useDiscardGuard(form)
  const beginContactRequest = useLatestRequest()
  const companyId = company.id

  const load = useCallback(async () => {
    const isLatest = beginContactRequest()
    setLoading(true)
    try {
      const result = await api.contacts(companyId)
      if (!isLatest()) return
      setRows(result)
      setFailed(false)
    } catch {
      if (isLatest()) setFailed(true)
    } finally {
      if (isLatest()) setLoading(false)
    }
  }, [api, companyId, beginContactRequest])
  useLoadEffect(load)

  const appliedRefreshRef = useRef(refreshVersion)
  useEffect(() => {
    if (appliedRefreshRef.current === refreshVersion) return
    appliedRefreshRef.current = refreshVersion
    void load()
  }, [refreshVersion, load])

  const createContact = async () => {
    if (saving) return
    const values = await form.validate().catch(() => null)
    if (!values) return
    const email = String(values.email ?? '').trim()
    if (!email) { Message.warning('请输入邮箱'); return }
    setSaving(true)
    try {
      // 顺序按添加先后排：新联络人排在最后，编辑时保持原位置，不再让人手填排序号。
      const sortNo = editingContact ? editingContact.sortNo : rows.reduce((max, row) => Math.max(max, row.sortNo), 0) + 10
      const body = { name: values.name.trim(), email: email || null, sortNo }
      if (editingContact) await api.updateContact(editingContact.id, body)
      else await api.createContact(companyId, body)
      setAdding(false)
      form.resetFields()
      await load()
      onChanged()
      Message.success(editingContact ? '联络人已更新' : '联络人已添加')
    } catch {
      // The request layer displays errors; keep the form open for correction.
    } finally {
      setSaving(false)
    }
  }

  return (
    <section className="oem-subpanel oem-contacts-panel" aria-label="联络人">
      <div className="oem-subpanel-head">
        <div className="oem-subpanel-title">
          <h3>联络人</h3>
          <Typography.Text type="secondary">共 {rows.length} 位联络人</Typography.Text>
        </div>
        <Tooltip content="厂商已停用，请先启用" disabled={company.status === 'ACTIVE'}>
          <Button type="primary" size="small" icon={<IconPlus />} disabled={company.status !== 'ACTIVE'}
            onClick={() => { setEditingContact(null); form.resetFields(); setAdding(true) }}>新增联络人</Button>
        </Tooltip>
      </div>
      <div className="oem-subpanel-body">
        {failed && <Alert type="error" style={{ marginBottom: 12 }} content="联络人列表加载失败，请重试。" action={<Button size="small" loading={loading} onClick={() => void load()}>重试</Button>} />}
        {!loading && !failed && rows.length > 0 && rows.every((item) => item.status !== 'ACTIVE') && (
          <Alert type="warning" style={{ marginBottom: 12 }} content="该厂商所有联络人均已停用，传递单发布后将不会收到邮件通知。" />
        )}
        <ResizableTable tableId="oem-company-contacts" className="oem-contact-table" rowKey="id" size="small" loading={loading} data={rows}
          pagination={false} scroll={{ x: 536 }} noDataElement={<Empty description="暂无联络人" />} columns={[
            { title: '姓名', dataIndex: 'name', width: 140, ellipsis: true, render: (value: string) => <EllipsisText value={value} /> },
            { title: '邮箱', dataIndex: 'email', width: 220, ellipsis: true, render: (value: string | null) => <EllipsisText value={value} /> },
            { title: '状态', width: 68, align: 'center' as const, render: (_: unknown, row: CompanyContact) => <StatusTag status={row.status} size="small" /> },
            { title: '操作', width: 124, fixed: 'right' as const, render: (_: unknown, row: CompanyContact) => <Space size={4}>
              <Button size="mini" type="text" onClick={() => { setEditingContact(row); form.resetFields(); form.setFieldsValue(row); setAdding(true) }}>编辑</Button>
              {row.status === 'ACTIVE' ? (
                <DangerPopconfirm title="确认停用该联络人？" onOk={async () => { await api.setContactStatus(row.id, 'DISABLED'); Message.success('联络人已停用'); await load(); onChanged() }}>
                  <Button size="mini" type="text" status="danger">停用</Button>
                </DangerPopconfirm>
              ) : (
                <Popconfirm title="确认启用该联络人？" onOk={async () => { await api.setContactStatus(row.id, 'ACTIVE'); Message.success('联络人已启用'); await load(); onChanged() }}>
                  <Button size="mini" type="text" status="success">启用</Button>
                </Popconfirm>
              )}
            </Space> },
          ]} />
        <Modal className="form-dialog" title={editingContact ? '编辑联络人' : '新增联络人'} visible={adding} confirmLoading={saving}
          closable={!saving} maskClosable={!saving} escToExit={!saving} cancelButtonProps={{ disabled: saving }}
          onCancel={() => { if (!saving) confirmDiscard(() => setAdding(false)) }} onOk={() => void createContact()} unmountOnExit>
          <Form form={form} layout="vertical" onSubmit={() => void createContact()}>
            <Form.Item field="name" label="姓名" rules={[{ required: true, message: '请输入姓名' }, { maxLength: 64, message: '姓名最多 64 个字符' }]}><Input autoFocus /></Form.Item>
            <Form.Item field="email" label="邮箱" rules={[{ required: true, message: '请输入邮箱' }, { type: 'email', message: '邮箱格式不正确' }]}><Input /></Form.Item>
            <EnterSubmit />
          </Form>
        </Modal>
      </div>
    </section>
  )
}
