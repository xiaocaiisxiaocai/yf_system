import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Button, Card, Space, Spin } from '@arco-design/web-react'
import { IconDownload } from '@arco-design/web-react/icon'
import type { ApiResponses } from '../../api/types'
import LoadError from '../../components/LoadError'
import ContactSheetSides, { type DepartmentCellEdit } from '../../outsource/contactSheet/ContactSheetSides'
import { saveBlob } from '../../utils/saveBlob'
import { useOem } from '../OemContext'

type PortalSheet = ApiResponses['GET /oem/contacts']

/** 厂商门户：查看本公司的对接联络表，其中表头说明（网址、主管等）可由厂商自行修改。 */
export default function PortalContactsPage() {
  const { api } = useOem()
  const [data, setData] = useState<PortalSheet | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(false)
  const [exporting, setExporting] = useState(false)
  const [projectError, setProjectError] = useState('')
  const savingProjects = useRef(false)
  const seqRef = useRef(0)

  const load = useCallback(async () => {
    const seq = ++seqRef.current
    setLoading(true)
    setError(false)
    try {
      const response = await api.contactMatrix()
      if (seq === seqRef.current) setData(response)
    } catch {
      if (seq === seqRef.current) setError(true)
    } finally {
      if (seq === seqRef.current) setLoading(false)
    }
  }, [api])

  useEffect(() => {
    let active = true
    void Promise.resolve().then(() => { if (active) void load() })
    return () => { active = false; seqRef.current += 1 }
  }, [load])

  // 厂商接口一次只能保存同一列的同一项目名。每组独立提交，失败后不再继续用过期的行版本。
  const saveDepartmentProjects = async (edits: DepartmentCellEdit[]) => {
    if (savingProjects.current) {
      setProjectError('正在保存上一批项目名，本次修改尚未提交，请稍后重试。')
      return
    }
    const groups = new Map<string, DepartmentCellEdit[]>()
    for (const edit of edits) {
      const key = `${edit.columnId}:${edit.text}`
      const group = groups.get(key) ?? []
      group.push(edit)
      groups.set(key, group)
    }
    savingProjects.current = true
    setProjectError('')
    let saved = 0
    try {
      for (const group of groups.values()) {
        const rows = group.map(({ rowId, expectedVersion }) => ({ rowId, expectedVersion }))
        const next = await api.saveContactVendorProject(rows, group[0].text, group[0].columnId)
        setData(next)
        saved += group.length
      }
    } catch {
      setProjectError(`已保存 ${saved} 行，另有 ${edits.length - saved} 行未确认保存，请核对刷新后的内容再重试。`)
      await load()
    } finally {
      savingProjects.current = false
    }
  }

  const exportExcel = async () => {
    if (exporting) return
    setExporting(true)
    try {
      const day = new Date().toLocaleDateString('sv-SE', { timeZone: 'Asia/Shanghai' }).replaceAll('-', '')
      saveBlob(await api.contactMatrixExport(), `对接联络表_${day}.xlsx`)
    } catch {
      // 请求层已提示
    } finally {
      setExporting(false)
    }
  }

  return (
    <Card className="page-card contacts-page">
      <Space style={{ marginBottom: 12 }}>
        <Button icon={<IconDownload />} loading={exporting} disabled={!data} onClick={() => void exportExcel()}>导出 Excel</Button>
      </Space>
      {error && <LoadError message="对接联络表加载失败" onRetry={() => void load()} />}
      {projectError && <Alert type="warning" content={projectError} closable onClose={() => setProjectError('')} />}
      {loading && !data && <Spin style={{ display: 'block', margin: '40px auto' }} />}
      {data && (
        <ContactSheetSides vendorName={data.vendorName} departments={data.departments} vendorMode
          onSaveVendorNote={async (departmentId, version, text) => {
            try { setData(await api.saveContactHeaderNote(text, version, departmentId)) } catch { await load() }
          }}
          onEditVendorProjects={saveDepartmentProjects} />
      )}
    </Card>
  )
}
