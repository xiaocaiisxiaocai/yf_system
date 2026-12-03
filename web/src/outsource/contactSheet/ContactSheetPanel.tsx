import { useCallback, useRef, useState } from 'react'
import { Alert, Button, Message, Modal, Space, Typography } from '@arco-design/web-react'
import { requestErrorMessage } from '../../api/requestError'
import { useLoadEffect } from '../../oem/useLoadEffect'
import ContactSheetTable, { type SheetEditor } from './ContactSheetTable'
import { CopyDialog, PeopleManagerDialog } from './ContactSheetDialogs'
import ContactSheetImportDialog from './sheetImport'
import { draftOf, sheetApi, type ContactPerson, type VendorSheet, type VendorSheetRow } from './sheetApi'

type DialogKind = 'copy' | 'people' | 'import'

/** 厂商与账号页里的「对接联络表」：每家厂商一张，格式统一，有权限的人可增删改行。 */
export default function ContactSheetPanel({ vendorId, vendorName, canManage }: { vendorId: number; vendorName: string; canManage: boolean }) {
  const [sheet, setSheet] = useState<VendorSheet | null>(null)
  const [people, setPeople] = useState<ContactPerson[]>([])
  const [vendors, setVendors] = useState<{ id: number; name: string }[]>([])
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(true)
  const [dialog, setDialog] = useState<DialogKind | null>(null)
  const [busy, setBusy] = useState(false)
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
  const loadPeople = useCallback(async () => {
    if (!canManage) return
    try {
      const result = await sheetApi.people(vendorId)
      setPeople(result.people)
      setVendors(result.vendors)
    } catch { /* 请求层已提示；选人列表为空时仍可新建 */ }
  }, [vendorId, canManage])
  useLoadEffect(load)
  useLoadEffect(loadPeople)

  const afterChange = async () => { setDialog(null); await Promise.all([load(), loadPeople()]) }
  const run = async (task: () => Promise<unknown>, done?: string) => {
    if (busy) return
    setBusy(true)
    try { await task(); if (done) Message.success(done); await load() } catch { await load() } finally { setBusy(false) }
  }
  const rows = sheet?.rows ?? []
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
    saveCells: async (edits) => { await saveSheet(() => sheetApi.applyCells(vendorId, edits)); void loadPeople() },
    saveHandoff: (text) => saveSheet(() => sheetApi.saveHandoff(vendorId, text, sheet.handoffVersion)),
    addRow: (project) => run(() => sheetApi.createRow(vendorId, { ...draftOf(), project })),
    addRows: async (projects) => {
      setBusy(true)
      try {
        for (const project of projects) await sheetApi.createRow(vendorId, { ...draftOf(), project })
        const next = await sheetApi.get(vendorId)
        setSheet(next)
        return next.rows
      } catch { await load(); return null } finally { setBusy(false) }
    },
    saveHeaderNote: (text) => saveSheet(() => sheetApi.saveHeaderNote(vendorId, text, sheet.handoffVersion)),
    rowItems: (row, index) => [
      { key: 'duplicate', label: '复制此行', disabled: busy, run: () => void run(() => sheetApi.duplicateRow(vendorId, row.id), '已复制') },
      { key: 'up', label: '上移', disabled: busy || index === 0, run: () => move(index, -1) },
      { key: 'down', label: '下移', disabled: busy || index === rows.length - 1, run: () => move(index, 1) },
      { key: 'delete', label: '删除此行', danger: true, disabled: busy, run: () => confirmDelete(row) },
      { key: 'people', label: '人员与部门…', run: () => setDialog('people') },
      { key: 'copy', label: '从其他厂商复制…', run: () => setDialog('copy') },
    ],
  } : undefined

  return (
    <section className="oem-subpanel" aria-label="对接联络表">
      <div className="oem-subpanel-head">
        <div className="oem-subpanel-title">
          <h3>对接联络表</h3>
          <Typography.Text type="secondary">共 {rows.length} 个项目</Typography.Text>
        </div>
        <Space size={8} wrap>
          {canManage && <Button size="small" onClick={() => setDialog('import')}>导入联络表</Button>}
          <Button size="small" onClick={() => void sheetApi.exportSheet(vendorId, vendorName)}>导出联络表</Button>
        </Space>
      </div>
      <div className="oem-subpanel-body">
        {error && <Alert type="error" style={{ marginBottom: 12 }} content={error} action={<Button size="small" loading={loading} onClick={() => void load()}>重试</Button>} />}
        {sheet && (
          <ContactSheetTable rows={rows} handoffText={sheet.handoffText} headerNote={sheet.headerNote} vendorName={vendorName} showInternalNote
            editor={editor}
          />
        )}
      </div>
      {dialog === 'import' && <ContactSheetImportDialog vendorId={vendorId} onClose={() => setDialog(null)} onImported={() => { void afterChange() }} />}
      {dialog === 'copy' && <CopyDialog vendorId={vendorId} vendors={vendors} onClose={() => setDialog(null)} onSaved={afterChange} />}
      {dialog === 'people' && <PeopleManagerDialog vendorId={vendorId} vendorName={vendorName} people={people}
        onChanged={async () => { await Promise.all([loadPeople(), load()]) }} onClose={() => setDialog(null)} />}
    </section>
  )
}
