import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Button, Checkbox, Form, Input, Message, Modal, Popconfirm, Space, Tooltip, Typography } from '@arco-design/web-react'
import { IconPlus } from '@arco-design/web-react/icon'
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
  enabled: boolean
  refreshVersion: number
  vendorEmails?: ReadonlySet<string>
  onChanged: (synced?: boolean) => void
}

export function useContactsSection({ company, enabled, refreshVersion, vendorEmails, onChanged }: ContactsPanelProps) {
  const { api } = useOem()
  const [rows, setRows] = useState<CompanyContact[]>([])
  const [loading, setLoading] = useState(true)
  const [failed, setFailed] = useState(false)
  const [adding, setAdding] = useState(false)
  const [editingContact, setEditingContact] = useState<CompanyContact | null>(null)
  const [deleting, setDeleting] = useState<CompanyContact | null>(null)
  const [sync, setSync] = useState(false)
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

  const typedEmail = String(Form.useWatch('email', form) ?? '').trim().toLowerCase()
  const selected = deleting ?? editingContact
  const previousEmail = selected?.email?.trim().toLowerCase()
  const shared = Boolean(previousEmail && rows.some(row => row.id !== selected?.id && row.email?.trim().toLowerCase() === previousEmail))
  const listed = Boolean(previousEmail && vendorEmails?.has(previousEmail))
  const alreadyAdded = vendorEmails?.has(typedEmail)
  const replacing = listed && !shared && typedEmail !== previousEmail
  const canSync = vendorEmails && (deleting ? listed && !shared : company.status === 'ACTIVE' && (!alreadyAdded || replacing))

  function syncControl() {
    if (!vendorEmails) return null
    if (!canSync) {
      const message = deleting
        ? !listed ? '该邮箱未加入外协邮箱' : '其他联络人也使用此邮箱，将保留外协邮箱。'
        : alreadyAdded ? '已加入外协邮箱' : '厂商已停用，暂不能同步外协邮箱。'
      return <Typography.Text type="secondary">{message}</Typography.Text>
    }
    const label = deleting ? '同时从外协邮箱移除' : replacing
      ? alreadyAdded ? '新邮箱已存在，同时移除旧外协邮箱' : '同时更新外协邮箱'
      : '同时添加至外协邮箱'
    return <div>
      <Checkbox checked={sync} disabled={saving} onChange={setSync}>{label}</Checkbox>
      {listed && !deleting && typedEmail !== previousEmail &&
        <div><Typography.Text type="secondary">{shared ? '其他联络人也使用旧邮箱，将保留' : '旧邮箱'}：{selected?.email}</Typography.Text></div>}
    </div>
  }

  const removeContact = async () => {
    if (!deleting || saving) return
    setSaving(true)
    try {
      const syncVendorEmail = Boolean(canSync && sync)
      await api.deleteContact(deleting.id, deleting.email ?? '', syncVendorEmail)
      setDeleting(null)
      await load()
      onChanged(syncVendorEmail)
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
      const sortNo = editingContact ? editingContact.sortNo : rows.reduce((max, row) => Math.max(max, row.sortNo), 0) + 10
      const syncVendorEmail = Boolean(canSync && sync)
      const body = {
        name: values.name.trim(), email, sortNo, syncVendorEmail,
        replaceVendorEmail: syncVendorEmail && replacing,
        ...(editingContact && { expectedEmail: editingContact.email ?? '' }),
      }
      if (editingContact) await api.updateContact(editingContact.id, body)
      else await api.createContact(companyId, body)
      setAdding(false)
      form.resetFields()
      await load()
      onChanged(syncVendorEmail)
      Message.success(editingContact ? '联络人已更新' : '联络人已添加')
    } catch {
      // The request layer displays errors; keep the form open for correction.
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
          onClick={() => { setSync(false); setEditingContact(null); form.resetFields(); setAdding(true) }}>新增联络人</Button>
      </Tooltip>
    </div>
  )
  const notices = (
    <>
        {failed && <Alert type="error" style={{ marginBottom: 12 }} content="联络人列表加载失败，请重试。" action={<Button size="small" loading={loading} onClick={() => void load()}>重试</Button>} />}
        {!loading && !failed && rows.length > 0 && rows.every((item) => item.status !== 'ACTIVE') && (
          <Alert type="warning" style={{ marginBottom: 12 }} content="该厂商所有联络人均已停用，传递单发布后将不会收到邮件通知。" />
        )}
    </>
  )
  const columns = [
            { key: 'contactName', title: '姓名', width: 140, ellipsis: true, render: (_: unknown, row: CompanyContact) => <EllipsisText value={row.name} /> },
            { key: 'contactEmail', title: '邮箱', width: 220, ellipsis: true, render: (_: unknown, row: CompanyContact) => <EllipsisText value={row.email} /> },
            { key: 'contactStatus', title: '状态', width: 68, align: 'center' as const, render: (_: unknown, row: CompanyContact) => <StatusTag status={row.status} size="small" /> },
            { key: 'contactActions', title: '操作', width: 176, render: (_: unknown, row: CompanyContact) => <Space size={4}>
              <Button size="mini" type="text" onClick={() => { setSync(false); setEditingContact(row); form.resetFields(); form.setFieldsValue(row); setAdding(true) }}>编辑</Button>
              {row.status === 'ACTIVE' ? (
                <DangerPopconfirm title="确认停用该联络人？" onOk={async () => { await api.setContactStatus(row.id, 'DISABLED'); Message.success('联络人已停用'); await load(); onChanged() }}>
                  <Button size="mini" type="text" status="danger">停用</Button>
                </DangerPopconfirm>
              ) : (
                <Popconfirm title="确认启用该联络人？" onOk={async () => { await api.setContactStatus(row.id, 'ACTIVE'); Message.success('联络人已启用'); await load(); onChanged() }}>
                  <Button size="mini" type="text" status="success">启用</Button>
                </Popconfirm>
              )}
              <Button size="mini" type="text" status="danger" aria-label={`删除联络人 ${row.name}`} onClick={() => { setSync(false); setDeleting(row) }}>删除</Button>
            </Space> },
  ]
  const modal = (
      <>
        <Modal title="删除联络人" visible={!!deleting} confirmLoading={saving} okText="删除" okButtonProps={{ status: 'danger' }}
          closable={!saving} maskClosable={!saving} escToExit={!saving} cancelButtonProps={{ disabled: saving }}
          onCancel={() => { if (!saving) setDeleting(null) }} onOk={() => void removeContact()} unmountOnExit>
          <p style={{ overflowWrap: 'anywhere' }}>确认删除联络人「{deleting?.name}」{deleting?.email ? '（' + deleting.email + '）' : ''}？</p>
          {deleting && syncControl()}
        </Modal>
        <Modal className="form-dialog" title={editingContact ? '编辑联络人' : '新增联络人'} visible={adding} confirmLoading={saving}
          closable={!saving} maskClosable={!saving} escToExit={!saving} cancelButtonProps={{ disabled: saving }}
          onCancel={() => { if (!saving) confirmDiscard(() => setAdding(false)) }} onOk={() => void createContact()} unmountOnExit>
          <Form form={form} layout="vertical" onValuesChange={changed => { if ('email' in changed) setSync(false) }} onSubmit={() => void createContact()}>
            <Form.Item field="name" label="姓名" rules={[{ required: true, message: '请输入姓名' }, { maxLength: 64, message: '姓名最多 64 个字符' }]}><Input autoFocus /></Form.Item>
            <Form.Item field="email" label="邮箱" rules={[{ required: true, message: '请输入邮箱' }, { type: 'email', message: '邮箱格式不正确' }]}><Input /></Form.Item>
            {adding && syncControl()}
            <EnterSubmit />
          </Form>
        </Modal>
      </>
  )

  return { rows, loading, title, notices, modal, columns }
}
