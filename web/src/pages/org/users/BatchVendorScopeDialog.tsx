import { useEffect, useRef, useState } from 'react'
import { Alert, Button, Message, Modal, Radio, Select, Spin } from '@arco-design/web-react'
import http from '../../../api/client'
import { requestErrorMessage } from '../../../api/requestError'
import type { EmptyResponse, OutsourceVendorScopeBatchResponse, OutsourceVendorScopeBatchUpdate } from '../../../api/generated/api-types'

type Mode = 'all' | 'selected' | 'none'

export default function BatchVendorScopeDialog({ userIds, onClose, onSaved }: {
  userIds: readonly number[]
  onClose: () => void
  onSaved: () => void
}) {
  const [data, setData] = useState<OutsourceVendorScopeBatchResponse>()
  const [mode, setMode] = useState<Mode>()
  const [vendorIds, setVendorIds] = useState<number[]>([])
  const [attempt, setAttempt] = useState(0)
  const [error, setError] = useState('')
  const [confirming, setConfirming] = useState(false)
  const [saving, setSaving] = useState(false)
  const inFlight = useRef(false)

  useEffect(() => {
    const controller = new AbortController()
    http.post<OutsourceVendorScopeBatchResponse>('/admin/users/vendor-scope/batch/preview', { userIds }, { signal: controller.signal })
      .then(({ data: preview }) => { if (!controller.signal.aborted) setData(preview) })
      .catch(err => { if (!controller.signal.aborted) setError(requestErrorMessage(err, '无法核对所选账号的厂商范围')) })
    return () => controller.abort()
  }, [attempt, userIds])

  const ready = !!data && !error && !!mode && (mode !== 'selected' || vendorIds.length > 0) && (mode !== 'all' || data.canGrantAll)
  const options = data?.vendors.map(vendor => ({
    label: vendor.name + (vendor.status === 'ACTIVE' ? '' : '（已停用）'), value: vendor.id,
  })) ?? []
  const summary = mode === 'all' ? '全部厂商，包括以后新增的厂商'
    : mode === 'none' ? '无可查看厂商'
      : options.filter(option => vendorIds.includes(option.value)).map(option => option.label).join('、')

  function reload() {
    setError('')
    setData(undefined)
    setMode(undefined)
    setVendorIds([])
    setConfirming(false)
    setAttempt(value => value + 1)
  }

  async function apply() {
    if (!data || !ready || inFlight.current) return
    if (!confirming) {
      setConfirming(true)
      return
    }
    inFlight.current = true
    setSaving(true)
    try {
      await http.put<EmptyResponse>('/admin/users/vendor-scope/batch', {
        users: data.users.map(user => ({ userId: user.userId, expectedVersion: user.version })),
        all: mode === 'all', vendorIds: mode === 'selected' ? vendorIds : [],
      } satisfies OutsourceVendorScopeBatchUpdate)
      Message.success(`已设置 ${data.users.length} 个账号的厂商范围`)
      onSaved()
    } catch (err) {
      setError(requestErrorMessage(err, '保存失败，请重新核对所选账号的厂商范围'))
    } finally {
      inFlight.current = false
      setSaving(false)
    }
  }

  return <Modal visible title={confirming ? '确认覆盖厂商范围' : '批量设置厂商范围'}
    okText={confirming ? '确认覆盖' : '下一步'} cancelText={confirming ? '返回修改' : '取消'}
    closable={!saving} maskClosable={!saving} escToExit={!saving} confirmLoading={saving}
    okButtonProps={{ disabled: !ready, status: confirming && mode === 'none' ? 'danger' : undefined }}
    cancelButtonProps={{ disabled: saving }}
    onCancel={() => {
      if (inFlight.current) return
      if (confirming && !error) setConfirming(false)
      else onClose()
    }}
    onOk={() => void apply()}>
    {error && <Alert type="error" content={error} action={<Button size="small" onClick={reload}>重新核对</Button>} />}
    {!data && !error && <Spin />}
    {data && (confirming
      ? <Alert type="warning" content={<>
        <p>将覆盖 {data.users.length} 个账号原有的厂商范围。</p>
        <p style={{ overflowWrap: 'anywhere' }}>{summary}</p>
        <p>范围适用于外发工令、联络表和外发邮件。</p>
      </>} />
      : <>
        <p>已选 {data.users.length} 个账号</p>
        <Radio.Group aria-label="新厂商范围" direction="vertical" value={mode} onChange={setMode}>
          <Radio value="all" disabled={!data.canGrantAll}>全部厂商</Radio>
          <Radio value="selected">指定厂商</Radio>
          <Radio value="none">无可查看厂商</Radio>
        </Radio.Group>
        {mode === 'selected' && <Select mode="multiple" showSearch allowClear value={vendorIds}
          style={{ marginTop: 12 }} options={options} onChange={setVendorIds}
          filterOption={(input, option) => String(option.props.children).toLowerCase().includes(input.trim().toLowerCase())}
          placeholder="请选择至少一家厂商" />}
      </>)}
  </Modal>
}
