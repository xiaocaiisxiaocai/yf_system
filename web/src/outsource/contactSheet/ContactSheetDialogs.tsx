import { useState } from 'react'
import { Alert, Button, Checkbox, Input, Message, Modal, Popconfirm, Radio, Select, Space, Typography } from '@arco-design/web-react'
import ResizableTable from '../../components/ResizableTable'
import DangerPopconfirm from '../../components/DangerPopconfirm'
import StatusTag from '../../components/StatusTag'
import {
  sheetApi, type ContactPerson, type PersonReference, type RowDraft, type SlotKey, type VendorSheet, type VendorSheetRow,
} from './sheetApi'

const personLabel = (p: ContactPerson) => `${p.name}${p.kind === 'DEPARTMENT' ? '（部门/岗位）' : ''}${p.phone ? ` ${p.phone}` : ''}${p.status === 'DISABLED' ? ' · 已停用' : ''}`

/** 新建或编辑一个人员 / 部门·岗位；归属（我司或本厂商）由调用处决定。 */
export function PersonDialog({ person, scope, vendorId, onClose, onSaved }: {
  person: ContactPerson | null
  scope: 'INTERNAL' | 'VENDOR'
  vendorId: number
  onClose: () => void
  onSaved: (saved: ContactPerson) => void
}) {
  const [form, setForm] = useState({
    kind: person?.kind ?? 'PERSON', name: person?.name ?? '', phone: person?.phone ?? '',
    email: person?.email ?? '', wechat: person?.wechat ?? '', titleHint: person?.titleHint ?? '',
  })
  const [saving, setSaving] = useState(false)
  const set = (key: keyof typeof form) => (value: string) => setForm((current) => ({ ...current, [key]: value }))
  const save = async () => {
    if (saving) return
    if (!form.name.trim()) { Message.warning('请填写名称'); return }
    if (form.kind === 'PERSON' && !form.phone.trim()) { Message.warning('请填写电话'); return }
    setSaving(true)
    try {
      const saved = await sheetApi.savePerson(person?.id ?? null, {
        scopeType: scope, vendorId: scope === 'VENDOR' ? vendorId : null, userId: person?.userId ?? null, kind: form.kind,
        name: form.name.trim(), phone: form.phone.trim(), email: form.email.trim() || null,
        wechat: form.wechat.trim() || null, titleHint: form.titleHint.trim() || null,
      })
      Message.success(person ? '已保存，所有引用处同步更新' : '已新建')
      onSaved(saved)
    } catch { /* 请求层已提示，保留表单 */ } finally { setSaving(false) }
  }
  return (
    <Modal className="form-dialog" title={`${person ? '编辑' : '新建'}${scope === 'INTERNAL' ? '我司' : '厂商'}人员`} visible confirmLoading={saving}
      closable={!saving} maskClosable={false} escToExit={!saving} onOk={() => void save()} onCancel={() => { if (!saving) onClose() }} unmountOnExit>
      <Space direction="vertical" size="medium" style={{ width: '100%' }}>
        <Radio.Group type="button" value={form.kind} onChange={set('kind')} disabled={Boolean(person)}>
          <Radio value="PERSON">具体人员</Radio>
          <Radio value="DEPARTMENT">部门 / 岗位（无固定人选）</Radio>
        </Radio.Group>
        <Input autoFocus value={form.name} onChange={set('name')} maxLength={64} placeholder={form.kind === 'DEPARTMENT' ? '部门或岗位名称' : '姓名'} />
        <Input value={form.phone} onChange={set('phone')} maxLength={32} placeholder={form.kind === 'DEPARTMENT' ? '电话（可不填）' : '电话'} />
        <Input value={form.email} onChange={set('email')} maxLength={128} placeholder="邮箱（可不填）" />
        <Input value={form.wechat} onChange={set('wechat')} maxLength={64} placeholder="微信（可不填）" />
        <Input value={form.titleHint} onChange={set('titleHint')} maxLength={128} placeholder="备注（可不填）" />
        {person && <Alert type="info" content="修改会同步到所有厂商联络表里引用该人员的位置。" />}
      </Space>
    </Modal>
  )
}

const SLOTS: { key: SlotKey; label: string; scope: 'INTERNAL' | 'VENDOR' }[] = [
  { key: 'internalWindow', label: '我司窗口', scope: 'INTERNAL' },
  { key: 'internalManager', label: '我司主管', scope: 'INTERNAL' },
  { key: 'vendorWindow', label: '厂商窗口', scope: 'VENDOR' },
  { key: 'vendorManager', label: '厂商主管', scope: 'VENDOR' },
]

/** 新增 / 编辑一行：四个位置从人员库里选（引用），选项里没有时就地新建。 */
export function RowDialog({ vendorId, row, draft: initial, people, onPeopleChanged, onClose, onSaved }: {
  vendorId: number
  row: VendorSheetRow | null
  draft: RowDraft
  people: ContactPerson[]
  onPeopleChanged: () => Promise<void>
  onClose: () => void
  onSaved: () => Promise<void>
}) {
  const [draft, setDraft] = useState(initial)
  const [saving, setSaving] = useState(false)
  const [creating, setCreating] = useState<{ slot: SlotKey; scope: 'INTERNAL' | 'VENDOR' } | null>(null)
  const used = new Set(row ? SLOTS.flatMap((slot) => row[slot.key].map((p) => p.personId)) : [])
  const optionsOf = (scope: 'INTERNAL' | 'VENDOR') => people.filter((p) => p.scopeType === scope && (p.status === 'ACTIVE' || used.has(p.id)))
  const save = async () => {
    if (saving) return
    if (!draft.project.trim()) { Message.warning('请填写项目'); return }
    setSaving(true)
    try {
      if (row) await sheetApi.updateRow(vendorId, row.id, draft, row.version)
      else await sheetApi.createRow(vendorId, draft)
      await onSaved()
    } catch { /* 请求层已提示 */ } finally { setSaving(false) }
  }
  return (
    <>
      <Modal className="form-dialog" title={row ? '编辑联络行' : '新增联络行'} visible confirmLoading={saving} style={{ width: 640 }}
        closable={!saving} maskClosable={false} escToExit={!saving} onOk={() => void save()} onCancel={() => { if (!saving) onClose() }} unmountOnExit>
        <Space direction="vertical" size="medium" style={{ width: '100%' }}>
          <Input autoFocus addBefore="项目" value={draft.project} maxLength={64} onChange={(project) => setDraft({ ...draft, project })} />
          {SLOTS.map((slot) => (
            <div key={slot.key} style={{ display: 'flex', gap: 8 }}>
              <Select mode="multiple" showSearch allowClear style={{ flex: 1 }} placeholder={slot.label} value={draft[slot.key]}
                filterOption={(input, option) => String(option.props.children).toLowerCase().includes(input.toLowerCase())}
                onChange={(value) => setDraft({ ...draft, [slot.key]: value as number[] })}>
                {optionsOf(slot.scope).map((p) => <Select.Option key={p.id} value={p.id}>{personLabel(p)}</Select.Option>)}
              </Select>
              <Button onClick={() => setCreating({ slot: slot.key, scope: slot.scope })}>新建人员</Button>
            </div>
          ))}
          <Input addBefore="群聊名" value={draft.groupChat} maxLength={200} onChange={(groupChat) => setDraft({ ...draft, groupChat })} />
          <Input.TextArea autoSize={{ minRows: 2, maxRows: 6 }} placeholder="备注（厂商可见）" value={draft.remark} maxLength={1000} onChange={(remark) => setDraft({ ...draft, remark })} />
          <Input.TextArea autoSize={{ minRows: 2, maxRows: 6 }} placeholder="内部备注（厂商看不到）" value={draft.internalNote} maxLength={1000} onChange={(internalNote) => setDraft({ ...draft, internalNote })} />
        </Space>
      </Modal>
      {creating && (
        <PersonDialog person={null} scope={creating.scope} vendorId={vendorId} onClose={() => setCreating(null)}
          onSaved={async (saved) => {
            const slot = creating.slot
            setCreating(null)
            await onPeopleChanged()
            setDraft((current) => ({ ...current, [slot]: [...current[slot], saved.id] }))
          }} />
      )}
    </>
  )
}

/** 串接工作：每家厂商一份文字，可直接编辑，或整段复制自其他厂商后再改。 */
export function HandoffDialog({ vendorId, sheet, onClose, onSaved }: {
  vendorId: number
  sheet: VendorSheet
  onClose: () => void
  onSaved: () => Promise<void>
}) {
  const [text, setText] = useState(sheet.handoffText)
  const [saving, setSaving] = useState(false)
  const save = async () => {
    if (saving) return
    setSaving(true)
    try { await sheetApi.saveHandoff(vendorId, text, sheet.handoffVersion); await onSaved() } catch { /* 请求层已提示 */ } finally { setSaving(false) }
  }
  return (
    <Modal className="form-dialog" title="编辑串接工作" visible confirmLoading={saving} style={{ width: 640 }} closable={!saving}
      maskClosable={false} escToExit={!saving} onOk={() => void save()} onCancel={() => { if (!saving) onClose() }} unmountOnExit>
      <Input.TextArea autoFocus autoSize={{ minRows: 10, maxRows: 22 }} maxLength={4000} showWordLimit value={text} onChange={setText} />
    </Modal>
  )
}

/** 从其他厂商复制：串接工作与我司一侧的联络行；厂商一侧的人员和备注属于各自厂商，不复制。 */
export function CopyDialog({ vendorId, vendors, onClose, onSaved }: {
  vendorId: number
  vendors: { id: number; name: string }[]
  onClose: () => void
  onSaved: () => Promise<void>
}) {
  const [source, setSource] = useState<number | undefined>()
  const [includeHandoff, setIncludeHandoff] = useState(true)
  const [includeRows, setIncludeRows] = useState(true)
  const [replaceRows, setReplaceRows] = useState(false)
  const [saving, setSaving] = useState(false)
  const save = async () => {
    if (saving) return
    if (!source) { Message.warning('请选择来源厂商'); return }
    if (!includeHandoff && !includeRows) { Message.warning('请至少复制一项'); return }
    setSaving(true)
    try {
      await sheetApi.copyFrom(vendorId, { sourceVendorId: source, includeRows, includeHandoff, replaceRows })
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
        <Checkbox checked={includeHandoff} onChange={setIncludeHandoff}>串接工作（覆盖当前内容）</Checkbox>
        <Checkbox checked={includeRows} onChange={setIncludeRows}>联络行（项目、我司窗口/主管、群聊名）</Checkbox>
        {includeRows && <Checkbox checked={replaceRows} onChange={setReplaceRows}>先清空本厂商现有联络行</Checkbox>}
      </Space>
    </Modal>
  )
}

/** 人员库：集中修改人员/部门的联系方式，所有引用处同步，也可停用。 */
export function PeopleManagerDialog({ vendorId, vendorName, people, onChanged, onClose }: {
  vendorId: number
  vendorName: string
  people: ContactPerson[]
  onChanged: () => Promise<void>
  onClose: () => void
}) {
  const [editing, setEditing] = useState<{ person: ContactPerson | null; scope: 'INTERNAL' | 'VENDOR' } | null>(null)
  const [refs, setRefs] = useState<{ person: ContactPerson; list: PersonReference[] } | null>(null)
  return (
    <Modal title="人员与部门" visible footer={<Button onClick={onClose}>关闭</Button>} onCancel={onClose} style={{ width: 860 }} unmountOnExit>
      <Space style={{ marginBottom: 12 }}>
        <Button size="small" type="primary" onClick={() => setEditing({ person: null, scope: 'INTERNAL' })}>新建我司人员</Button>
        <Button size="small" onClick={() => setEditing({ person: null, scope: 'VENDOR' })}>新建「{vendorName}」人员</Button>
      </Space>
      <ResizableTable tableId="outsource-contact-people" rowKey="id" size="small" data={people} pagination={false} scroll={{ x: 760, y: 420 }} columns={[
        { title: '名称', dataIndex: 'name', width: 130, render: (_: unknown, p: ContactPerson) => <>{p.name}{p.kind === 'DEPARTMENT' && <Typography.Text type="secondary"> 部门/岗位</Typography.Text>}</> },
        { title: '归属', width: 90, render: (_: unknown, p: ContactPerson) => p.scopeType === 'INTERNAL' ? '我司' : vendorName },
        { title: '电话', dataIndex: 'phone', width: 120 },
        { title: '邮箱', dataIndex: 'email', width: 160 },
        { title: '微信', dataIndex: 'wechat', width: 100 },
        { title: '状态', width: 70, render: (_: unknown, p: ContactPerson) => <StatusTag status={p.status} size="small" /> },
        { title: '操作', width: 190, fixed: 'right' as const, render: (_: unknown, p: ContactPerson) => (
          <Space size={4}>
            <Button size="mini" type="text" onClick={() => setEditing({ person: p, scope: p.scopeType as 'INTERNAL' | 'VENDOR' })}>编辑</Button>
            <Button size="mini" type="text" onClick={() => void sheetApi.references(p.id).then((list) => setRefs({ person: p, list })).catch(() => undefined)}>引用</Button>
            {p.status === 'ACTIVE' ? (
              <DangerPopconfirm title="停用后不能再被新选择，已有引用仍显示。确认停用？"
                onOk={async () => { await sheetApi.setPersonStatus(p.id, 'DISABLED'); await onChanged() }}>
                <Button size="mini" type="text" status="danger">停用</Button>
              </DangerPopconfirm>
            ) : (
              <Popconfirm title="确认启用？" onOk={async () => { await sheetApi.setPersonStatus(p.id, 'ACTIVE'); await onChanged() }}>
                <Button size="mini" type="text" status="success">启用</Button>
              </Popconfirm>
            )}
          </Space>
        ) },
      ]} />
      {editing && <PersonDialog person={editing.person} scope={editing.scope} vendorId={vendorId} onClose={() => setEditing(null)}
        onSaved={async () => { setEditing(null); await onChanged() }} />}
      {refs && (
        <Modal title={`${refs.person.name} 的引用位置`} visible footer={<Button onClick={() => setRefs(null)}>关闭</Button>} onCancel={() => setRefs(null)} unmountOnExit>
          {refs.list.length === 0 ? '当前没有被任何联络表引用。' : refs.list.map((r) => (
            <div key={`${r.rowId}-${r.slot}`}>{`${r.vendorName} · ${r.project} · ${SLOT_LABELS[r.slot] ?? r.slot}`}</div>
          ))}
        </Modal>
      )}
    </Modal>
  )
}

const SLOT_LABELS: Record<string, string> = {
  INTERNAL_WINDOW: '我司窗口', INTERNAL_MANAGER: '我司主管', VENDOR_WINDOW: '厂商窗口', VENDOR_MANAGER: '厂商主管',
}
