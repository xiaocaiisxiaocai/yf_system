import { useCallback, useEffect, useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Alert, Button, Form, Input, Message, Modal, Select, Space, Spin, Tabs, Typography } from '@arco-design/web-react'
import { useNavigate } from 'react-router-dom'
import { oemRequestError } from '../api/requestError'
import BackgroundUploadChip, { type BackgroundUploadItem } from '../../components/BackgroundUploadChip'
import { pasteWorkOrders, splitWorkOrderNos } from '../workOrderNos'
import OemUploader, { type OemUploaderHandle } from './OemUploader'
import RecipientChoiceSelect from './RecipientChoiceSelect'
import { useRecipientChoices } from './useRecipientChoices'
import { transferClosedNotice } from './statusLabels'
import { useOem } from '../OemContext'
import EnterSubmit from '../../components/EnterSubmit'
import { confirmDiscard } from '../../hooks/useDiscardGuard'

interface WorkOrderGroup { key: string; vendorName: string; items: { id: number; workOrderNo: string }[] }

/** 一个上传区：把文件队列、数量和进度按 slot 报告给弹窗。 */
function UploadSlot({ slot, disabled, register, onCount, onProgress }: {
  slot: string
  disabled: boolean
  register: (slot: string, handle: OemUploaderHandle | null) => void
  onCount: (slot: string, count: number) => void
  onProgress: (slot: string, items: BackgroundUploadItem[]) => void
}) {
  const ref = useCallback((handle: OemUploaderHandle | null) => register(slot, handle), [register, slot])
  const queue = useCallback((count: number) => onCount(slot, count), [onCount, slot])
  const progress = useCallback((items: BackgroundUploadItem[]) => onProgress(slot, items), [onProgress, slot])
  return <OemUploader ref={ref} deferred disabled={disabled} onQueueChange={queue} onProgressChange={progress} />
}

export default function CreateTransferModal({ visible, onClose }: { visible: boolean; onClose: () => void }) {
  const { api, realm, base, queryScope } = useOem()
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const [form] = Form.useForm<{ workOrderNo?: string; oemCompanyId?: number; recipientUserIds?: number[]; signerName?: string }>()
  // 每个上传区（单厂商为 main，多厂商时每家一个 Tab）各有自己的文件队列。
  const handles = useRef(new Map<string, OemUploaderHandle>())
  const submitLocked = useRef(false)
  const [saving, setSaving] = useState(false)
  const [fileCounts, setFileCounts] = useState<Record<string, number>>({})
  const [sentSlots, setSentSlots] = useState<ReadonlySet<string>>(new Set())
  const [activeTab, setActiveTab] = useState('')
  // 发送过程中关闭弹窗不会中断：弹窗收起，上传在后台继续，右下角留入口。
  const [minimized, setMinimized] = useState(false)
  const [uploadBySlot, setUploadBySlot] = useState<Record<string, BackgroundUploadItem[]>>({})
  const [draftId, setDraftId] = useState<number | null>(null)
  const [submitError, setSubmitError] = useState<string | null>(null)
  const [retainedDraft, setRetainedDraft] = useState<number | null>(null)
  const [createOutcomeUnknown, setCreateOutcomeUnknown] = useState(false)
  const recipientChoices = useRecipientChoices()
  const choices = recipientChoices.data ?? []
  const recipientsUnavailable = realm === 'oem' && (!recipientChoices.isSuccess || choices.length === 0)

  const workOrderNo = (Form.useWatch('workOrderNo', form) ?? '').trim()
  // 多个工令用逗号分隔（中英文逗号都可以），每个工令各生成一张传递单。
  const workOrderNos = splitWorkOrderNos(workOrderNo)
  const multiple = workOrderNos.length > 1
  const workOrderTimer = useRef<number>()
  const [lookupWorkOrderNo, setLookupWorkOrderNo] = useState('')
  useEffect(() => () => window.clearTimeout(workOrderTimer.current), [])

  const [fallbackMode, setFallbackMode] = useState(false)
  const sendOptions = useQuery({
    queryKey: ['oem', ...queryScope, 'send-options'],
    queryFn: () => api.sendOptions(),
    enabled: visible,
    retry: false,
  })
  // Transition-period switch (file policy settings, one per side): the button is only offered while it is on.
  const fallbackAllowed = sendOptions.data?.allowSendWithoutWorkOrder === true

  const scheduleWorkOrderLookup = (value: string) => {
    window.clearTimeout(workOrderTimer.current)
    setLookupWorkOrderNo('')
    setFallbackMode(false)
    const next = value.trim()
    if (next) workOrderTimer.current = window.setTimeout(() => setLookupWorkOrderNo(next), 300)
  }

  const lookupReady = workOrderNo !== '' && workOrderNo === lookupWorkOrderNo
  const sendableItems = useQuery({
    queryKey: ['oem', ...queryScope, 'sendable-items', workOrderNo],
    queryFn: async ({ signal }) => {
      if (workOrderNos.length <= 1) return api.sendableItems(workOrderNos[0] ?? workOrderNo, signal)
      return (await Promise.all(workOrderNos.map((no) => api.sendableItems(no, signal)))).flat()
    },
    enabled: visible && lookupReady,
    gcTime: 0,
    retry: false,
    refetchOnReconnect: false,
  })
  const workOrdersLoading = workOrderNo !== '' && (!lookupReady || sendableItems.isPending || sendableItems.isFetching)
  const workOrders = lookupReady && !workOrdersLoading && sendableItems.isSuccess ? sendableItems.data : []
  const matchedList = workOrderNos.map((no) => workOrders.find((item) => item.workOrderNo.toLowerCase() === no.toLowerCase()))
  const matchedWorkOrder = matchedList[0]
  const matchedItems = matchedList.flatMap((item) => item ? [item] : [])
  const missingWorkOrders = multiple && !workOrdersLoading && sendableItems.isSuccess
    ? workOrderNos.filter((_, index) => !matchedList[index]) : []
  const blockedWorkOrders = multiple ? matchedList.flatMap((item) => item?.disabledReason ? [item] : []) : []
  const canUseWorkOrder = multiple
    ? lookupReady && !workOrdersLoading && sendableItems.isSuccess && missingWorkOrders.length === 0 && blockedWorkOrders.length === 0
    : Boolean(matchedWorkOrder && !matchedWorkOrder.disabledReason)
  // 不同厂商的工令按厂商分开：每家厂商一张传递单、各自上传文件，界面上分 Tab。
  const computedGroups: WorkOrderGroup[] = []
  for (const item of matchedItems) {
    let group = computedGroups.find((entry) => entry.vendorName === item.vendorName)
    if (!group) computedGroups.push(group = { key: `v:${item.vendorName}`, vendorName: item.vendorName, items: [] })
    group.items.push({ id: item.id, workOrderNo: item.workOrderNo })
  }
  const groupSignature = JSON.stringify(computedGroups)
  const lookupSettled = lookupReady && !workOrdersLoading && sendableItems.isSuccess
  const workOrderEmpty = workOrderNo === ''
  // 查询过程中保留上一次的分组，免得上传区被卸载、已选文件丢失。
  const [shown, setShown] = useState<{ signature: string; groups: WorkOrderGroup[] }>({ signature: '[]', groups: [] })
  const nextSignature = workOrderEmpty ? '[]' : lookupSettled ? groupSignature : null
  if (nextSignature !== null && nextSignature !== shown.signature) {
    setShown({ signature: nextSignature, groups: JSON.parse(nextSignature) as WorkOrderGroup[] })
  }
  const groups = shown.groups
  const tabbed = groups.length > 1
  const slots = tabbed ? groups.map((group) => group.key) : ['main']
  const registerHandle = useCallback((slot: string, handle: OemUploaderHandle | null) => {
    if (handle) handles.current.set(slot, handle)
    else handles.current.delete(slot)
  }, [])
  const reportCount = useCallback((slot: string, count: number) => {
    setFileCounts((prev) => prev[slot] === count ? prev : { ...prev, [slot]: count })
  }, [])
  const reportProgress = useCallback((slot: string, items: BackgroundUploadItem[]) => {
    setUploadBySlot((prev) => ({ ...prev, [slot]: items }))
  }, [])
  const uploadItems = slots.flatMap((slot) => uploadBySlot[slot] ?? [])
  const filesMissing = slots.some((slot) => !sentSlots.has(slot) && !((fileCounts[slot] ?? 0) > 0))
  // The work order list has nothing for this number: send without one. The company side then names the vendor
  // (as before work orders were required); a vendor always sends to its own company.
  const noWorkOrderFound = !multiple && workOrderNo !== '' && !workOrdersLoading && sendableItems.isSuccess && workOrders.length === 0
  const fallbackActive = noWorkOrderFound && fallbackAllowed && fallbackMode
  const pickVendor = fallbackActive && realm === 'internal'
  const companyOptions = useQuery({
    queryKey: ['oem', ...queryScope, 'company-options'],
    queryFn: () => api.companyOptions(),
    enabled: visible && pickVendor,
    gcTime: 0,
    retry: false,
  })
  const companies = companyOptions.data ?? []
  const chosenCompanyId = Form.useWatch('oemCompanyId', form)
  const chosenCompany = pickVendor ? companies.find((company) => company.id === chosenCompanyId) : undefined
  const canUseVendor = fallbackActive && (realm === 'oem' || Boolean(chosenCompany?.canReceive))
  const canChooseTarget = Boolean(canUseWorkOrder) || canUseVendor
  const customer = matchedWorkOrder?.customer?.trim()
  const destination = multiple ? '' : realm === 'internal' ? [matchedWorkOrder?.vendorName, customer].filter(Boolean).join(' · ') : customer

  const finish = (id: number, message: string) => {
    void queryClient.invalidateQueries({ queryKey: ['oem', ...queryScope, 'transfers'] })
    Message.success(message)
    onClose()
    navigate(`${base}/transfers/${id}`)
  }

  const leaveFinishedDraft = (current: Awaited<ReturnType<typeof api.transfer>>): boolean => {
    const message = transferClosedNotice(current.summary)
    if (!message) return false
    void queryClient.invalidateQueries({ queryKey: ['oem', ...queryScope, 'transfers'] })
    const status = current.summary.lifecycleStatus
    Message.info(message)
    onClose()
    navigate(status === 'ABANDONED' ? `${base}/transfers` : `${base}/transfers/${current.summary.id}`)
    return true
  }

  type CreateBody = Parameters<typeof api.createTransfer>[0]
  type SendOutcome = { status: 'sent'; id: number; message: string } | { status: 'left' } | { status: 'cancelled' } | { status: 'failed'; error: string }

  /** One transfer: create the draft, upload every queued file, send. Clean up failed drafts only when the current sender may delete them. */
  const sendOne = async (
    createBody: CreateBody, handle: OemUploaderHandle, leftoverDraftId: number | null, recipientUserIds?: number[], signerName?: string,
  ): Promise<SendOutcome> => {
    let createdHere: number | null = null
    try {
      let activeDraftId = leftoverDraftId
      if (activeDraftId) {
        // A leftover from a failed clean-up: if it already went through, show it; otherwise remove it and start over.
        const current = await api.transfer(activeDraftId)
        if (leaveFinishedDraft(current)) return { status: 'left' }
        if (!(await rollbackNewDraft(activeDraftId, handle))) return { status: 'failed', error: '操作失败，请稍后重试' }
        activeDraftId = null
      }
      let created
      try {
        created = await api.createTransfer(createBody)
      } catch (error) {
        const status = (error as { response?: { status?: number } })?.response?.status
        // A transport/5xx failure may have happened after the non-idempotent create committed.
        // Do not create another draft until the sender has checked the list.
        if (!status || status >= 500) setCreateOutcomeUnknown(true)
        throw error
      }
      activeDraftId = created.summary.id
      createdHere = activeDraftId
      setDraftId(activeDraftId)
      const uploaded = await handle.uploadAll(activeDraftId)
      if (uploaded !== 'done') {
        if (createdHere !== null) await rollbackNewDraft(createdHere, handle)
        // 自己取消上传不是出错：不报错，留在弹窗里让用户重新选择后再提交。
        if (uploaded === 'cancelled') return { status: 'cancelled' }
        return { status: 'failed', error: '文件上传失败，请修复失败项后重新提交。' }
      }

      // Upload merge updates the draft version. Always read the aggregate again before send.
      const latest = await api.transfer(activeDraftId)
      if (leaveFinishedDraft(latest)) return { status: 'left' }
      try {
        const submitted = recipientUserIds
          ? await api.send(activeDraftId, latest.summary.version, recipientUserIds, signerName)
          : await api.send(activeDraftId, latest.summary.version)
        const lifecycle = submitted.summary.lifecycleStatus
        if (lifecycle !== 'SEALED' && lifecycle !== 'RELEASED') {
          leaveFinishedDraft(submitted)
          return { status: 'left' }
        }
        return {
          status: 'sent',
          id: activeDraftId,
          message: lifecycle === 'RELEASED'
            ? '文件已发送'
            : realm === 'internal' ? '已提交审批，审批完成后将自动发送' : '已提交，文件处理完成后将自动发送',
        }
      } catch (error) {
        // A response can be lost after the server commits. Read state before allowing a retry,
        // so a non-draft transfer is never submitted twice.
        const checked = await api.transfer(activeDraftId)
        if (leaveFinishedDraft(checked)) return { status: 'left' }
        throw error
      }
    } catch (error) {
      const message = oemRequestError(error, '操作失败，请重试')
      if (createdHere !== null) await rollbackNewDraft(createdHere, handle)
      return { status: 'failed', error: createdHere !== null ? `${message}，请修正后重新提交` : message }
    }
  }

  const submit = async () => {
    if (submitLocked.current || createOutcomeUnknown || retainedDraft !== null || !canChooseTarget || recipientsUnavailable) return
    submitLocked.current = true
    setSaving(true)
    setSubmitError(null)
    try {
      // A vendor names the company staff to notify; when nobody can be notified it may still send (no mail).
      let recipientUserIds: number[] | undefined
      let signerName: string | undefined
      if (realm === 'oem') {
        const values = await form.validate().catch(() => null)
        if (!values) return
        recipientUserIds = values.recipientUserIds ?? []
        signerName = values.signerName
      }
      const bodyFor = (ids: number[]): CreateBody => ids.length > 1 ? { outsourceItemIds: ids } : { outsourceItemId: ids[0] }
      const jobs: { slot: string; label: string; body: CreateBody }[] = tabbed
        ? groups.map((group) => ({ slot: group.key, label: group.vendorName, body: bodyFor(group.items.map((item) => item.id)) }))
        : [{
          slot: 'main',
          label: workOrderNo,
          body: canUseWorkOrder && matchedItems.length > 0
            ? bodyFor(matchedItems.map((item) => item.id))
            : realm === 'internal' ? { oemCompanyId: chosenCompanyId } : {},
        }]
      const pending = jobs.filter((job) => !sentSlots.has(job.slot))
      const empty = pending.find((job) => !handles.current.get(job.slot)?.hasFiles())
      if (empty) {
        setActiveTab(empty.slot)
        Message.warning(tabbed ? `请先为「${empty.label}」选择要发送的文件` : '请先选择要发送的文件')
        return
      }
      const sentNow = new Set(sentSlots)
      for (const [index, job] of pending.entries()) {
        const outcome = await sendOne(job.body, handles.current.get(job.slot)!, index === 0 ? draftId : null, recipientUserIds, signerName)
        if (outcome.status === 'left') return
        if (outcome.status === 'cancelled') {
          Message.info('已取消上传，没有发送。可以重新选择文件后再提交')
          if (jobs.length > 1) setSentSlots(sentNow)
          return
        }
        if (outcome.status === 'failed') {
          setSubmitError(jobs.length === 1 ? outcome.error
            : `${sentNow.size > 0 ? `已有 ${sentNow.size} 家厂商发送成功。` : ''}「${job.label}」发送失败：${outcome.error}`)
          if (jobs.length > 1) {
            setActiveTab(job.slot)
            setSentSlots(sentNow)
            if (sentNow.size > 0) void queryClient.invalidateQueries({ queryKey: ['oem', ...queryScope, 'transfers'] })
          }
          return
        }
        if (jobs.length === 1) { finish(outcome.id, outcome.message); return }
        sentNow.add(job.slot)
        setDraftId(null)
      }
      void queryClient.invalidateQueries({ queryKey: ['oem', ...queryScope, 'transfers'] })
      Message.success(`已按 ${jobs.length} 家厂商各发送一张传递单`)
      onClose()
      navigate(`${base}/transfers`)
    } catch (error) {
      setSubmitError(oemRequestError(error, '操作失败，请重试'))
    } finally {
      submitLocked.current = false
      setSaving(false)
      setMinimized(false)
    }
  }

  /** Deletes the draft this submit created (with its uploads) and resets the local queue. False when it could not be removed. */
  const rollbackNewDraft = async (id: number, handle: OemUploaderHandle): Promise<boolean> => {
    try {
      const current = await api.transfer(id)
      if (transferClosedNotice(current.summary)) return false
      if (!current.capabilities.canDelete) {
        setRetainedDraft(id)
        void queryClient.invalidateQueries({ queryKey: ['oem', ...queryScope, 'transfers'] })
        return false
      }
      await api.deleteDraft(id, current.summary.version)
      void queryClient.invalidateQueries({ queryKey: ['oem', ...queryScope, 'transfers'] })
      handle.resetForNewDraft()
      setDraftId(null)
      return true
    } catch {
      return false
    }
  }

  const close = () => {
    if (saving) { setMinimized(true); return }
    // 已选了文件或填了内容，关闭前先确认，免得误点遮罩就全部重来。
    confirmDiscard(Object.values(fileCounts).some((count) => count > 0) || form.getTouchedFields().length > 0, () => {
      void queryClient.invalidateQueries({ queryKey: ['oem', ...queryScope, 'transfers'] })
      onClose()
    })
  }

  const actionText = realm === 'internal' ? '提交审批' : '发送文件'
  const busy = saving
  return (
    <>
    {saving && minimized && <BackgroundUploadChip title="文件后台发送中" items={uploadItems} onOpen={() => setMinimized(false)} />}
    <Modal
      title="发送文件"
      visible={visible && !(saving && minimized)}
      onCancel={close}
      onOk={submit}
      okText={actionText}
      cancelText={busy ? '转入后台' : '取消'}
      confirmLoading={saving}
      okButtonProps={{ disabled: filesMissing || createOutcomeUnknown || retainedDraft !== null || !canChooseTarget || recipientsUnavailable }}
      unmountOnExit={!busy}
    >
      <Form onSubmit={() => void submit()} form={form} layout="vertical">
        <Form.Item
          field="workOrderNo"
          label="工令"
          rules={[{ required: true, match: /\S/, message: '请输入工令号' }]}
          extra={(
            <>
              <div>多个工令用逗号“,”或“，”分隔，也可以直接粘贴 Excel 里竖着的一列。同一厂商的工令合并为一张传递单，不同厂商按厂商分开发送</div>
              {workOrderNo && <>
              {workOrdersLoading && <span role="status"><Spin size={14} /> 正在查询工令…</span>}
              {!workOrdersLoading && sendableItems.isError && (
                <Alert type="error" content={oemRequestError(sendableItems.error, '工令查询失败')}
                  action={<Button size="small" onClick={() => void sendableItems.refetch()}>重试</Button>} />
              )}
              {!workOrdersLoading && sendableItems.isSuccess && workOrders.length === 0 && (
                <div role="status" style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 8 }}>
                  <span>外发工令里没有这个工令，或该工令已完成</span>
                  {fallbackAllowed && !fallbackMode && (
                    <Button size="mini" onClick={() => setFallbackMode(true)}>
                      {realm === 'internal' ? '改为选择厂商发送' : '不选工令，直接发送'}
                    </Button>
                  )}
                  {fallbackActive && (
                    <>
                      <span>{realm === 'internal' ? '将按所选厂商发送，不关联工令' : '将直接发送给公司，不关联工令'}</span>
                      <Button size="mini" type="text" onClick={() => setFallbackMode(false)}>返回选择工令</Button>
                    </>
                  )}
                </div>
              )}
              {!multiple && workOrders.length > 0 && !matchedWorkOrder && (
                <Space wrap>
                  {workOrders.slice(0, 5).map((item) => (
                    <Button key={item.id} size="mini" onClick={() => {
                      form.setFieldValue('workOrderNo', item.workOrderNo)
                      scheduleWorkOrderLookup(item.workOrderNo)
                    }}>
                      {item.workOrderNo}
                    </Button>
                  ))}
                </Space>
              )}
              {destination && <div>{realm === 'internal' ? '发送给' : '客户'}：{destination}</div>}
              {!multiple && matchedWorkOrder?.disabledReason && (
                <Typography.Text type="error">{matchedWorkOrder.disabledReason}</Typography.Text>
              )}
              {multiple && !workOrdersLoading && sendableItems.isSuccess && (
                <>
                  {missingWorkOrders.length > 0 && (
                    <div><Typography.Text type="error">外发工令里没有这些工令，或已完成：{missingWorkOrders.join('、')}</Typography.Text></div>
                  )}
                  {blockedWorkOrders.map((item) => (
                    <div key={item.id}><Typography.Text type="error">{item.workOrderNo}：{item.disabledReason}</Typography.Text></div>
                  ))}
                  {missingWorkOrders.length === 0 && blockedWorkOrders.length === 0 && (
                    <div>{tabbed
                      ? `共 ${workOrderNos.length} 个工令，涉及 ${groups.length} 家厂商，将按厂商各生成一张传递单，请在下方分别上传文件`
                      : `共 ${workOrderNos.length} 个工令，将合并为一张传递单${groups[0] && realm === 'internal' ? `发送给 ${groups[0].vendorName}` : ''}，文件只需上传一次`}</div>
                  )}
                </>
              )}
              </>}
            </>
          )}
        >
          <Input
            aria-label="工令"
            disabled={busy || draftId !== null || sentSlots.size > 0}
            placeholder="输入工令号，多个用逗号分隔"
            onChange={scheduleWorkOrderLookup}
            onPaste={(event) => {
              const target = event.currentTarget
              const merged = pasteWorkOrders(target.value, target.selectionStart ?? target.value.length,
                target.selectionEnd ?? target.value.length, event.clipboardData.getData('text'))
              if (merged === null) return
              event.preventDefault()
              form.setFieldValue('workOrderNo', merged)
              scheduleWorkOrderLookup(merged)
            }}
          />
        </Form.Item>
        {pickVendor && (
          <Form.Item field="oemCompanyId" label="目标 ODM/OEMA 厂商" rules={[{ required: true, message: '请选择厂商' }]}>
            <Select
              showSearch
              loading={companyOptions.isPending}
              disabled={busy || draftId !== null || companyOptions.isPending || companyOptions.isError}
              placeholder="选择厂商"
              options={companies.map((company) => ({
                value: company.id,
                label: company.canReceive ? company.name : `${company.name}（${company.unavailableReason || '没有可接收的账号'}）`,
                disabled: !company.canReceive,
              }))}
              filterOption={(input, option) => String(option?.props?.children ?? '').includes(input)}
            />
          </Form.Item>
        )}
        {pickVendor && companyOptions.isError && (
          <Alert type="error" style={{ marginBottom: 12 }} content="目标 ODM/OEMA 厂商加载失败"
            action={<Button size="small" onClick={() => void companyOptions.refetch()}>重试</Button>} />
        )}
        {realm === 'oem' && recipientChoices.isPending && (
          <div role="status" style={{ marginBottom: 12 }}><Spin size={14} /> 正在加载可通知人员…</div>
        )}
        {realm === 'oem' && recipientChoices.isSuccess && (
          <Form.Item field="recipientUserIds" label="通知公司人员"
            rules={[{ required: true, type: 'array', minLength: 1, message: '请选择要通知的公司人员' }]}>
            <RecipientChoiceSelect choices={choices} disabled={busy} />
          </Form.Item>
        )}
        {realm === 'oem' && (
          <Form.Item field="signerName" label="签名" rules={[{ required: true, message: '请填写签名' }]}>
            <Input aria-label="签名" placeholder="签名（提供人姓名）" maxLength={32} disabled={busy} />
          </Form.Item>
        )}
        {realm === 'oem' && recipientChoices.isSuccess && choices.length === 0 && (
          <Alert type="warning" style={{ marginBottom: 12 }} content="没有可通知的公司人员，暂时无法发送，请联系公司管理员。" />
        )}
        {realm === 'oem' && recipientChoices.isError && (
          <Alert type="error" style={{ marginBottom: 12 }} content="可通知人员加载失败"
            action={<Button size="small" onClick={() => void recipientChoices.refetch()}>重试</Button>} />
        )}
        <Form.Item label="文件" required>
          {tabbed ? (
            <Tabs activeTab={groups.some((group) => group.key === activeTab) ? activeTab : groups[0].key} onChange={setActiveTab}>
              {groups.map((group) => (
                <Tabs.TabPane key={group.key}
                  title={`${group.vendorName}（${group.items.length}）${sentSlots.has(group.key) ? ' · 已发送' : ''}`}>
                  <div style={{ marginBottom: 8 }}>工令：{group.items.map((item) => item.workOrderNo).join('、')}</div>
                  {sentSlots.has(group.key) && <Alert type="success" style={{ marginBottom: 8 }} content="这家厂商的传递单已发送" />}
                  <UploadSlot slot={group.key} disabled={busy || sentSlots.has(group.key)}
                    register={registerHandle} onCount={reportCount} onProgress={reportProgress} />
                </Tabs.TabPane>
              ))}
            </Tabs>
          ) : (
            <UploadSlot slot="main" disabled={busy} register={registerHandle} onCount={reportCount} onProgress={reportProgress} />
          )}
        </Form.Item>
        {submitError && <Alert type="error" content={submitError} />}
        {retainedDraft !== null && (
          <Alert type="warning" style={{ marginTop: 12 }} content="没有删除草稿权限。已保留本次草稿，请打开后核对文件并继续提交。"
            action={<Button size="small" onClick={() => { onClose(); navigate(`${base}/transfers/${retainedDraft}`) }}>打开草稿</Button>} />
        )}
        {createOutcomeUnknown && (
          <Alert type="warning" style={{ marginTop: 12 }}
            content="提交结果未知。请关闭窗口并从列表确认，避免重复发送。" />
        )}
      <EnterSubmit /></Form>
    </Modal>
    </>
  )
}
