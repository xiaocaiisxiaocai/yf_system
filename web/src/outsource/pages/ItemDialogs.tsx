import { useEffect, useMemo, useState } from 'react'
import dayjs from 'dayjs'
import { Checkbox, Form, Input, Message, Modal, Select, type DatePickerProps } from '@arco-design/web-react'
import http, { type QuietRequestConfig } from '../../api/client'
import { isVersionConflict } from '../../api/versionConflict'
import { REBASED_MESSAGE, rebaseForm } from '../../utils/rebaseForm'
import { listOutsourceItems } from '../itemRequests'
import type { ApiResponses } from '../../api/types'
import EnterSubmit from '../../components/EnterSubmit'
import { SmartDatePicker } from '../../components/SmartDatePicker'
import { confirmDiscard, useDiscardGuard } from '../../hooks/useDiscardGuard'
import { BOOLEAN_OPTIONS, STATUS_OPTIONS, type FieldColumn, type Item, type OutsourceType, type Vendor } from './itemListOptions'

/** Vendors the chosen type allows; the item's current vendor stays selectable while its type is unchanged. */
function vendorOptions(vendors: Vendor[], types: OutsourceType[], item: Item, typeId: number | undefined) {
  const type = types.find((candidate) => candidate.id === typeId)
  return vendors.filter((vendor) => (vendor.id === item.vendorId && typeId === item.typeId)
    || (vendor.status === 'ACTIVE' && type?.vendorIds.includes(vendor.id)))
    .map((vendor) => ({ label: vendor.status === 'ACTIVE' ? vendor.name : `${vendor.name}（已停用）`, value: vendor.id }))
}

const typeOptions = (types: OutsourceType[]) => types.filter((type) => type.status === 'ACTIVE')
  .map((type) => ({ label: `${type.code}【${type.name}】`, value: type.id }))

/**
 * 日期输入：手动输入的完整有效日期立即生效。
 * Arco 只在点选日历或按 Enter 时提交，输完直接点「保存」会提示已保存，存的却是旧日期。
 */
function DateInput({ label, onChange, ...props }: Omit<DatePickerProps, 'value' | 'onChange'> & {
  label: string; value?: string; onChange?: (value: string | undefined) => void
}) {
  return <SmartDatePicker style={{ width: '100%' }} {...props} onChange={(next) => onChange?.(next || undefined)}
    inputProps={{
      'aria-label': label,
      onChange: ({ target: { value } }) => { if (dayjs(value).format('YYYY-MM-DD') === value) onChange?.(value) },
    }} />
}

/** The input of a custom field, by its type; `undefined` means empty. */
function CustomInput({ field, value, onChange, placeholder }: {
  field: FieldColumn; value?: string; onChange?: (value: string | undefined) => void; placeholder?: string
}) {
  const label = field.label
  if (field.dataType === 'BOOLEAN') return <Select aria-label={label} allowClear placeholder={placeholder} value={value} onChange={onChange} options={BOOLEAN_OPTIONS} />
  if (field.dataType === 'SELECT') return <Select aria-label={label} allowClear placeholder={placeholder} value={value} onChange={onChange}
    options={field.options.map((option) => ({ label: option, value: option }))} />
  if (field.dataType === 'DATE') return <DateInput label={label} placeholder={placeholder} value={value} onChange={onChange} />
  return <Input aria-label={label} placeholder={placeholder} value={value} maxLength={field.dataType === 'NUMBER' ? 32 : 500}
    onChange={(next) => onChange?.(next || undefined)} />
}

const isCustom = (field: FieldColumn) => field.category === 'CUSTOM'

const editValues = (item: Item, custom: FieldColumn[]) => ({
  outsourceDate: item.outsourceDate, vendorId: item.vendorId, typeId: item.typeId ?? undefined, status: item.status, remark: item.remark ?? '',
  ...Object.fromEntries(custom.map((field) => [`custom.${field.key}`, item.customValues?.[field.key] ?? undefined])),
})

/** 按工令号重新读一条记录；不带页面上的筛选，免得别人改过状态后查不到。 */
async function findItem(current: Item): Promise<Item | undefined> {
  const response = await listOutsourceItems({ keyword: current.workOrderNo, includeClosed: 'true', page: 1, pageSize: 100 })
  return response.data.list.find((row) => row.id === current.id)
}

export function EditDialog({ item, vendors, types, fields, onClose, onSaved, onConflict }: {
  item: Item | null; vendors: Vendor[]; types: OutsourceType[]; fields: FieldColumn[]; onClose: () => void; onSaved: () => Promise<void>
  onConflict: () => void
}) {
  const [form] = Form.useForm()
  const [saving, setSaving] = useState(false)
  const confirmClose = useDiscardGuard(form)
  const selectedTypeId = Form.useWatch('typeId', form) as number | undefined
  // Only the columns this account may fill in are offered; the others are sent back unchanged.
  const can = (key: string) => fields.some((field) => field.key === key)
  const custom = useMemo(() => fields.filter(isCustom), [fields])
  // 保存冲突后换用的最新记录；弹窗换了目标记录时不再生效。
  const [rebased, setRebased] = useState<{ from: Item; latest: Item } | null>(null)
  const current = rebased && rebased.from === item ? rebased.latest : item
  useEffect(() => {
    if (item) form.resetFields()
    if (item) form.setFieldsValue(editValues(item, custom))
  }, [item, form, custom])
  const save = async () => {
    if (!item || !current || saving) return
    const values = await form.validate().catch(() => null)
    if (!values) return
    setSaving(true)
    try {
      await http.put<ApiResponses['PUT /outsource/items/{id}']>(`/outsource/items/${current.id}`, {
        // Omitted when this account may not fill it in: the server then keeps the stored date.
        outsourceDate: can('outsourceDate') ? values.outsourceDate : undefined,
        vendorId: can('vendor') ? values.vendorId : current.vendorId,
        typeId: can('type') ? values.typeId : undefined,
        status: can('status') ? values.status : current.status,
        remark: can('remark') ? values.remark?.trim() ?? '' : current.remark ?? '',
        values: custom.length > 0 ? Object.fromEntries(custom.map((field) => [field.key, values.custom?.[field.key] ?? ''])) : undefined,
        expectedUpdatedAt: current.updatedAt,
      }, { quietVersionConflict: true } as QuietRequestConfig)
      Message.success('已保存'); await onSaved()
    } catch (error) {
      // 其他错误由统一请求层提示，保留输入。
      if (isVersionConflict(error)) {
        const latest = await findItem(current).catch(() => undefined)
        if (latest) {
          rebaseForm(form, editValues(current, custom), editValues(latest, custom))
          setRebased({ from: item, latest })
          Message.warning(REBASED_MESSAGE)
        } else Message.error('数据已被他人修改，请关闭后刷新列表再试')
        onConflict()
      }
    } finally { setSaving(false) }
  }
  return <Modal className="form-dialog" title={item ? `编辑工令 ${item.workOrderNo}` : '编辑'} visible={item !== null} onOk={() => void save()}
    onCancel={() => { if (!saving) confirmClose(onClose) }} confirmLoading={saving} closable={!saving} maskClosable={!saving} escToExit={!saving}
    cancelButtonProps={{ disabled: saving }} okText="保存" cancelText="取消" unmountOnExit>
    <Form form={form} layout="vertical" disabled={saving} onSubmit={() => void save()}>
      {can('outsourceDate') && <Form.Item field="outsourceDate" label="外发日期" rules={[{ required: true, message: '请选择外发日期' }]}>
        <DateInput label="外发日期" allowClear={false} />
      </Form.Item>}
      {can('type') && <Form.Item field="typeId" label="外发类型" rules={[{ required: true, message: '请选择外发类型' }]}
        extra={item && item.typeId == null ? '当前外发类型不在字典中，请重新选择' : undefined}>
        <Select aria-label="外发类型" options={typeOptions(types)}
          onChange={(value: number) => {
            const allowed = types.find((type) => type.id === value)?.vendorIds ?? []
            const vendorId = form.getFieldValue('vendorId') as number | undefined
            if (vendorId !== undefined && !(item && value === item.typeId) && !allowed.includes(vendorId)) form.setFieldValue('vendorId', undefined)
          }} />
      </Form.Item>}
      {can('vendor') && <Form.Item field="vendorId" label="外发厂商" rules={[{ required: true, message: '请选择外发厂商' }]}>
        <Select aria-label="外发厂商" disabled={!item || (can('type') && selectedTypeId === undefined)}
          options={item ? vendorOptions(vendors, types, item, can('type') ? selectedTypeId : item.typeId ?? undefined) : []} />
      </Form.Item>}
      {can('status') && <Form.Item field="status" label="状态" rules={[{ required: true, message: '请选择状态' }]}><Select options={STATUS_OPTIONS} /></Form.Item>}
      {can('remark') && <Form.Item field="remark" label="备注" rules={[{ maxLength: 500, message: '备注最多 500 个字符' }]}>
        <Input.TextArea autoSize={{ minRows: 2, maxRows: 5 }} maxLength={500} />
      </Form.Item>}
      {custom.map((field) => <Form.Item key={field.key} field={`custom.${field.key}`} label={field.label}>
        <CustomInput field={field} />
      </Form.Item>)}
      <EnterSubmit />
    </Form>
  </Modal>
}

export function BatchDialog({ visible, items, vendors, types, fields, onClose, onSaved, onConflict }: {
  visible: boolean; items: Item[]; vendors: Vendor[]; types: OutsourceType[]; fields: FieldColumn[]; onClose: () => void; onSaved: () => Promise<void>
  onConflict: () => void
}) {
  const [outsourceDate, setOutsourceDate] = useState<string>()
  const [vendorId, setVendorId] = useState<number>()
  const [typeId, setTypeId] = useState<number>()
  const [status, setStatus] = useState<string>()
  const [changeRemark, setChangeRemark] = useState(false)
  const [remark, setRemark] = useState('')
  const [customValues, setCustomValues] = useState<Record<string, string | undefined>>({})
  const [saving, setSaving] = useState(false)
  const can = (key: string) => fields.some((field) => field.key === key)
  const custom = fields.filter(isCustom)
  const reset = () => { setOutsourceDate(undefined); setVendorId(undefined); setTypeId(undefined); setStatus(undefined); setChangeRemark(false); setRemark(''); setCustomValues({}) }
  const changedCustom = Object.entries(customValues).filter(([, value]) => value !== undefined)
  const nothing = !outsourceDate && vendorId === undefined && typeId === undefined && !status && !changeRemark && changedCustom.length === 0
  const save = async () => {
    if (saving || nothing) return
    setSaving(true)
    try {
      await http.put<ApiResponses['PUT /outsource/items/batch']>('/outsource/items/batch', {
        items: items.map((item) => ({ id: item.id, expectedUpdatedAt: item.updatedAt })),
        outsourceDate, vendorId, typeId, status, remark: changeRemark ? remark.trim() : undefined,
        values: changedCustom.length > 0 ? Object.fromEntries(changedCustom) : undefined,
      })
      Message.success(`已修改 ${items.length} 条记录`); reset(); await onSaved()
    } catch (error) {
      // 统一请求层提示，保留输入；版本冲突时刷新列表，让所选记录带上新版本后可以直接重试。
      if (isVersionConflict(error)) onConflict()
    } finally { setSaving(false) }
  }
  return <Modal className="form-dialog" title={`批量修改 ${items.length} 条记录`} visible={visible} onOk={() => void save()}
    okButtonProps={{ disabled: nothing }} cancelButtonProps={{ disabled: saving }}
    onCancel={() => { if (!saving) confirmDiscard(!nothing, () => { reset(); onClose() }) }} confirmLoading={saving} closable={!saving} maskClosable={!saving} escToExit={!saving}
    okText="保存" cancelText="取消" unmountOnExit>
    <Form layout="vertical" disabled={saving} onSubmit={() => void save()}>
      {can('outsourceDate') && <Form.Item label="外发日期">
        <DateInput label="外发日期" placeholder="不修改" value={outsourceDate} onChange={setOutsourceDate} />
      </Form.Item>}
      {can('type') && <Form.Item label="外发类型"><Select aria-label="外发类型" allowClear placeholder="不修改" value={typeId}
        onChange={(value: number | undefined) => {
          setTypeId(value)
          if (value !== undefined && vendorId !== undefined) {
            const allowed = types.find((type) => type.id === value)?.vendorIds ?? []
            if (!allowed.includes(vendorId)) setVendorId(undefined)
          }
        }}
        options={typeOptions(types)} /></Form.Item>}
      {can('vendor') && <Form.Item label="外发厂商"><Select aria-label="外发厂商" allowClear placeholder="不修改" value={vendorId} onChange={setVendorId}
        options={vendors.filter((vendor) => vendor.status === 'ACTIVE' && (typeId === undefined || (types.find((type) => type.id === typeId)?.vendorIds ?? []).includes(vendor.id)))
          .map((vendor) => ({ label: vendor.name, value: vendor.id }))} /></Form.Item>}
      {can('status') && <Form.Item label="状态"><Select allowClear placeholder="不修改" value={status} onChange={setStatus} options={STATUS_OPTIONS} /></Form.Item>}
      {can('remark') && <Form.Item label={<Checkbox checked={changeRemark} onChange={setChangeRemark}>修改备注</Checkbox>}>
        <Input.TextArea aria-label="备注" disabled={!changeRemark} value={remark} onChange={setRemark} maxLength={500} autoSize={{ minRows: 2, maxRows: 4 }} />
      </Form.Item>}
      {custom.map((field) => <Form.Item key={field.key} label={field.label}>
        <CustomInput field={field} placeholder="不修改" value={customValues[field.key]}
          onChange={(value) => setCustomValues((current) => ({ ...current, [field.key]: value }))} />
      </Form.Item>)}
      <EnterSubmit />
    </Form>
  </Modal>
}
