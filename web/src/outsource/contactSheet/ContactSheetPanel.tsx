import { useCallback, useRef, useState } from 'react'
import { Alert, Button, Space, Typography } from '@arco-design/web-react'
import { requestErrorMessage } from '../../api/requestError'
import { useAuth } from '../../store/auth'
import { useLoadEffect } from '../../oem/useLoadEffect'
import ContactSheetSides from './ContactSheetSides'
import { CopyToDialog } from './ContactSheetDialogs'
import ContactSheetImportDialog from './sheetImport'
import { sheetApi, type VendorSheet } from './sheetApi'

type DialogKind = 'copyTo' | 'import'

/** 厂商与账号页里的「对接联络表」：每家厂商一张，按部门分页签。embedded：外层已有「对接联络表」页签时，不再重复写一遍标题。 */
export default function ContactSheetPanel({ vendorId, vendorName, canManage, embedded = false }: { vendorId: number; vendorName: string; canManage: boolean; embedded?: boolean }) {
  const administrator = useAuth(s => s.user?.isSystemAdmin === true)
  const canExport = useAuth(state => state.permissions.includes('outsource:contact_export') && state.permissions.includes('outsource:contact_view'))
  const [sheet, setSheet] = useState<VendorSheet | null>(null)
  const [vendors, setVendors] = useState<{ id: number; name: string }[]>([])
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(true)
  const [dialog, setDialog] = useState<DialogKind | null>(null)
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
  const departments = sheet?.departments ?? []
  const canCopyTo = canManage && departments.some(item => item.canManage)
  const projectCount = departments.reduce((count, item) => count + item.rows.length, 0)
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
        {sheet && (
          <ContactSheetSides vendorId={vendorId} vendorName={vendorName} departments={departments} sheetVersion={sheet.version} canManage={canManage}
            onReload={load} onSaved={(next) => { setSheet(next); setError('') }} onEditingChange={setEditing} onDraftRowCountChange={setDraftRowCount} />
        )}
      </div>
      {dialog === 'import' && <ContactSheetImportDialog vendorId={vendorId} onClose={() => setDialog(null)} onImported={() => { void load() }} />}
      {dialog === 'copyTo' && canCopyTo && <CopyToDialog key={String(administrator)} canReplace={administrator} vendorId={vendorId} vendors={vendors} onClose={() => setDialog(null)} onSaved={afterChange} />}
    </section>
  )
}
