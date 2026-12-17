import { useEffect, useRef, useState } from 'react'
import { Alert, Checkbox, Message, Modal, Select, Spin } from '@arco-design/web-react'
import http from '../../../api/client'
import { requestErrorMessage } from '../../../api/requestError'
import type { EmptyResponse, OutsourceVendorScopeResponse, OutsourceVendorScopeUpdate } from '../../../api/generated/api-types'
import type { UserRow } from './shared'

export default function VendorScopeDialog({ user, onClose }: { user: UserRow; onClose: () => void }) {
  const [data, setData] = useState<OutsourceVendorScopeResponse>()
  const [error, setError] = useState('')
  const [saving, setSaving] = useState(false)
  const inFlight = useRef(false)
  useEffect(() => {
    const controller = new AbortController()
    http.get<OutsourceVendorScopeResponse>(`/admin/users/${user.id}/vendor-scope`, { signal: controller.signal })
      .then(response => { if (!controller.signal.aborted) setData(response.data) })
      .catch(err => { if (!controller.signal.aborted) setError(requestErrorMessage(err, '厂商范围加载失败')) })
    return () => controller.abort()
  }, [user.id])

  async function save() {
    if (!data || inFlight.current) return
    inFlight.current = true
    setSaving(true)
    try {
      await http.put<EmptyResponse>(`/admin/users/${user.id}/vendor-scope`, { expectedVersion: data.version, all: data.all,
        vendorIds: data.all ? [] : data.vendorIds } satisfies OutsourceVendorScopeUpdate)
      Message.success('厂商范围已保存')
      onClose()
    } catch (err) {
      setError(requestErrorMessage(err, '保存失败，请重新打开后核对'))
    } finally {
      inFlight.current = false
      setSaving(false)
    }
  }

  return <Modal visible title={`外发工令厂商范围 · ${user.realName}`} onCancel={() => { if (!saving) onClose() }}
    onOk={() => void save()} confirmLoading={saving} okButtonProps={{ disabled: !data || !!error }}>
    {error && <Alert type="error" content={error} />}
    {!data && !error && <Spin />}
    {data && <>
      <Checkbox disabled={!data.canGrantAll || saving} checked={data.all}
        onChange={all => setData({ ...data, all })}>全部厂商（包括以后新增的厂商）</Checkbox>
      {!data.all && <Select mode="multiple" showSearch allowClear disabled={saving} style={{ marginTop: 12 }}
        placeholder="未选择时不可查看任何厂商" value={data.vendorIds}
        onChange={(vendorIds: number[]) => setData({ ...data, vendorIds })}
        options={data.vendors.map(v => ({ label: v.name + (v.status === 'ACTIVE' ? '' : '（已停用）'), value: v.id }))} />}
      <p>范围适用于外发工令、联络表和外发邮件。传递单按独立权限判断。</p>
    </>}
  </Modal>
}
