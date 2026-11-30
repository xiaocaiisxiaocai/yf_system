import { useEffect, useState } from 'react'
import { Alert, Button, Checkbox, Empty, Input, Message, Modal, Radio, Select, Space } from '@arco-design/web-react'
import http from '../../../api/client'
import type { ApiResponses } from '../../../api/types'
import {
  busyModalProps,
  type ContactPerson, type ContactVendor, type OnChanged, type PersonRef, type RunAction, type UserOption,
} from './shared'

type SavingProps = { saving: boolean; runAction: RunAction; onClose: () => void; onChanged: OnChanged }

/** 点击表格里的电话，联动修改该人员的电话。 */
export function QuickPhoneDialog({ person, saving, runAction, onClose, onChanged }: SavingProps & { person: ContactPerson }) {
  const [phone, setPhone] = useState(person.phone)
  const [refs, setRefs] = useState<PersonRef[]>([])
  const [loadingRefs, setLoadingRefs] = useState(true)

  useEffect(() => {
    let active = true
    http.get<ApiResponses['GET /outsource/contacts/people/{id}/references']>(`/outsource/contacts/people/${person.id}/references`)
      .then((res) => { if (active) setRefs(res.data) })
      .catch(() => { /* 引用数量只是提示，查不到不影响修改 */ })
      .finally(() => { if (active) setLoadingRefs(false) })
    return () => { active = false }
  }, [person.id])

  const save = () => {
    if (!phone.trim()) { Message.warning('请填写联系电话'); return }
    return runAction(async () => {
      await http.put<ApiResponses['PUT /outsource/contacts/people/{id}']>(`/outsource/contacts/people/${person.id}`, {
        scopeType: person.scopeType,
        vendorId: person.vendorId,
        userId: person.userId,
        name: person.name,
        phone: phone.trim(),
        email: person.email,
        titleHint: person.titleHint,
      })
      onClose()
      Message.success(`已更新「${person.name}」电话并全局联动同步`)
      await onChanged(person.id)
    })
  }

  return (
    <Modal title="修改人员电话（全局联动同步）" visible onOk={() => void save()} {...busyModalProps(saving, onClose)}>
      <Space direction="vertical" style={{ width: '100%' }} size="medium">
        <Alert
          type="warning"
          content={loadingRefs
            ? '正在查询引用位置…'
            : `「${person.name}」当前被总表引用在 ${refs.length} 处格位，保存后全表实时同步更新。`}
        />
        <Input value={phone} placeholder="输入新联系电话" onChange={setPhone} />
      </Space>
    </Modal>
  )
}

type PersonForm = {
  scopeType: 'INTERNAL' | 'VENDOR'
  vendorId?: number
  userId?: number
  name: string
  phone: string
  email: string
  titleHint: string
}

/** 新建（person 为空）或编辑联系人。 */
export function PersonEditDialog({ person, vendors, saving, runAction, onClose, onChanged, onCreated }: SavingProps & {
  person: ContactPerson | null
  vendors: ContactVendor[]
  onCreated: (personId: number) => void
}) {
  const [form, setForm] = useState<PersonForm>(() => person ? {
    scopeType: person.scopeType === 'VENDOR' ? 'VENDOR' : 'INTERNAL',
    vendorId: person.vendorId ?? undefined,
    userId: person.userId ?? undefined,
    name: person.name,
    phone: person.phone,
    email: person.email ?? '',
    titleHint: person.titleHint ?? '',
  } : { scopeType: 'INTERNAL', name: '', phone: '', email: '', titleHint: '' })
  const [userOptions, setUserOptions] = useState<UserOption[]>([])

  useEffect(() => {
    let active = true
    http.get<ApiResponses['GET /outsource/contacts/user-options']>('/outsource/contacts/user-options')
      .then((res) => { if (active) setUserOptions(res.data) })
      .catch(() => { /* 内部账号只是可选项 */ })
    return () => { active = false }
  }, [])

  const save = () => {
    const email = form.email.trim()
    if (!form.name.trim()) { Message.warning('请填写姓名'); return }
    if (!form.phone.trim()) { Message.warning('请填写联系电话'); return }
    if (form.scopeType === 'VENDOR' && !form.vendorId) { Message.warning('请选择归属外包厂商'); return }
    if (email && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email)) { Message.warning('邮箱格式不正确'); return }
    return runAction(async () => {
      const payload = {
        scopeType: form.scopeType,
        vendorId: form.scopeType === 'VENDOR' ? form.vendorId : null,
        userId: form.scopeType === 'INTERNAL' ? (form.userId ?? null) : null,
        name: form.name.trim(),
        phone: form.phone.trim(),
        email: email || null,
        titleHint: form.titleHint.trim() || null,
      }
      let pulseId: number | undefined
      if (!person) {
        const res = await http.post<ApiResponses['POST /outsource/contacts/people']>('/outsource/contacts/people', payload)
        Message.success(`已新建「${res.data.name}」`)
        onCreated(res.data.id)
      } else {
        const res = await http.put<ApiResponses['PUT /outsource/contacts/people/{id}']>(`/outsource/contacts/people/${person.id}`, payload)
        Message.success(`已更新「${res.data.name}」`)
        pulseId = res.data.id
      }
      onClose()
      await onChanged(pulseId)
    })
  }

  const activeVendors = vendors.filter((v) => v.status === 'ACTIVE')
  return (
    <Modal title={person ? '编辑联系人' : '新建联系人'} visible onOk={() => void save()} {...busyModalProps(saving, onClose)}>
      <Space direction="vertical" style={{ width: '100%' }} size="medium">
        <div>
          <div style={{ marginBottom: 4 }}>人员归属</div>
          <Radio.Group
            value={form.scopeType}
            onChange={(v) => setForm({ ...form, scopeType: v as PersonForm['scopeType'], vendorId: undefined, userId: undefined })}
          >
            <Radio value="INTERNAL">我司内部人员</Radio>
            <Radio value="VENDOR">外包厂商人员（用于防泄密隔离）</Radio>
          </Radio.Group>
        </div>
        {form.scopeType === 'VENDOR' ? (
          <div>
            <div style={{ marginBottom: 4 }}>归属外包厂商 *</div>
            <Select placeholder="请选择外包厂商" value={form.vendorId} onChange={(v) => setForm({ ...form, vendorId: v as number })}>
              {activeVendors.map((v) => (
                <Select.Option key={v.id} value={v.id}>{v.name}</Select.Option>
              ))}
            </Select>
          </div>
        ) : (
          <div>
            <div style={{ marginBottom: 4 }}>关联系统内部账号（可选）</div>
            <Select
              allowClear
              showSearch
              placeholder="可留空，或选内部账号自动带出姓名"
              value={form.userId}
              onChange={(v) => {
                const uid = v as number | undefined
                const matched = userOptions.find((u) => u.id === uid)
                setForm({ ...form, userId: uid, name: form.name || matched?.realName || '', email: form.email || matched?.email || '' })
              }}
            >
              {userOptions.map((u) => (
                <Select.Option key={u.id} value={u.id}>{`${u.realName} (${u.employeeNo})`}</Select.Option>
              ))}
            </Select>
          </div>
        )}
        <div>
          <div style={{ marginBottom: 4 }}>姓名 *</div>
          <Input value={form.name} onChange={(v) => setForm({ ...form, name: v })} />
        </div>
        <div>
          <div style={{ marginBottom: 4 }}>联系电话 *</div>
          <Input value={form.phone} onChange={(v) => setForm({ ...form, phone: v })} />
        </div>
        <div>
          <div style={{ marginBottom: 4 }}>邮箱（可选）</div>
          <Input value={form.email} onChange={(v) => setForm({ ...form, email: v })} />
        </div>
        <div>
          <div style={{ marginBottom: 4 }}>职务 / 备注（可选）</div>
          <Input value={form.titleHint} onChange={(v) => setForm({ ...form, titleHint: v })} />
        </div>
      </Space>
    </Modal>
  )
}

/** 把某人在总表里的引用整体交接给同归属的另一位。 */
export function HandoverDialog({ source, refs, allPeople, saving, runAction, onClose, onDone }: {
  source: ContactPerson
  refs: PersonRef[]
  allPeople: ContactPerson[]
  saving: boolean
  runAction: RunAction
  onClose: () => void
  onDone: (targetPersonId: number) => Promise<void>
}) {
  const candidates = allPeople.filter((p) => p.id !== source.id
    && p.status === 'ACTIVE' && p.scopeType === source.scopeType && p.vendorId === source.vendorId)
  const [targetPersonId, setTargetPersonId] = useState<number | undefined>(candidates[0]?.id)
  const [selectedRowIds, setSelectedRowIds] = useState<number[]>(() => Array.from(new Set(refs.map((r) => r.rowId))))

  const save = () => {
    if (!targetPersonId) { Message.warning('请选择接替人员'); return }
    return runAction(async () => {
      const res = await http.post<ApiResponses['POST /outsource/contacts/people/{id}/handover']>(
        `/outsource/contacts/people/${source.id}/handover`,
        { targetPersonId, rowIds: selectedRowIds },
      )
      onClose()
      Message.success(`已完成交接，共替换 ${res.data.replacedCount} 处`)
      await onDone(targetPersonId)
    })
  }

  return (
    <Modal title={`一键交接替换 · ${source.name}`} visible onOk={() => void save()} {...busyModalProps(saving, onClose)}>
      <Space direction="vertical" style={{ width: '100%' }} size="medium">
        <div>
          <div style={{ marginBottom: 4 }}>选择同归属接替人 *</div>
          <Select showSearch value={targetPersonId} onChange={(v) => setTargetPersonId(v as number)}>
            {candidates.map((p) => (
              <Select.Option key={p.id} value={p.id}>{`${p.name} (${p.phone})`}</Select.Option>
            ))}
          </Select>
        </div>
        <Checkbox.Group direction="vertical" value={selectedRowIds} onChange={(vals) => setSelectedRowIds(vals as number[])}>
          {refs.map((r) => (
            <Checkbox key={`${r.rowId}-${r.columnId}`} value={r.rowId}>
              {`第 ${r.rowIndex} 行${r.groupValue ? `（${r.groupValue}）` : ''} · ${r.columnTitle}`}
            </Checkbox>
          ))}
        </Checkbox.Group>
      </Space>
    </Modal>
  )
}

/** 某人在总表里被引用的位置。 */
export function RefsDialog({ person, refs, onClose }: { person: ContactPerson; refs: PersonRef[]; onClose: () => void }) {
  return (
    <Modal
      title={`${person.name} 的总表引用位置`}
      visible
      footer={<Button onClick={onClose}>关闭</Button>}
      onCancel={onClose}
      unmountOnExit
    >
      {refs.length === 0 ? (
        <Empty description="当前未被任何总表单元格引用" />
      ) : (
        <Space direction="vertical" style={{ width: '100%' }}>
          {refs.map((r) => (
            <div key={`${r.rowId}-${r.columnId}`}>
              {`第 ${r.rowIndex} 行${r.groupValue ? `（${r.groupValue}）` : ''} · [${r.columnTitle}]${r.prefixLabel ? ` 前缀：${r.prefixLabel}` : ''}`}
            </div>
          ))}
        </Space>
      )}
    </Modal>
  )
}
