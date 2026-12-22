import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Button, Empty, Form, Input, Message, Modal, Radio, Select, Space, Switch, Tag, Tooltip } from '@arco-design/web-react'
import type { TableColumnProps } from '@arco-design/web-react'
import { IconArrowDown, IconArrowUp } from '@arco-design/web-react/icon'
import http from '../../api/client'
import type { ApiResponses } from '../../api/types'
import { actionSlots } from '../../components/ActionSlots'
import DangerPopconfirm from '../../components/DangerPopconfirm'
import EnterSubmit from '../../components/EnterSubmit'
import LoadError from '../../components/LoadError'
import ResizableTable from '../../components/ResizableTable'
import StatusTag from '../../components/StatusTag'
import { useAuth } from '../../store/auth'
import { OUTSOURCE_PERMISSIONS } from '../outsourceNavigation'

type Settings = ApiResponses['GET /outsource/settings/fields']
type Field = Settings['fields'][number]

const FIELD_TYPE_LABEL: Record<string, string> = {
  TEXT: '文字', BOOLEAN: '是/否', DATE: '日期', NUMBER: '数字', SELECT: '下拉选项',
}
const SCOPE_OPTIONS = [
  { label: '有填写栏位权限的人员', value: 'ALL' },
  { label: '指定角色', value: 'ROLES' },
  { label: '指定人员', value: 'USERS' },
  { label: '内部不填写', value: 'NONE' },
]
const NO_FILL = '（无填写权限）'

/**
 * Who fills each column of the outsourcing list in and what vendors see (外协清单契约 → 栏位设定). Columns are not added
 * here: a new column arrives with a release.
 */
export default function OutsourceFieldsTab() {
  const canAccess = useAuth(state => state.hasPerm(OUTSOURCE_PERMISSIONS.fieldAccess))
  const [data, setData] = useState<Settings | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(false)
  const [saving, setSaving] = useState(false)
  const [editing, setEditing] = useState<Field | null>(null)
  const lock = useRef(false)

  const load = useCallback(async () => {
    setLoading(true); setError(false)
    try {
      setData((await http.get<ApiResponses['GET /outsource/settings/fields']>('/outsource/settings/fields')).data)
    } catch { setError(true) } finally { setLoading(false) }
  }, [])

  useEffect(() => {
    let active = true
    void Promise.resolve().then(() => { if (active) void load() })
    return () => { active = false }
  }, [load])

  /** One write at a time; the server's answer is the new settings list. */
  const run = async (action: () => Promise<Settings>) => {
    if (lock.current) return false
    lock.current = true; setSaving(true)
    try { setData(await action()); return true } catch { return false } finally { lock.current = false; setSaving(false) }
  }
  const update = (field: Field, body: Record<string, unknown>) =>
    run(async () => (await http.put<ApiResponses['PUT /outsource/settings/fields/{id}']>(`/outsource/settings/fields/${field.id}`, body)).data)
  const toggleStatus = async (field: Field) => {
    const disabling = field.status === 'ACTIVE'
    const done = await run(async () => (await http.put<ApiResponses['PUT /outsource/settings/fields/{id}/status']>(
      `/outsource/settings/fields/${field.id}/status`, { status: disabling ? 'DISABLED' : 'ACTIVE' })).data)
    if (done) Message.success(`已${disabling ? '停用' : '启用'}栏位“${field.label}”`)
    return done
  }
  const move = (field: Field, offset: number) => {
    const movable = (data?.fields ?? []).filter((item) => !item.pinned)
    const index = movable.findIndex((item) => item.id === field.id)
    const target = index + offset
    if (index < 0 || target < 0 || target >= movable.length) return
    const ids = movable.map((item) => item.id)
    ;[ids[index], ids[target]] = [ids[target], ids[index]]
    void run(async () => (await http.put<ApiResponses['PUT /outsource/settings/fields/order']>('/outsource/settings/fields/order', { fieldIds: ids })).data)
  }

  const roleName = new Map((data?.roles ?? []).map((role) => [role.id, role.name]))
  const userName = new Map((data?.users ?? []).map((user) => [user.id, user.realName]))
  const movable = (data?.fields ?? []).filter((item) => !item.pinned)
  const columns: TableColumnProps<Field>[] = [
    {
      title: '栏位', width: 200, align: 'left', ellipsis: true,
      render: (_, field) => <Space size={4}>
        <span>{field.label}</span>
        {field.pinned && <Tag size="small">固定在左</Tag>}
      </Space>,
    },
    {
      title: '类型', width: 200, align: 'left', ellipsis: true,
      render: (_, field) => field.dataType === 'SELECT' && field.options.length
        ? `${FIELD_TYPE_LABEL.SELECT}：${field.options.join('、')}` : FIELD_TYPE_LABEL[field.dataType] ?? field.dataType,
    },
    {
      title: '厂商可见', width: 100, align: 'center',
      render: (_, field) => <Switch size="small" aria-label={`${field.label} 厂商可见`} checked={field.vendorVisible}
        disabled={!canAccess || saving || field.vendorVisibleLocked} onChange={(value) => Modal.confirm({
          title: `${value ? '向厂商显示' : '向厂商隐藏'}“${field.label}”？`,
          content: value ? '所有相关厂商都能查看此栏位的已有数据。' : '同时关闭此栏位的变更通知。没有其他待通知差异的记录将转为已发送，不会发邮件。',
          onOk: async () => { await update(field, { vendorVisible: value }) },
        })} />,
    },
    {
      title: <Tooltip content="已发送的工令，该栏位变更后标记为“有变更待通知”；未开启的栏位变更只记录履历，不提示通知。外发厂商栏位关闭后，换厂商不会提示通知，也不会自动撤回旧厂商。">
        <span>变更时通知</span></Tooltip>,
      width: 110, align: 'center',
      render: (_, field) => <Switch size="small" aria-label={`${field.label} 变更时通知`} checked={field.notifyOnChange ?? false}
        disabled={!canAccess || saving || !field.notifyOnChangeAllowed} onChange={(value) => Modal.confirm({
          title: `${value ? '开启' : '关闭'}“${field.label}”变更通知？`,
          content: value ? '已发送的工令以后变更此栏位将标记为待通知。' : '没有其他待通知差异的记录将转为已发送，不会发邮件。',
          onOk: async () => { await update(field, { notifyOnChange: value }) },
        })} />,
    },
    {
      title: '内部填写', width: 260, align: 'left', ellipsis: true,
      render: (_, field) => !field.editorScopeAllowed ? <span className="outsource-muted">-</span>
        : field.editorScope === 'ROLES' ? `指定角色：${field.editorRoleIds.map((id) => roleName.get(id) ?? id).join('、')}`
          : field.editorScope === 'USERS' ? `指定人员：${(field.editorUserIds ?? []).map((id) => userName.get(id) ?? id).join('、')}`
          : SCOPE_OPTIONS.find((option) => option.value === field.editorScope)?.label,
    },
    { title: '状态', width: 80, align: 'center', render: (_, field) => <StatusTag status={field.status} /> },
    {
      title: '操作', width: 240, align: 'center',
      render: (_, field) => {
        const index = movable.findIndex((item) => item.id === field.id)
        return actionSlots([
          <Tooltip key="up" content="上移"><Button type="text" size="mini" icon={<IconArrowUp />} aria-label={`${field.label} 上移`}
            disabled={saving || field.pinned || index <= 0} onClick={() => move(field, -1)} /></Tooltip>,
          <Tooltip key="down" content="下移"><Button type="text" size="mini" icon={<IconArrowDown />} aria-label={`${field.label} 下移`}
            disabled={saving || field.pinned || index < 0 || index >= movable.length - 1} onClick={() => move(field, 1)} /></Tooltip>,
          <Button key="edit" type="text" size="mini" disabled={saving || (field.builtIn && (!field.editorScopeAllowed || !canAccess))}
            onClick={() => setEditing(field)}>编辑</Button>,
          field.status === 'ACTIVE'
            ? <DangerPopconfirm key="status" title={`确认停用栏位“${field.label}”？${field.notifyOnChange ? '没有其他待通知差异的记录将转为已发送。' : ''}`} disabled={!canAccess || saving || field.builtIn}
              onOk={async () => { await toggleStatus(field) }}>
              <Button type="text" size="mini" status="danger" disabled={!canAccess || saving || field.builtIn}>停用</Button>
            </DangerPopconfirm>
            : <Button key="status" type="text" size="mini" status="success" disabled={!canAccess || saving || field.builtIn}
              onClick={() => void toggleStatus(field)}>启用</Button>,
        ], 'outsource-field')
      },
    },
  ]

  if (error) return <LoadError message="栏位设定加载失败" onRetry={load} />
  return <>
    <ResizableTable<Field> tableId="outsource-fields" className="page-table" rowKey="id" loading={loading} data={data?.fields ?? []}
      pagination={false} noDataElement={loading ? <span /> : <Empty description="暂无栏位" />}
      scroll={{ x: 1190, y: 'var(--page-table-scroll-y)' }} columns={columns} />
    <FieldDialog field={editing} canAccess={canAccess} roles={data?.roles ?? []} users={data?.users ?? []}
      onClose={() => setEditing(null)}
      onSave={async (field, body) => {
        if (await update(field, body)) { Message.success('栏位已保存'); setEditing(null) }
      }} saving={saving} />
  </>
}

function FieldDialog({ field, roles, users, saving, onClose, onSave, canAccess }: {
  canAccess: boolean
  field: Field | null; roles: Settings['roles']; users: NonNullable<Settings['users']>; saving: boolean
  onClose: () => void; onSave: (field: Field, body: Record<string, unknown>) => Promise<void>
}) {
  const [form] = Form.useForm()
  const dataType = Form.useWatch('dataType', form) as string | undefined
  const scope = Form.useWatch('editorScope', form) as string | undefined
  const roleIds = Form.useWatch('editorRoleIds', form) as number[] | undefined
  const userIds = Form.useWatch('editorUserIds', form) as number[] | undefined
  const unable = scope === 'ROLES' ? roles.filter((role) => !role.canFill && roleIds?.includes(role.id)).map((role) => role.name)
    : scope === 'USERS' ? users.filter((user) => !user.canFill && userIds?.includes(user.id)).map((user) => user.realName) : []
  const custom = field !== null && !field.builtIn
  const scopeAllowed = canAccess && field?.editorScopeAllowed === true
  useEffect(() => {
    if (!field) return
    form.resetFields()
    form.setFieldsValue({
      label: field.label, dataType: field.dataType, options: field.options, editorScope: field.editorScope,
      editorRoleIds: field.editorRoleIds, editorUserIds: field.editorUserIds ?? [],
    })
  }, [field, form])
  const save = async () => {
    if (!field) return
    const values = await form.validate().catch(() => null)
    if (!values) return
    const body: Record<string, unknown> = {}
    if (custom) {
      body.label = values.label.trim()
      body.dataType = values.dataType
      body.options = values.dataType === 'SELECT' ? values.options : []
    }
    if (scopeAllowed) {
      body.editorScope = values.editorScope
      body.editorRoleIds = values.editorScope === 'ROLES' ? values.editorRoleIds : []
      body.editorUserIds = values.editorScope === 'USERS' ? values.editorUserIds : []
    }
    await onSave(field, body)
  }
  return <Modal className="form-dialog" title={`编辑栏位 ${field?.label ?? ''}`} visible={field !== null} onOk={() => void save()}
    onCancel={() => { if (!saving) onClose() }} confirmLoading={saving} closable={!saving} maskClosable={!saving} escToExit={!saving}
    cancelButtonProps={{ disabled: saving }} okText="保存" cancelText="取消" unmountOnExit>
    <Form form={form} layout="vertical" disabled={saving} onSubmit={() => void save()}>
      {custom && <>
        <Form.Item field="label" label="栏位名称" rules={[{ required: true, message: '请填写栏位名称' }, { maxLength: 32, message: '最多 32 个字符' }]}>
          <Input autoFocus maxLength={32} />
        </Form.Item>
        <Form.Item field="dataType" label="类型" rules={[{ required: true, message: '请选择类型' }]}
          extra={field?.inUse ? '已有填写内容，不能更改类型' : undefined}>
          <Select disabled={field?.inUse} options={Object.entries(FIELD_TYPE_LABEL).map(([value, label]) => ({ label, value }))} />
        </Form.Item>
        {dataType === 'SELECT' && <Form.Item field="options" label="选项" rules={[{ required: true, type: 'array', minLength: 1, message: '请至少填写一个选项' }]}>
          <Select mode="multiple" allowCreate placeholder="输入后回车添加" />
        </Form.Item>}
      </>}
      {scopeAllowed && <>
        <Form.Item field="editorScope" label="内部填写" extra="指定角色或人员仍须有填写栏位权限，保存后新范围立即生效。">
          <Radio.Group direction="vertical" options={SCOPE_OPTIONS} />
        </Form.Item>
        {scope === 'ROLES' && <Form.Item field="editorRoleIds" label="可填写的角色"
          rules={[{ required: true, type: 'array', minLength: 1, message: '请至少选择一个角色' }]}>
          <Select aria-label="可填写的角色" mode="multiple" showSearch options={roles.map((role) => ({ label: role.name + (role.canFill ? '' : NO_FILL), value: role.id }))} />
        </Form.Item>}
        {scope === 'USERS' && <Form.Item field="editorUserIds" label="可填写的人员"
          rules={[{ required: true, type: 'array', minLength: 1, message: '请至少选择一位人员' }]}>
          <Select aria-label="可填写的人员" mode="multiple" showSearch
            filterOption={(input, option) => String((option as { props?: { children?: unknown } })?.props?.children ?? '').toLowerCase().includes(input.trim().toLowerCase())}>
            {users.map((user) => <Select.Option key={user.id} value={user.id}>{`${user.realName}（${user.employeeNo}）${user.canFill ? '' : NO_FILL}`}</Select.Option>)}
          </Select>
        </Form.Item>}
        {unable.length > 0 && <Alert type="warning" content={`${unable.join('、')}没有「查看外发工令」或「填写栏位」权限，保存后仍不能填写此栏位。`} />}
      </>}
      <EnterSubmit />
    </Form>
  </Modal>
}
