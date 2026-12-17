import { useCallback, useState } from 'react'
import { Card, Empty, Select, Space, Spin } from '@arco-design/web-react'
import { requestErrorMessage } from '../../api/requestError'
import LoadError from '../../components/LoadError'
import StatusTag from '../../components/StatusTag'
import { useLoadEffect } from '../../oem/useLoadEffect'
import { useUrlOptional } from '../../hooks/useUrlStates'
import { useAuth } from '../../store/auth'
import { OUTSOURCE_PERMISSIONS } from '../outsourceNavigation'
import { confirmUnsavedLeave } from '../../components/unsavedChanges'
import ContactSheetPanel from './ContactSheetPanel'
import { sheetApi } from './sheetApi'

type VendorOption = Awaited<ReturnType<typeof sheetApi.vendors>>[number]

/** 没有厂商目录权限、有联络表查看权限的人看对接联络表的地方；有目录权限的人在「外协管理设定」里看。 */
export default function ContactSheetPage() {
  const canManage = useAuth((state) => state.permissions.includes(OUTSOURCE_PERMISSIONS.contactManage))
  const [vendors, setVendors] = useState<VendorOption[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [vendorRaw, setVendorRaw] = useUrlOptional('vendor')

  const load = useCallback(async () => {
    setLoading(true)
    try {
      setVendors(await sheetApi.vendors())
      setError('')
    } catch (failure) {
      setError(requestErrorMessage(failure, '厂商列表加载失败，请重试'))
    } finally {
      setLoading(false)
    }
  }, [])
  useLoadEffect(load)

  const shown = vendors.filter((vendor) => vendor.status === 'ACTIVE' || String(vendor.id) === vendorRaw)
  const selected = shown.find((vendor) => String(vendor.id) === vendorRaw) ?? shown[0] ?? null

  return (
    <Card className="page-card page-card--table">
      <h1 className="visually-hidden">对接联络表</h1>
      {error ? <LoadError message={error} onRetry={() => void load()} /> : loading ? <Spin /> : !selected ? <Empty description="暂无厂商" /> : <>
        <Space className="page-toolbar">
          <Select showSearch aria-label="厂商" style={{ width: 260 }} value={selected.id}
            filterOption={(input, option) => String(option?.props?.children ?? '').toLowerCase().includes(input.toLowerCase())}
            onChange={(id: number) => confirmUnsavedLeave(() => setVendorRaw(String(id)))}>
            {shown.map((vendor) => <Select.Option key={vendor.id} value={vendor.id}>{vendor.name}</Select.Option>)}
          </Select>
          {selected.status !== 'ACTIVE' && <StatusTag status={selected.status} />}
        </Space>
        <ContactSheetPanel key={`${selected.id}-${canManage}`} vendorId={selected.id} vendorName={selected.name} canManage={canManage} embedded />
      </>}
    </Card>
  )
}
