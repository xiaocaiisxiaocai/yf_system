import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Alert, Button, Empty, Form, Input, Message, Modal, Select, Space, Tag } from '@arco-design/web-react'
import type { TableColumnProps } from '@arco-design/web-react'
import { IconPlus } from '@arco-design/web-react/icon'
import http from '../../api/client'
import type { ApiResponses } from '../../api/types'
import { reportRequestError } from '../../api/requestError'
import { actionSlots } from '../../components/ActionSlots'
import DangerPopconfirm from '../../components/DangerPopconfirm'
import EnterSubmit from '../../components/EnterSubmit'
import ExcelImportDialog, { type ImportBatchOutcome, type ImportPreviewRow, type ImportRowOutcome, type PreparedImport } from '../../components/ExcelImportDialog'
import LoadError from '../../components/LoadError'
import ResizableTable from '../../components/ResizableTable'
import { DEFAULT_PAGE_SIZE, TABLE_PAGINATION } from '../../components/tablePagination'
import { useAuth } from '../../store/auth'
import { downloadExcelWorkbook, type ExcelImportRow, type ExcelWorkbookSheet } from '../../utils/excelWorkbook'

type Vendor = ApiResponses['GET /outsource/settings/vendors'][number]
type VendorEmail = ApiResponses['GET /outsource/settings/vendor-emails'][number]
type SpannedEmail = VendorEmail & { vendorSpan: number }
interface ImportPayload { rowNumber: number; vendorName: string; email: string }

const ACTIVE = 'ACTIVE'
const MAXIMUM_PER_VENDOR = 50
const EMAIL_PATTERN = /^[^\s@]+@[^\s@]+\.[^\s@]+$/
const uniqueEmails = (values: string[]) =>
  [...new Map(values.map(value => value.trim()).filter(Boolean).map(value => [value.toLowerCase(), value])).values()]
const IMPORT_HEADERS = ['厂商名称', '邮箱'] as const
const WORKBOOK: ExcelWorkbookSheet[] = [
  { name: '数据', headers: IMPORT_HEADERS, rows: [['示例厂商', 'example@example.com']] },
  { name: '说明', headers: ['说明'], rows: [
    ['一行一个邮箱；同一厂商有多个邮箱时，重复填写厂商名称。'],
    ['厂商名称须与“外协管理设定”中已有的厂商一致。'],
    [`外发工令邮件寄给这里的邮箱，与 ODM/OEMA 联络人分开；只新增，已有的邮箱会跳过；每家厂商最多 ${MAXIMUM_PER_VENDOR} 个。`],
  ] },
]

/**
 * Each vendor's outsourcing mail addresses (外协清单契约 → 外协邮箱), a tab of 外协管理设定 since 2026-12-16;
 * the vendors are the ODM/OEMA companies, loaded together with the addresses.
 */
export default function OutsourceVendorEmailsTab() {
  const [vendors, setVendors] = useState<Vendor[]>([])
  const [rows, setRows] = useState<VendorEmail[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(false)
  const [vendorId, setVendorId] = useState<number>()
  const [email, setEmail] = useState('')
  const [selected, setSelected] = useState<string[]>([])
  const [suggestions, setSuggestions] = useState<string[]>([])
  const canSuggest = useAuth(state => state.permissions.includes('oem:contact_manage'))
  const [adding, setAdding] = useState(false)
  const [editing, setEditing] = useState<VendorEmail | null>(null)
  const [saving, setSaving] = useState(false)
  const [importOpen, setImportOpen] = useState(false)
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [form] = Form.useForm()
  const sequence = useRef(0)

  const load = useCallback(async () => {
    const seq = ++sequence.current
    setLoading(true); setError(false)
    try {
      const [emailResponse, vendorResponse] = await Promise.all([
        http.get<ApiResponses['GET /outsource/settings/vendor-emails']>('/outsource/settings/vendor-emails'),
        http.get<ApiResponses['GET /outsource/settings/vendors']>('/outsource/settings/vendors'),
      ])
      if (seq === sequence.current) { setRows(emailResponse.data); setVendors(vendorResponse.data) }
    } catch {
      if (seq === sequence.current) setError(true)
    } finally {
      if (seq === sequence.current) setLoading(false)
    }
  }, [])

  useEffect(() => {
    let active = true
    void Promise.resolve().then(() => { if (active) void load() })
    return () => { active = false; sequence.current += 1 }
  }, [load])

  useEffect(() => {
    if (vendorId === undefined || !canSuggest) return
    const controller = new AbortController()
    void http.get<ApiResponses['GET /outsource/settings/vendors/{id}/email-suggestions']>(
      `/outsource/settings/vendors/${vendorId}/email-suggestions`, { signal: controller.signal })
      .then(({ data }) => { if (!controller.signal.aborted) setSuggestions(uniqueEmails(data)) })
      .catch(() => { /* 联想失败仍可手填，请求层已提示。 */ })
    return () => controller.abort()
  }, [vendorId, canSuggest])

  // One vendor's addresses sit together so the vendor cell can span them. The span is stored on each row (the table
  // may keep the first column closures) and counted inside one page, so a vendor split by a page boundary still
  // shows its name at the top of the next page.
  const spanned = useMemo<SpannedEmail[]>(() => {
    const byVendor = new Map<number, VendorEmail[]>()
    for (const row of rows) byVendor.set(row.vendorId, [...(byVendor.get(row.vendorId) ?? []), row])
    const ordered = [...byVendor.values()].flat()
    return ordered.map((row, index) => {
      if (index % pageSize !== 0 && ordered[index - 1].vendorId === row.vendorId) return { ...row, vendorSpan: 0 }
      let end = index + 1
      while (end < ordered.length && end % pageSize !== 0 && ordered[end].vendorId === row.vendorId) end += 1
      return { ...row, vendorSpan: end - index }
    })
  }, [rows, pageSize])
  const currentPage = Math.min(page, Math.max(1, Math.ceil(spanned.length / pageSize)))
  const activeVendors = useMemo(() => vendors.filter((vendor) => vendor.status === ACTIVE), [vendors])
  const disabledIds = useMemo(() => new Set(vendors.filter((vendor) => vendor.status !== ACTIVE).map((vendor) => vendor.id)), [vendors])
  const withoutEmail = useMemo(() => {
    const served = new Set(rows.map((row) => row.vendorId))
    return activeVendors.filter((vendor) => !served.has(vendor.id))
  }, [rows, activeVendors])

  const existing = new Set(rows.filter(row => row.vendorId === vendorId).map(row => row.email.toLowerCase()))
  const pending = uniqueEmails(canSuggest ? [...selected, email] : [email])
  const options = uniqueEmails([...suggestions, ...selected, ...(EMAIL_PATTERN.test(email.trim()) ? [email] : [])])
    .map(address => {
      const disabled = existing.has(address.toLowerCase())
      return { value: address, label: disabled ? address + '（已添加）' : address, disabled }
    })

  const add = async () => {
    if (vendorId === undefined || !pending.length || adding) return
    if (pending.some(address => !EMAIL_PATTERN.test(address) || address.length > 128)) { Message.warning('邮箱格式不正确'); return }
    if (pending.some(address => existing.has(address.toLowerCase()))) { Message.warning('该厂商已有这个外协邮箱'); return }
    if (existing.size + pending.length > MAXIMUM_PER_VENDOR) { Message.warning(`每个厂商最多维护 ${MAXIMUM_PER_VENDOR} 个外协邮箱`); return }
    setAdding(true)
    let created = 0
    try {
      // 始终按所选厂商 ID 写入，避免厂商改名后按名称匹配到其他厂商。
      for (const address of pending) {
        await http.post<ApiResponses['POST /outsource/settings/vendor-emails']>('/outsource/settings/vendor-emails', { vendorId, email: address })
        created++
      }
      Message.success('外协邮箱已添加'); setEmail(''); setSelected([])
    } catch {
      if (canSuggest) {
        setSelected(pending.slice(created)); setEmail('')
        if (created) Message.warning(`已添加 ${created} 个邮箱，其余邮箱请核对后再提交`)
      }
    } finally {
      await load()
      setAdding(false)
    }
  }

  const saveEdit = async () => {
    if (!editing || saving) return
    const values = await form.validate().catch(() => null)
    if (!values) return
    setSaving(true)
    try {
      await http.put<ApiResponses['PUT /outsource/settings/vendor-emails/{id}']>(`/outsource/settings/vendor-emails/${editing.id}`, { email: String(values.email).trim() })
      Message.success('外协邮箱已更新'); setEditing(null); await load()
    } catch {
      // 统一请求层提示，保留输入
    } finally {
      setSaving(false)
    }
  }

  const remove = async (row: VendorEmail) => {
    try {
      await http.delete<ApiResponses['DELETE /outsource/settings/vendor-emails/{id}']>(`/outsource/settings/vendor-emails/${row.id}`)
      Message.success('外协邮箱已删除'); await load()
    } catch {
      // 统一请求层提示
    }
  }

  const exportAll = async () => {
    try {
      await downloadExcelWorkbook('外协邮箱.xlsx', [
        { name: '数据', headers: [...IMPORT_HEADERS], rows: rows.map((row) => [row.vendorName, row.email]) },
        ...WORKBOOK.slice(1),
      ])
      Message.success(`已导出 ${rows.length} 个外协邮箱`)
    } catch (failure) {
      reportRequestError(failure, '外协邮箱导出失败')
    }
  }

  // The preview checks the file against the vendors and addresses on screen; the server checks again when saving.
  const prepareImport = (sourceRows: ExcelImportRow[]): PreparedImport<ImportPayload> => {
    const byName = new Map(vendors.map((vendor) => [vendor.name.trim().toLowerCase(), vendor]))
    const held = new Map<number, Set<string>>()
    for (const row of rows) held.set(row.vendorId, (held.get(row.vendorId) ?? new Set<string>()).add(row.email.trim().toLowerCase()))
    const repeats = new Map<string, number>()
    for (const row of sourceRows) {
      const vendor = byName.get((row.values['厂商名称']?.trim() ?? '').toLowerCase())
      const address = row.values['邮箱']?.trim().toLowerCase() ?? ''
      if (vendor && address) repeats.set(`${vendor.id}:${address}`, (repeats.get(`${vendor.id}:${address}`) ?? 0) + 1)
    }
    const payload: ImportPayload[] = []
    const preview: ImportPreviewRow[] = sourceRows.map((row) => {
      const vendorName = row.values['厂商名称']?.trim() ?? ''
      const address = row.values['邮箱']?.trim() ?? ''
      const key = address || `第 ${row.rowNumber} 行`
      const vendor = byName.get(vendorName.toLowerCase())
      const result = (status: ImportPreviewRow['status'], message?: string): ImportPreviewRow =>
        ({ rowNumber: row.rowNumber, key, detail: vendorName, status, message })
      if (!vendor) return result('INVALID', 'ODM/OEMA 厂商不存在，请先建立厂商资料')
      if (vendor.status !== ACTIVE) return result('INVALID', '厂商已停用，不能新增外协邮箱')
      if (!address) return result('INVALID', '请输入邮箱')
      if (!EMAIL_PATTERN.test(address)) return result('INVALID', '邮箱格式不正确')
      const mark = `${vendor.id}:${address.toLowerCase()}`
      if ((repeats.get(mark) ?? 0) > 1) return result('SKIPPED', '文件内该厂商的外协邮箱重复，本重复组未导入')
      if (held.get(vendor.id)?.has(address.toLowerCase())) return result('SKIPPED', '该厂商已有这个外协邮箱，未覆盖现有资料')
      const current = held.get(vendor.id) ?? new Set<string>()
      if (current.size >= MAXIMUM_PER_VENDOR) return result('INVALID', `每个厂商最多维护 ${MAXIMUM_PER_VENDOR} 个外协邮箱`)
      held.set(vendor.id, current.add(address.toLowerCase()))
      payload.push({ rowNumber: row.rowNumber, vendorName, email: address })
      return result('READY')
    })
    return { payload, preview }
  }

  const commitImport = async (payload: ImportPayload[]): Promise<ImportBatchOutcome> => {
    const { data } = await http.post<ApiResponses['POST /outsource/settings/vendor-emails/import']>('/outsource/settings/vendor-emails/import', { rows: payload })
    return { ...data, rows: data.rows.map((row) => ({ ...row, status: row.status as ImportRowOutcome['status'] })) }
  }

  const columns: TableColumnProps<SpannedEmail>[] = [
    {
      title: '厂商', dataIndex: 'vendorName', width: 260, align: 'left', ellipsis: true,
      // Arco merges cells through the render result's props, not onCell.
      render: (_: unknown, row: SpannedEmail) => ({
        children: <Space size={4}>
          <span>{row.vendorName}</span>
          {disabledIds.has(row.vendorId) && <Tag size="small">已停用</Tag>}
        </Space>,
        props: { rowSpan: row.vendorSpan, style: { verticalAlign: 'middle' } },
      }),
    },
    { title: '邮箱', dataIndex: 'email', width: 360, align: 'left', ellipsis: true },
    {
      title: '操作', width: 120, align: 'center', render: (_: unknown, row: VendorEmail) => actionSlots([
        <Button key="edit" type="text" size="mini" onClick={() => { form.setFieldsValue({ email: row.email }); setEditing(row) }}>编辑</Button>,
        <DangerPopconfirm key="delete" title={`删除“${row.vendorName}”的外协邮箱 ${row.email}？`} onOk={() => remove(row)}>
          <Button type="text" size="mini" status="danger">删除</Button>
        </DangerPopconfirm>,
      ], 'single'),
    },
  ]

  return <>
    {!loading && !error && withoutEmail.length > 0 && <Alert type="warning" style={{ marginBottom: 12 }}
      content={`以下厂商还没有外协邮箱，不能给它们发送外协邮件：${withoutEmail.map((vendor) => vendor.name).join('、')}`} />}
    <div className="page-toolbar responsive-toolbar outsource-settings-toolbar">
      <Space wrap>
        <Select aria-label="选择厂商" placeholder="选择厂商（ODM/OEMA）" showSearch allowClear style={{ width: 260 }} value={vendorId} disabled={adding}
          onChange={(id) => { setVendorId(id); setSuggestions([]); setSelected([]); setEmail('') }}
          filterOption={(input, option) => String((option as { props?: { children?: unknown } }).props?.children ?? '')
            .toLowerCase().includes(input.trim().toLowerCase())}
          options={activeVendors.map((vendor) => ({ label: vendor.name, value: vendor.id }))} />
        {canSuggest ? <Select key={vendorId} aria-label="邮箱" placeholder="输入或选择邮箱" style={{ width: 320 }} mode="multiple" showSearch allowClear
          disabled={adding || vendorId === undefined} maxTagCount={2} options={options} value={selected} inputValue={email}
          onInputValueChange={(value, reason) => { if (reason !== 'optionListHide') setEmail(value) }}
          onChange={(values: string[]) => { setSelected(uniqueEmails(values)); setEmail('') }}
          filterOption={(input, option) => String(option.props.value).toLowerCase().includes(input.trim().toLowerCase())} />
          : <Input aria-label="邮箱" placeholder="外协邮箱" style={{ width: 'min(280px, 100%)' }} disabled={adding || vendorId === undefined}
            value={email} maxLength={128} onChange={setEmail} onPressEnter={() => void add()} />}
        <Button type="primary" icon={<IconPlus />} loading={adding} disabled={vendorId === undefined || !pending.length || loading || error} onClick={() => void add()}>加入</Button>
      </Space>
      <Space wrap>
        <Button onClick={() => setImportOpen(true)}>导入</Button>
        <Button disabled={rows.length === 0} onClick={() => void exportAll()}>导出</Button>
      </Space>
    </div>
    {error ? <LoadError message="外协邮箱加载失败" onRetry={load} />
      : <ResizableTable<SpannedEmail> tableId="outsource-vendor-emails" className="page-table" rowKey="id" loading={loading} data={spanned}
        pagination={{ ...TABLE_PAGINATION, current: currentPage, pageSize, onChange: (next, size) => { setPage(size === pageSize ? next : 1); setPageSize(size) } }} noDataElement={loading ? <span /> : <Empty description="暂无外协邮箱" />}
        scroll={{ x: 740, y: 'var(--page-table-scroll-y)' }} columns={columns} />}
    <Modal className="form-dialog" title={editing ? `编辑外协邮箱 · ${editing.vendorName}` : '编辑外协邮箱'} visible={editing !== null}
      onOk={() => void saveEdit()} onCancel={() => { if (!saving) setEditing(null) }} confirmLoading={saving} closable={!saving} maskClosable={!saving}
      escToExit={!saving} cancelButtonProps={{ disabled: saving }} okText="保存" cancelText="取消" unmountOnExit>
      <Form form={form} layout="vertical" disabled={saving} onSubmit={() => void saveEdit()}>
        <Form.Item field="email" label="邮箱" rules={[{ required: true, message: '请输入邮箱' }, { type: 'email', message: '邮箱格式不正确' }]}>
          <Input autoFocus maxLength={128} />
        </Form.Item>
        <EnterSubmit />
      </Form>
    </Modal>
    <ExcelImportDialog<ImportPayload> visible={importOpen} title="导入外协邮箱" templateName="外协邮箱导入模板.xlsx"
      requiredHeaders={IMPORT_HEADERS} templateSheets={WORKBOOK} keyTitle="邮箱" maxRows={500}
      notice={<>按厂商名称新增外协邮箱，一行一个邮箱；厂商须已在“外协管理设定”中启用。厂商已有的邮箱和文件内重复的邮箱会跳过，不会覆盖；每家厂商最多 {MAXIMUM_PER_VENDOR} 个。最多 500 行。</>}
      prepare={prepareImport} commit={commitImport}
      onImported={() => { void load() }} onClose={() => setImportOpen(false)} />
  </>
}
