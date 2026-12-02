import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Button, Empty, Form, Input, Message, Modal, Space, Tooltip, Typography } from '@arco-design/web-react'
import { IconPlus } from '@arco-design/web-react/icon'
import ResizableTable from '../../../../components/ResizableTable'
import EnterSubmit from '../../../../components/EnterSubmit'
import PasswordInput from '../../../../components/PasswordInput'
import StatusTag from '../../../../components/StatusTag'
import DangerPopconfirm from '../../../../components/DangerPopconfirm'
import { fmtTime } from '../../../../api/types'
import { ACCOUNT_NAME_MESSAGE, ACCOUNT_NAME_PATTERN, ACCOUNT_NAME_PLACEHOLDER } from '../../../../utils/accountName'
import { PASSWORD_MAX_CHARS, PASSWORD_MIN_CHARS, passwordRule, validatePassword } from '../../../../utils/password'
import { oemRequestError } from '../../../api/requestError'
import type { Company, VendorAccount } from '../../../api/types'
import { useCan, useOem } from '../../../OemContext'
import { useDiscardGuard } from '../../../../hooks/useDiscardGuard'
import { useLatestRequest, useLoadEffect } from '../../../useLoadEffect'
import { EllipsisText } from './shared'

interface AccountsPanelProps {
  company: Company
  refreshVersion: number
  onAccountCreated: (company: Company) => Promise<void>
  onAccountStatusToggled: (company: Company, account: VendorAccount, nextStatus: 'ACTIVE' | 'DISABLED') => void
  onAccountDeleted: (company: Company, account: VendorAccount) => Promise<void>
}

export default function AccountsPanel({ company, refreshVersion, onAccountCreated, onAccountStatusToggled, onAccountDeleted }: AccountsPanelProps) {
  const { api } = useOem()
  const can = useCan()
  const [rows, setRows] = useState<VendorAccount[]>([])
  const [loadError, setLoadError] = useState('')
  const [accountsLoading, setAccountsLoading] = useState(true)
  const [adding, setAdding] = useState(false)
  const [saving, setSaving] = useState(false)
  const [actionError, setActionError] = useState('')
  const beginAccountRequest = useLatestRequest()
  const deletingIdsRef = useRef(new Set<number>())
  const [deletingIds, setDeletingIds] = useState<ReadonlySet<number>>(new Set())
  const saveInFlight = useRef(false)
  const [form] = Form.useForm()
  const confirmDiscard = useDiscardGuard(form)
  const confirmation = useRef<ReturnType<typeof Modal.confirm> | null>(null)
  const companyId = company.id
  // Arco's static dialogs live outside the panel. Close them when switching vendors or losing permission.
  useEffect(() => () => confirmation.current?.close(), [])

  const load = useCallback(async () => {
    const isLatest = beginAccountRequest()
    setAccountsLoading(true)
    try {
      const nextRows = await api.accounts(companyId)
      if (!isLatest()) return
      setRows(nextRows)
      setLoadError('')
    } catch (error) {
      if (isLatest()) setLoadError(oemRequestError(error, '账号列表加载失败，请重试'))
    } finally {
      if (isLatest()) setAccountsLoading(false)
    }
  }, [api, companyId, beginAccountRequest])
  useLoadEffect(load)

  const appliedRefreshRef = useRef(refreshVersion)
  useEffect(() => {
    if (appliedRefreshRef.current === refreshVersion) return
    appliedRefreshRef.current = refreshVersion
    void load()
  }, [refreshVersion, load])

  const save = async () => {
    if (saveInFlight.current) return
    saveInFlight.current = true
    try {
      const values = await form.validate().catch(() => null)
      if (!values) return
      setSaving(true)
      await api.createAccount(companyId, values)
      Message.success('账号已创建（首次登录需改密）')
      setAdding(false)
      await Promise.allSettled([load(), onAccountCreated(company)])
    } finally {
      saveInFlight.current = false
      setSaving(false)
    }
  }

  const reset = (account: VendorAccount) => {
    let password = ''
    let again = ''
    confirmation.current = Modal.confirm({
      title: `重置账号 ${account.employeeNo} 的密码`,
      content: <Space direction="vertical" style={{ width: '100%' }}>
        <PasswordInput autoFocus autoComplete="new-password" aria-label="新的初始密码" placeholder={`新的初始密码（${PASSWORD_MIN_CHARS}-${PASSWORD_MAX_CHARS} 个字符）`}
          onChange={(value) => { password = value }} />
        <PasswordInput autoComplete="new-password" aria-label="再次输入新的初始密码" placeholder="再输入一次，避免输错"
          onChange={(value) => { again = value }} />
      </Space>,
      onOk: async () => {
        const invalid = password ? validatePassword(password) : '请输入新的初始密码'
        if (!invalid && password !== again) {
          Message.warning('两次输入的密码不一致')
          throw new Error('mismatch')
        }
        if (invalid) {
          Message.warning(invalid)
          // Keep the dialog open so the administrator can correct the password.
          throw new Error(invalid)
        }
        // A failure is reported by the HTTP layer; the rejection keeps the dialog open for a retry.
        await api.resetAccountPassword(account.id, password)
        Message.success('已重置，账号下次登录须修改密码，现有登录已失效')
      },
    })
  }

  // The server refuses e.g. disabling a vendor's last active account; keep its reason visible.
  const toggleAccountStatus = async (account: VendorAccount) => {
    const disabling = account.status === 'ACTIVE'
    const nextStatus = disabling ? 'DISABLED' : 'ACTIVE'
    setActionError('')
    try {
      await api.setAccountStatus(account.id, nextStatus)
      Message.success(disabling ? '账号已停用' : '账号已启用')
    } catch (error) {
      setActionError(`${disabling ? '停用' : '启用'}失败：${oemRequestError(error, '操作失败，请稍后重试')}`)
      return
    }
    onAccountStatusToggled(company, account, nextStatus)
    await load()
  }

  const removeAccount = async (account: VendorAccount) => {
    if (deletingIdsRef.current.has(account.id)) return
    const pending = new Set(deletingIdsRef.current).add(account.id)
    deletingIdsRef.current = pending
    setDeletingIds(pending)
    setActionError('')
    try {
      await api.deleteAccount(account.id)
    } catch (error) {
      setActionError(`删除失败：${oemRequestError(error, '无法删除该账号，请稍后重试；如有业务历史请改为停用。')}`)
      return
    } finally {
      const remaining = new Set(deletingIdsRef.current)
      remaining.delete(account.id)
      deletingIdsRef.current = remaining
      setDeletingIds(remaining)
    }

    setRows((current) => current.filter((item) => item.id !== account.id))
    Message.success('账号已删除')
    const refreshed = await Promise.allSettled([load(), onAccountDeleted(company, account)])
    if (refreshed.some((result) => result.status === 'rejected')) {
      setActionError('账号已删除，但列表刷新失败；请点击重试刷新。')
    }
  }

  const confirmDeleteAccount = (account: VendorAccount) => {
    confirmation.current = Modal.confirm({
      title: `删除账号“${account.employeeNo}”`,
      content: `确认永久删除账号“${account.employeeNo}”？该账号创建的未发送记录也会一并删除。已有文件、上传或其他业务记录时，请停用账号。`,
      okText: '确认删除',
      cancelText: '取消',
      okButtonProps: { status: 'danger' },
      onOk: () => removeAccount(account),
    })
  }

  const accountColumns = [
    { key: 'employeeNo', title: '账号', dataIndex: 'employeeNo', width: 160, ellipsis: true, render: (value: string) => <EllipsisText value={value} /> },
    {
      key: 'status', title: '状态', width: 72, align: 'center' as const,
      render: (_: unknown, row: VendorAccount) => (
        <Space size={4}>
          <StatusTag status={row.status} size="small" />
        </Space>
      ),
    },
    { key: 'lastLoginAt', title: '最近登录', width: 168, render: (_: unknown, row: VendorAccount) => (row.lastLoginAt ? fmtTime(row.lastLoginAt) : '-') },
    {
      key: 'actions', title: '操作', width: 204, fixed: 'right' as const,
      render: (_: unknown, row: VendorAccount) => (can.manageAccounts ? (
        <Space size={4}>
          <Button size="mini" type="text" onClick={() => reset(row)}>重置密码</Button>
          {row.status === 'ACTIVE' ? (
            <DangerPopconfirm title="停用后该账号将立即退出登录，确定停用？" onOk={() => void toggleAccountStatus(row)}>
              <Button size="mini" type="text" status="danger">停用</Button>
            </DangerPopconfirm>
          ) : (
            <Button size="mini" type="text" status="success" onClick={() => void toggleAccountStatus(row)}>启用</Button>
          )}
          {can.deleteAccounts && (
            <Button
              size="mini"
              type="text"
              status="danger"
              loading={deletingIds.has(row.id)}
              disabled={deletingIds.has(row.id)}
              onClick={() => confirmDeleteAccount(row)}
            >
              删除
            </Button>
          )}
        </Space>
      ) : <span>只读</span>),
    },
  ]

  return (
    <section className="oem-subpanel oem-accounts-panel" aria-label="账号管理">
      <div className="oem-subpanel-head">
        <div className="oem-subpanel-title">
          <h3>账号管理</h3>
          <Typography.Text type="secondary">共 {rows.length} 个账号</Typography.Text>
        </div>
        <Tooltip content={!can.manageAccounts ? '没有账号管理权限' : '厂商已停用，请先启用'} disabled={can.manageAccounts && company.status === 'ACTIVE'}>
          <Button type="primary" size="small" icon={<IconPlus />}
            onClick={() => { form.resetFields(); setAdding(true) }}
            disabled={!can.manageAccounts || company.status !== 'ACTIVE'}>新增账号</Button>
        </Tooltip>
      </div>
      <div className="oem-subpanel-body">
        {loadError && (
          <Alert type="error" style={{ marginBottom: 12 }} content={loadError}
            action={<Button size="small" loading={accountsLoading} onClick={() => void load()}>重试</Button>} />
        )}
        {!accountsLoading && !loadError && rows.length > 0 && rows.every((item) => item.status !== 'ACTIVE') && (
          <Alert type="warning" style={{ marginBottom: 12 }} content="该厂商所有账号均已停用，暂时无法登录门户接收或回传文件。" />
        )}
        {actionError && <Typography.Text className="oem-delete-error" type="error" role="alert">{actionError}</Typography.Text>}
        <ResizableTable tableId="oem-company-accounts"
          className="account-table oem-account-table" size="small" loading={accountsLoading}
          rowKey="id"
          data={rows}
          pagination={false}
          scroll={{ x: 604 }}
          noDataElement={<Empty description="暂无账号" />}
          columns={accountColumns}
        />
        <Modal
          className="form-dialog"
          title="新增账号"
          visible={adding}
          confirmLoading={saving}
          closable={!saving}
          maskClosable={!saving}
          escToExit={!saving}
          cancelButtonProps={{ disabled: saving }}
          onCancel={() => { if (!saving) confirmDiscard(() => setAdding(false)) }}
          onOk={save}
          okText="创建账号"
          unmountOnExit
        >
          <Form onSubmit={() => void save()} form={form} layout="vertical">
            <Form.Item field="employeeNo" label="账号" extra="不区分大小写，所有 ODM/OEMA 厂商之间不可重名" rules={[{ required: true, message: '请输入账号' }, { match: ACCOUNT_NAME_PATTERN, message: ACCOUNT_NAME_MESSAGE }]}>
              <Input autoFocus placeholder={ACCOUNT_NAME_PLACEHOLDER} />
            </Form.Item>
            <Form.Item field="password" label="初始密码" extra="首次登录需改密" rules={[{ required: true, message: '请输入初始密码' }, passwordRule]}><PasswordInput placeholder="5-20 位" /></Form.Item>
            <EnterSubmit />
          </Form>
        </Modal>
      </div>
    </section>
  )
}
