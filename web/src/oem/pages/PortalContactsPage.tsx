import { useCallback, useEffect, useRef, useState } from 'react'
import { Button, Card, Space, Spin } from '@arco-design/web-react'
import { IconDownload } from '@arco-design/web-react/icon'
import type { ApiResponses } from '../../api/types'
import LoadError from '../../components/LoadError'
import ContactSheetTable from '../../outsource/contactSheet/ContactSheetTable'
import { saveBlob } from '../../utils/saveBlob'
import { useOem } from '../OemContext'

type PortalSheet = ApiResponses['GET /oem/contacts']

/** 厂商门户：只读查看本公司的对接联络表。 */
export default function PortalContactsPage() {
  const { api } = useOem()
  const [data, setData] = useState<PortalSheet | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(false)
  const [exporting, setExporting] = useState(false)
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
      {loading && !data && <Spin style={{ display: 'block', margin: '40px auto' }} />}
      {data && <ContactSheetTable rows={data.rows} handoffText={data.handoffText} headerNote={data.headerNote} vendorName={data.vendorName} />}
    </Card>
  )
}
