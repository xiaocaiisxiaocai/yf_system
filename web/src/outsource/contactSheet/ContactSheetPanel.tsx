import { useCallback, useRef, useState } from 'react'
import { Alert, Button, Message, Modal, Space, Typography } from '@arco-design/web-react'
import { requestErrorMessage } from '../../api/requestError'
import { useAuth } from '../../store/auth'
import { useLoadEffect } from '../../oem/useLoadEffect'
import ContactSheetTable, { type SheetEditor } from './ContactSheetTable'
import ContactSheetSides from './ContactSheetSides'
import { CopyDialog, CopyToDialog } from './ContactSheetDialogs'
import ContactSheetImportDialog from './sheetImport'
import { departmentsOf, draftOf, sheetApi, type VendorSheet, type VendorSheetRow } from './sheetApi'

type DialogKind = 'copy' | 'copyTo' | 'import'

/** 厂商与账号页里的「对接联络表」：每家厂商一张，格式统一，有权限的人可增删改行。 */
/** embedded：外层已有「对接联络表」页签时，不再重复写一遍标题。 */
export default function ContactSheetPanel({ vendorId, vendorName, canManage, embedded = false }: { vendorId: number; vendorName: string; canManage: boolean; embedded?: boolean }) {
  const administrator = useAuth(s => s.user?.isSystemAdmin === true)
  const canExport = useAuth(state => state.permissions.includes('outsource:contact_export') && state.permissions.includes('outsource:contact_view'))
  const [sheet, setSheet] = useState<VendorSheet | null>(null)
  const [vendors, setVendors] = useState<{ id: number; name: string }[]>([])
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(true)
  const [dialog, setDialog] = useState<DialogKind | null>(null)
  const [busy, setBusy] = useState(false)
  /** 联络表编辑中：导入、复制到其他厂商会整表改写，先保存或取消再用。 */
  const [editing, setEditing] = useState(false)
  /** 编辑中按草稿计数（删行、加行立即反映），退出编辑后回到已保存的数量。 */
  const [draftRowCount, setDraftRowCount] = useState<number | null>(null)
  const latest = useRef(0)

  const load = useCallback(async () => {
    const ticket = ++latest.current
    setLoading(true)
    try {
      const next = await sheetApi.get(vendorId)
      if (ticket !== latest.current) return
      setSheet(next)
      setError('')
    } catch (failure) {
      if (ticket === latest.current) setError(requestErrorMessage(failure, '对接联络表加载失败，请重试'))
    } finally {
      if (ticket === latest.current) setLoading(false)
    }
  }, [vendorId])
  const loadVendors = useCallback(async () => {
    if (!canManage) return
    try { setVendors(await sheetApi.vendors()) } catch { /* 请求层已提示；列表为空时复制对话框无可选厂商 */ }
  }, [canManage])
  useLoadEffect(load)
  useLoadEffect(loadVendors)

  const afterChange = async () => { setDialog(null); await load() }
  const run = async (task: () => Promise<unknown>, done?: string) => {
    if (busy) return
    setBusy(true)
    try { await task(); if (done) Message.success(done); await load() } catch { await load() } finally { setBusy(false) }
  }
  const departments = departmentsOf(sheet)
  const canCopyTo = canManage && departments?.some(item => item.canManage) === true
  const rows = sheet?.rows ?? []
  const projectCount = departments ? departments.reduce((count, item) => count + item.rows.length, 0) : rows.length
  const move = (index: number, delta: number) => {
    const ids = rows.map((r) => r.id)
    const target = index + delta
    if (target < 0 || target >= ids.length) return
    ;[ids[index], ids[target]] = [ids[target], ids[index]]
    void run(() => sheetApi.reorder(vendorId, ids))
  }
  const confirmDelete = (row: VendorSheetRow) => Modal.confirm({
    title: `删除项目「${row.project}」`, content: '只删除这一行；人员库里的人员不受影响。', okText: '删除', okButtonProps: { status: 'danger' },
    onOk: () => run(() => sheetApi.deleteRow(vendorId, row), '已删除'),
  })

  /** 表格里的修改：成功后直接用返回的整张表刷新；失败时（请求层已提示）重新读取，丢掉本地的旧版本。 */
  const saveSheet = async (task: () => Promise<VendorSheet>) => {
    setBusy(true)
    try { setSheet(await task()); setError('') } catch { await load() } finally { setBusy(false) }
  }
  const editor: SheetEditor<VendorSheetRow> | undefined = canManage && sheet ? {
    saveCells: (edits) => saveSheet(() => sheetApi.applyCells(vendorId, edits)),
    addRow: (project) => run(() => sheetApi.createRow(vendorId, draftOf(project))),
    addRows: async (projects) => {
      setBusy(true)
      try {
        for (const project of projects) await sheetApi.createRow(vendorId, draftOf(project))
        const next = await sheetApi.get(vendorId)
        setSheet(next)
        return next.rows
      } catch { await load(); return null } finally { setBusy(false) }
    },
    saveHeaderNote: (text) => saveSheet(() => sheetApi.saveHeaderNote(vendorId, text, sheet.version)),
    saveVendorHeaderNote: (text) => saveSheet(() => sheetApi.saveHeaderNote(vendorId, text, sheet.version, true)),
    deleteRows: (targets) => new Promise<void>((resolve) => {
      Modal.confirm({
        title: `删除 ${targets.length} 个项目`, content: `将删除：${targets.map((row) => row.project).join('、')}。人员库里的人员不受影响。`, okText: '删除', okButtonProps: { status: 'danger' },
        onOk: async () => { await run(async () => { for (const row of targets) await sheetApi.deleteRow(vendorId, row) }, '已删除'); resolve() },
        onCancel: () => resolve(),
      })
    }),
    rowItems: (row, index) => [
      { key: 'duplicate', label: '复制此行', disabled: busy, run: () => void run(() => sheetApi.duplicateRow(vendorId, row.id), '已复制') },
      { key: 'up', label: '上移', disabled: busy || index === 0, run: () => move(index, -1) },
      { key: 'down', label: '下移', disabled: busy || index === rows.length - 1, run: () => move(index, 1) },
      { key: 'delete', label: '删除此行', danger: true, disabled: busy, run: () => confirmDelete(row) },
      ...(administrator ? [{ key: 'copy', label: '从其他厂商复制…', run: () => setDialog('copy') }] : []),
    ],
  } : undefined

  return (
    <section className="oem-subpanel" aria-label="对接联络表">
      <div className="oem-subpanel-head">
        <div className="oem-subpanel-title">
          {!embedded && <h3>对接联络表</h3>}
          <Typography.Text type="secondary">共 {draftRowCount ?? projectCount} 个项目</Typography.Text>
        </div>
        <Space size={8} wrap>
          {canCopyTo && <Button size="small" disabled={editing} title={editing ? '请先保存或取消编辑' : undefined} onClick={() => setDialog('copyTo')}>复制到其他厂商</Button>}
          {canManage && <Button size="small" disabled={editing} title={editing ? '请先保存或取消编辑' : undefined} onClick={() => setDialog('import')}>导入联络表</Button>}
          {canExport && <Button size="small" onClick={() => void sheetApi.exportSheet(vendorId, vendorName).catch(() => undefined)}>导出联络表</Button>}
        </Space>
      </div>
      <div className="oem-subpanel-body">
        {error && <Alert type="error" style={{ marginBottom: 12 }} content={error} action={<Button size="small" loading={loading} onClick={() => void load()}>重试</Button>} />}
        {sheet && departments && (
          <ContactSheetSides vendorId={vendorId} vendorName={vendorName} departments={departments} sheetVersion={sheet.version} canManage={canManage}
            onReload={load} onSaved={(next) => { setSheet(next); setError('') }} onEditingChange={setEditing} onDraftRowCountChange={setDraftRowCount} />
        )}
        {sheet && !departments && (
          <ContactSheetTable rows={rows} headerNote={sheet.headerNote} vendorHeaderNote={sheet.vendorHeaderNote} vendorName={vendorName}
            editor={editor}
          />
        )}
      </div>
      {dialog === 'import' && <ContactSheetImportDialog vendorId={vendorId} onClose={() => setDialog(null)} onImported={() => { void load() }} />}
      {dialog === 'copy' && canManage && administrator && <CopyDialog vendorId={vendorId} vendors={vendors} onClose={() => setDialog(null)} onSaved={afterChange} />}
      {dialog === 'copyTo' && canCopyTo && <CopyToDialog key={String(administrator)} canReplace={administrator} vendorId={vendorId} vendors={vendors} onClose={() => setDialog(null)} onSaved={afterChange} />}
    </section>
  )
}
