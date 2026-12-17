import { useCallback, useEffect, useRef, useState } from 'react'
import { Button, Checkbox, Empty, Form, Input, Message, Modal, Space, Switch, Tag, Typography } from '@arco-design/web-react'
import type { TableColumnProps } from '@arco-design/web-react'
import { IconPlus } from '@arco-design/web-react/icon'
import http from '../../api/client'
import type { OutsourceTypeCreate, OutsourceTypeUpsert } from '../../api/generated/api-types'
import type { ApiResponses } from '../../api/types'
import { actionSlots } from '../../components/ActionSlots'
import EnterSubmit from '../../components/EnterSubmit'
import LoadError from '../../components/LoadError'
import ResizableTable from '../../components/ResizableTable'
import StatusTag from '../../components/StatusTag'
import useOutsourceSaving from '../useOutsourceSaving'
import { useDiscardGuard } from '../../hooks/useDiscardGuard'

type Vendor = ApiResponses['GET /outsource/settings/vendors'][number]
type OutsourceType = ApiResponses['GET /outsource/settings/types'][number]

interface TypeForm {
  code: string
  name: string
  vendorIds?: number[]
  enabled: boolean
  vendorSpecVisible: boolean
}

const ACTIVE = 'ACTIVE'
const DISABLED = 'DISABLED'
const typeLabel = (type: OutsourceType) => `${type.code}【${type.name}】`

// 负责人在「账号管理 → 编辑用户」里设定，这里只读展示；没人负责表示有权限的人都能做。
const ownersText = (owners: OutsourceType['importOwners']) => owners.length
  ? owners.map((owner) => owner.status === DISABLED ? `${owner.realName}（已停用）` : owner.realName).join('、')
  : <Typography.Text type="secondary">不限</Typography.Text>

export default function OutsourceTypesTab({ onAddVendors }: { onAddVendors?: () => void }) {
  const [types, setTypes] = useState<OutsourceType[]>([])
  const [vendors, setVendors] = useState<Vendor[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(false)
  const sequence = useRef(0)
  const cancelConfirmation = useRef<(() => void) | null>(null)
  const [editing, setEditing] = useState<OutsourceType | null>(null)
  const [open, setOpen] = useState(false)
  const [form] = Form.useForm<TypeForm>()
  const confirmDiscard = useDiscardGuard(form)
  const selectedVendorIds = Form.useWatch('vendorIds', form)
  const { saving, run } = useOutsourceSaving()

  const load = useCallback(async () => {
    const seq = ++sequence.current
    setLoading(true)
    setError(false)
    try {
      const [vendorResponse, typeResponse] = await Promise.all([
        http.get<ApiResponses['GET /outsource/settings/vendors']>('/outsource/settings/vendors'),
        http.get<ApiResponses['GET /outsource/settings/types']>('/outsource/settings/types'),
      ])
      if (seq === sequence.current) {
        setVendors(vendorResponse.data)
        setTypes(typeResponse.data)
      }
    } catch {
      if (seq === sequence.current) setError(true)
    } finally {
      if (seq === sequence.current) setLoading(false)
    }
  }, [])

  useEffect(() => {
    let active = true
    void Promise.resolve().then(() => { if (active) void load() })
    return () => {
      active = false
      sequence.current += 1
      cancelConfirmation.current?.()
    }
  }, [load])

  const startEdit = (type?: OutsourceType) => {
    setEditing(type ?? null)
    form.resetFields()
    form.setFieldsValue({
      code: type?.code ?? '',
      name: type?.name ?? '',
      vendorIds: type?.vendorIds ?? [],
      enabled: !type || type.status === ACTIVE,
      vendorSpecVisible: type?.vendorSpecVisible ?? true,
    })
    setOpen(true)
  }

  const save = () => run(async () => {
    const seq = sequence.current
    const values = await form.validate().catch(() => null)
    if (!values || seq !== sequence.current) return
    const body = {
      code: values.code.trim(),
      name: values.name.trim(),
      // 顺序按创建先后排：新类型排在最后，编辑时保持原位置。
      sortNo: editing ? editing.sortNo : Math.min(9999, Math.max(0, ...types.map((row) => row.sortNo)) + 10),
    }
    if (editing) {
      const status = values.enabled ? ACTIVE : DISABLED
      const statusChanged = editing.status !== status
      const vendorIds = values.vendorIds ?? editing.vendorIds
      const vendorsChanged = vendorIds.length !== editing.vendorIds.length || vendorIds.some((id) => !editing.vendorIds.includes(id))
      if (statusChanged && status === DISABLED) {
        const confirmed = await new Promise<boolean>((resolve) => {
          const confirmation = Modal.confirm({
            title: `确认停用外发类型“${typeLabel(editing)}”？`,
            okText: '停用', cancelText: '取消', okButtonProps: { status: 'danger' },
            onOk: () => resolve(true), onCancel: () => resolve(false),
          })
          cancelConfirmation.current = () => { confirmation.close(); resolve(false) }
        })
        cancelConfirmation.current = null
        if (!confirmed || seq !== sequence.current) return
      }
      await http.put<ApiResponses['PUT /outsource/settings/types/{id}']>(`/outsource/settings/types/${editing.id}`, {
        ...body,
        vendorIds: vendorsChanged ? vendorIds : null,
        status: statusChanged ? status : null,
        vendorSpecVisible: values.vendorSpecVisible !== editing.vendorSpecVisible ? values.vendorSpecVisible : null,
      } satisfies OutsourceTypeUpsert)
    } else {
      await http.post<ApiResponses['POST /outsource/settings/types']>('/outsource/settings/types', {
        ...body,
        vendorIds: values.vendorIds ?? [],
        vendorSpecVisible: values.vendorSpecVisible,
      } satisfies OutsourceTypeCreate)
    }
    if (seq !== sequence.current) return
    Message.success('外发类型已保存')
    setOpen(false)
    await load()
  })

  // 某个动作已有别的类型指定了负责人，启用的类型却没指定时用黄色标出：它仍对所有有功能权限的人开放。
  const ownersCell = (type: OutsourceType, key: 'importOwners' | 'sendOwners') => (
    !type[key].length && type.status === ACTIVE && types.some((row) => row[key].length > 0)
      ? <Tag color="gold" title="这个类型没有指定负责人，所有有对应功能权限的人都能操作">未指定负责人</Tag>
      : ownersText(type[key])
  )
  const vendorName = new Map(vendors.map((vendor) => [vendor.id, vendor.name]))
  const vendorOptions = vendors.filter((vendor) => vendor.status === ACTIVE || editing?.vendorIds.includes(vendor.id))
    .map((vendor) => ({ label: vendor.status === ACTIVE ? vendor.name : `${vendor.name}（已停用）`, value: vendor.id }))
  const columns: TableColumnProps<OutsourceType>[] = [
    { title: '外发类型', width: 260, align: 'left', ellipsis: true, render: (_, type) => typeLabel(type) },
    {
      title: '可用厂商', width: 360, align: 'left', render: (_, type) => type.vendorIds.length
        ? <Space wrap size={4}>{type.vendorIds.map((id) => <Tag key={id}>{vendorName.get(id) ?? id}</Tag>)}</Space>
        : <Typography.Text type="secondary">未设置，任何厂商都无法匹配</Typography.Text>,
    },
    { title: '导入人员', width: 180, align: 'left', ellipsis: true, render: (_, type) => ownersCell(type, 'importOwners') },
    { title: '发送人员', width: 180, align: 'left', ellipsis: true, render: (_, type) => ownersCell(type, 'sendOwners') },
    {
      title: '厂商看规范书', width: 120, align: 'center', render: (_, type) => type.vendorSpecVisible
        ? <Tag color="green">可看</Tag>
        : <Tag color="gray" title="厂商门户不显示这个类型工令的功能规范书">不可看</Tag>,
    },
    { title: '状态', width: 90, align: 'center', render: (_, type) => <StatusTag status={type.status} /> },
    {
      title: '操作', width: 100, align: 'center', render: (_, type) => actionSlots([
        <Button key="edit" type="text" size="mini" disabled={loading} onClick={() => startEdit(type)}>编辑</Button>,
      ], 'single'),
    },
  ]

  if (error) return <LoadError message="外发类型加载失败" onRetry={load} />
  return <>
    <div className="page-toolbar responsive-toolbar outsource-settings-toolbar">
      <span />
      <Button type="primary" icon={<IconPlus />} disabled={loading} onClick={() => startEdit()}>新增外发类型</Button>
    </div>
    <ResizableTable<OutsourceType> tableId="outsource-types" className="page-table" rowKey="id" loading={loading} data={types} pagination={false}
      noDataElement={loading ? <span /> : <Empty description="暂无外发类型" />} scroll={{ x: 1290, y: 'var(--page-table-scroll-y)' }}
      columns={columns} />
    <Modal className="form-dialog" title={editing ? '编辑外发类型' : '新增外发类型'} visible={open} onOk={save}
      onCancel={() => { if (!saving) confirmDiscard(() => setOpen(false)) }} confirmLoading={saving} closable={!saving} maskClosable={!saving} escToExit={!saving}
      cancelButtonProps={{ disabled: saving }} okText={editing ? '保存' : '创建'} cancelText="取消" unmountOnExit>
      <Form form={form} layout="vertical" disabled={saving} onSubmit={() => void save()}>
        <Form.Item field="code" label="类型代码" extra="与 IPMS 中的外发类型一致，例如 OEMA"
          rules={[{ required: true, message: '请输入类型代码' }, { match: /^[A-Za-z0-9_-]{1,32}$/, message: '1–32 位字母、数字、连字符或下划线' }]}>
          <Input autoFocus maxLength={32} />
        </Form.Item>
        <Form.Item field="name" label="中文名称" rules={[{
          validator: (value: string | undefined, callback: (error?: string) => void) => {
            const length = Array.from(value?.trim() ?? '').length
            callback(length === 0 || length > 64 ? '中文名称需为 1–64 个字符' : undefined)
          },
        }]}><Input maxLength={64} /></Form.Item>
        {vendorOptions.length > 0
          ? <Form.Item field="vendorIds" label="可用厂商"
            extra={(selectedVendorIds ?? []).length === 0 ? '未选择厂商时，任何厂商都无法匹配这个类型' : undefined}>
            <Checkbox.Group direction="vertical" options={vendorOptions} />
          </Form.Item>
          : <Form.Item label="可用厂商"><Empty description={<Space direction="vertical" align="center">
            <span>请先新增外协厂商</span>
            {onAddVendors && <Button size="small" onClick={() => { setOpen(false); onAddVendors() }}>去添加厂商</Button>}
          </Space>} /></Form.Item>}
        <Form.Item field="vendorSpecVisible" label="厂商看功能规范书" triggerPropName="checked"
          extra="关闭后，厂商门户不显示这个类型工令的功能规范书，也打不开；厂商所属的类型都关闭时，整列不显示。内部人员能否查看由「预览功能规范书」权限决定，功能规范书仍照常从 IPMS 抓取。">
          <Switch aria-label="厂商看功能规范书" checkedText="可看" uncheckedText="不可看" />
        </Form.Item>
        {editing && <Form.Item field="enabled" label="状态" triggerPropName="checked">
          <Switch aria-label="状态" checkedText="启用" uncheckedText="停用" />
        </Form.Item>}
        <EnterSubmit />
      </Form>
    </Modal>
  </>
}
