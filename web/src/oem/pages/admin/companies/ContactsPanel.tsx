import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Button, Checkbox, Form, Input, Message, Modal, Popconfirm, Space, Tag, Tooltip, Typography } from '@arco-design/web-react'
import { IconPlus } from '@arco-design/web-react/icon'
import { isVersionConflict } from '../../../../api/versionConflict'
import EnterSubmit from '../../../../components/EnterSubmit'
import StatusTag from '../../../../components/StatusTag'
import DangerPopconfirm from '../../../../components/DangerPopconfirm'
import type { Company, CompanyContact } from '../../../api/types'
import { useOem } from '../../../OemContext'
import { OUTSOURCE_PERMISSIONS } from '../../../../outsource/outsourceNavigation'
import { useDiscardGuard } from '../../../../hooks/useDiscardGuard'
import { useLatestRequest, useLoadEffect } from '../../../useLoadEffect'
import { EllipsisText } from './shared'

interface ContactsPanelProps {
  company: Company
  enabled: boolean
  refreshVersion: number
  onChanged: () => void
}

export function useContactsSection({ company, enabled, refreshVersion, onChanged }: ContactsPanelProps) {
  const { api, permissions } = useOem()
  const canManageRecipients = typeof company.hasOutsourceRecipients === 'boolean'
    && permissions.has(OUTSOURCE_PERMISSIONS.settings) && permissions.has(OUTSOURCE_PERMISSIONS.recipientSettings)
  const [rows, setRows] = useState<CompanyContact[]>([])
  const [loading, setLoading] = useState(true)
  const [failed, setFailed] = useState(false)
  const [adding, setAdding] = useState(false)
  const [editingContact, setEditingContact] = useState<CompanyContact | null>(null)
  const [deleting, setDeleting] = useState<CompanyContact | null>(null)
  const [saving, setSaving] = useState(false)
  const [form] = Form.useForm()
  const confirmDiscard = useDiscardGuard(form)
  const beginContactRequest = useLatestRequest()
  const companyId = company.id

  const load = useCallback(async () => {
    if (!enabled) { setLoading(false); return }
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
  }, [api, companyId, enabled, beginContactRequest])
  useLoadEffect(load)

  const appliedRefreshRef = useRef(refreshVersion)
  useEffect(() => {
    if (appliedRefreshRef.current === refreshVersion) return
    appliedRefreshRef.current = refreshVersion
    void load()
  }, [refreshVersion, load])

  const removeContact = async () => {
    if (!deleting || saving) return
    setSaving(true)
    try {
      await api.deleteContact(deleting.id, deleting.email ?? '')
      setDeleting(null)
      await load()
      onChanged()
      Message.success('联络人已删除')
    } catch {
      // 保留对话框，错误由请求层提示。
    } finally {
      setSaving(false)
    }
  }

  const createContact = async () => {
    if (saving) return
    const values = await form.validate().catch(() => null)
    if (!values) return
    const email = String(values.email ?? '').trim()
    if (!email) { Message.warning('请输入邮箱'); return }
    setSaving(true)
    try {
      // 顺序按添加先后排：新联络人排在最后，编辑时保持原位置，不再让人手填排序号。
      const sortNo = editingContact ? editingContact.sortNo : Math.min(9999, rows.reduce((max, row) => Math.max(max, row.sortNo), 0) + 10)
      const outsourceRecipient = values.outsourceRecipient === true
      const body = {
        name: values.name.trim(), email, sortNo, transferRecipient: values.transferRecipient === true,
        ...(canManageRecipients && outsourceRecipient !== Boolean(editingContact?.outsourceRecipient) && { outsourceRecipient }),
        ...(editingContact && { expectedEmail: editingContact.email ?? '', expectedVersion: editingContact.version }),
      }
      if (editingContact) await api.updateContact(editingContact.id, body)
      else await api.createContact(companyId, body)
      setAdding(false)
      form.resetFields()
      await load()
      onChanged()
      Message.success(editingContact ? '联络人已更新' : '联络人已添加')
    } catch (error) {
      // The request layer displays errors; keep the form open for correction.
      if (isVersionConflict(error)) await load()
    } finally {
      setSaving(false)
    }
  }

  const title = (
    <div className="oem-subpanel-title">
      <h3>联络人</h3>
      <Typography.Text type="secondary">共 {rows.length} 位联络人</Typography.Text>
      <Tooltip content="厂商已停用，请先启用" disabled={company.status === 'ACTIVE'}>
        <Button type="primary" size="mini" icon={<IconPlus />} disabled={company.status !== 'ACTIVE'}
          onClick={() => { setEditingContact(null); form.resetFields(); form.setFieldsValue({ outsourceRecipient: false, transferRecipient: true }); setAdding(true) }}>新增联络人</Button>
      </Tooltip>
    </div>
  )
  const notices = (
    <>
        {failed && <Alert type="error" style={{ marginBottom: 12 }} content="联络人列表加载失败，请重试。" action={<Button size="small" loading={loading} onClick={() => void load()}>重试</Button>} />}
        {!loading && !failed && rows.length > 0 && !rows.some(item => item.status === 'ACTIVE' && item.transferRecipient !== false) && (
          <Alert type="warning" style={{ marginBottom: 12 }} content="该厂商没有可接收传递单通知的联络人。" />
        )}
    </>
  )
  const columns = [
            { key: 'contactName', title: '姓名', width: 140, ellipsis: true, render: (_: unknown, row: CompanyContact) => <EllipsisText value={row.name} /> },
            { key: 'contactEmail', title: '邮箱', width: 220, ellipsis: true, render: (_: unknown, row: CompanyContact) => <EllipsisText value={row.email} /> },
            { key: 'transferRecipient', title: '传递单通知', width: 96, align: 'center' as const, render: (_: unknown, row: CompanyContact) =>
              row.transferRecipient ? <Tag size="small" color="green">是</Tag> : '否' },
            { key: 'outsourceRecipient', title: '外协收件', width: 82, align: 'center' as const, render: (_: unknown, row: CompanyContact) =>
              row.outsourceRecipient ? <Tag size="small" color="green">是</Tag> : '否' },
            { key: 'contactStatus', title: '状态', width: 68, align: 'center' as const, render: (_: unknown, row: CompanyContact) => <StatusTag status={row.status} size="small" /> },
            { key: 'contactActions', title: '操作', width: 176, render: (_: unknown, row: CompanyContact) => <Space size={4}>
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
              <Tooltip content="需要维护该厂商外协收件人的权限" disabled={!row.outsourceRecipient || canManageRecipients}>
                <Button size="mini" type="text" status="danger" disabled={row.outsourceRecipient && !canManageRecipients}
                  aria-label={`删除联络人 ${row.name}`} onClick={() => setDeleting(row)}>删除</Button>
              </Tooltip>
            </Space> },
  ]
  const modal = (
      <>
        <Modal title="删除联络人" visible={!!deleting} confirmLoading={saving} okText="删除" okButtonProps={{ status: 'danger' }}
          closable={!saving} maskClosable={!saving} escToExit={!saving} cancelButtonProps={{ disabled: saving }}
          onCancel={() => { if (!saving) setDeleting(null) }} onOk={() => void removeContact()} unmountOnExit>
          <p style={{ overflowWrap: 'anywhere' }}>确认删除联络人「{deleting?.name}」{deleting?.email ? '（' + deleting.email + '）' : ''}？</p>
          {deleting?.outsourceRecipient && <Typography.Text type="secondary">删除后，该联络人将从外协收件人中移除。</Typography.Text>}
        </Modal>
        <Modal className="form-dialog" title={editingContact ? '编辑联络人' : '新增联络人'} visible={adding} confirmLoading={saving}
          closable={!saving} maskClosable={!saving} escToExit={!saving} cancelButtonProps={{ disabled: saving }}
          onCancel={() => { if (!saving) confirmDiscard(() => setAdding(false)) }} onOk={() => void createContact()} unmountOnExit>
          <Form form={form} layout="vertical" onSubmit={() => void createContact()}>
            <Form.Item field="name" label="姓名" rules={[{ required: true, message: '请输入姓名' }, { maxLength: 64, message: '姓名最多 64 个字符' }]}><Input autoFocus /></Form.Item>
            <Form.Item field="email" label="邮箱" rules={[{ required: true, message: '请输入邮箱' }, { type: 'email', message: '邮箱格式不正确' }]}>
              <Input disabled={editingContact?.outsourceRecipient && !canManageRecipients} />
            </Form.Item>
            <Form.Item field="transferRecipient" triggerPropName="checked">
              <Checkbox disabled={saving}>传递单通知</Checkbox>
            </Form.Item>
            {canManageRecipients && <Form.Item field="outsourceRecipient" triggerPropName="checked">
              <Checkbox disabled={saving}>外协收件</Checkbox>
            </Form.Item>}
            <EnterSubmit />
          </Form>
        </Modal>
      </>
  )

  return { rows, loading, title, notices, modal, columns }
}
