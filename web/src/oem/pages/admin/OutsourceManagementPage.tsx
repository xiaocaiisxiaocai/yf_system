import { Card, Tabs } from '@arco-design/web-react'
import { Navigate, useSearchParams } from 'react-router-dom'
import { OUTSOURCE_PERMISSIONS } from '../../../outsource/outsourceNavigation'
import OutsourceTypesTab from '../../../outsource/pages/OutsourceTypesTab'
import OutsourceVendorEmailsTab from '../../../outsource/pages/OutsourceVendorEmailsTab'
import { useAuth } from '../../../store/auth'
import { OEM_DIRECTORY_PERMISSIONS } from '../../oemNavigation'
import CompaniesPage from './CompaniesPage'

export default function OutsourceManagementPage() {
  const permissions = useAuth((state) => state.permissions)
  const [params, setParams] = useSearchParams()
  const paramsFor = (key: string) => {
    const next = new URLSearchParams(params)
    next.set('tab', key)
    return next
  }
  const tabs = [
    {
      key: 'companies', title: '厂商与账号', content: <CompaniesPage />,
      visible: OEM_DIRECTORY_PERMISSIONS.some((code) => permissions.includes(code)),
    },
    {
      key: 'types', title: '外发类型', content: <OutsourceTypesTab onAddVendors={() => setParams(paramsFor('companies'), { replace: true })} />,
      visible: permissions.includes(OUTSOURCE_PERMISSIONS.settings),
    },
    {
      // Moved here from 外发工令设定 (2026-12-16); same permissions as before.
      key: 'emails', title: '外协邮箱', content: <OutsourceVendorEmailsTab />,
      visible: permissions.includes(OUTSOURCE_PERMISSIONS.settings) && permissions.includes(OUTSOURCE_PERMISSIONS.recipientSettings),
    },
  ].filter((tab) => tab.visible)
  const active = tabs.find((tab) => tab.key === params.get('tab')) ?? tabs[0]
  if (!active) return null

  if (params.get('tab') !== active.key) {
    return <Navigate to={{ search: paramsFor(active.key).toString() }} replace />
  }

  return (
    <Card className="page-card page-card--table">
      <h1 className="visually-hidden">外协管理设定</h1>
      <Tabs className="outsource-management-tabs" activeTab={active.key}
        onChange={(key) => setParams(paramsFor(key), { replace: true })} destroyOnHide>
        {tabs.map((tab) => <Tabs.TabPane key={tab.key} title={tab.title}>{tab.content}</Tabs.TabPane>)}
      </Tabs>
    </Card>
  )
}
