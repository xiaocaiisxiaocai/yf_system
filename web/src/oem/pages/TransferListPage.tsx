import { useEllipsisTitle } from '../../components/useEllipsisTitle'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Alert, Button, Card, Checkbox, Empty, Form, Input, Message, Modal, Radio, Select, Space, Spin, Table, Tabs, Tooltip, TreeSelect, Typography } from '@arco-design/web-react'
import { IconDownload, IconEye, IconSearch, IconUpload } from '@arco-design/web-react/icon'
import { Link, useNavigate } from 'react-router-dom'
import { useUrlFlag, useUrlNumber, useUrlOneOf, useUrlOptional, useUrlString } from '../../hooks/useUrlStates'
import ResponsiveFilters from '../../components/ResponsiveFilters'
import { fmtSize, fmtTime } from '../../api/types'
import { oemRequestError } from '../api/requestError'
import type { DepartmentNode, TransferFile, TransferSummary } from '../api/types'
import { downloadOemFile } from '../components/downloadOemFile'
import OemFilePreview from '../components/OemFilePreview'
import { OEM_PREVIEW_MAX_BYTES, oemPreviewKind } from '../components/oemPreview'
import BackgroundUploadChip, { type BackgroundUploadItem } from '../../components/BackgroundUploadChip'
import { pasteWorkOrders, splitWorkOrderNos } from '../workOrderNos'
import OemUploader, { type OemUploaderHandle } from '../components/OemUploader'
import { actionSlots } from '../../components/ActionSlots'
import RecipientChoiceSelect from '../components/RecipientChoiceSelect'
import { useRecipientChoices } from '../components/useRecipientChoices'
import { ApprovalTag, LifecycleTag, ValidationTag } from '../components/StatusTags'
import { LIFECYCLE_OPTIONS, transferClosedNotice } from '../components/statusLabels'
import Counterpart from '../components/Counterpart'
import { useCan, useOem } from '../OemContext'
import { ColumnResizeProvider } from '../../components/columnResize'
import { type ColumnLayoutSpec } from '../../components/tableColumnLayout'
import { useAdjustableColumns } from '../../components/useAdjustableColumns'
import EnterSubmit from '../../components/EnterSubmit'
import { confirmDiscard } from '../../hooks/useDiscardGuard'
import { useClampPage } from '../../hooks/useClampPage'
import ResizableTable from '../../components/ResizableTable'
import { SmartRangePicker } from '../../components/SmartDatePicker'
import { DEFAULT_PAGE_SIZE, TABLE_PAGINATION } from '../../components/tablePagination'

const OEM_TRANSFER_COLUMNS: readonly ColumnLayoutSpec[] = [
  { key: 'title', title: '文件', defaultWidth: 240, minWidth: 140, locked: true },
  { key: 'workOrderNo', title: '工令', defaultWidth: 110, minWidth: 80 },
  // 往来对象：内部看到厂商名称，厂商门户看到“SAA”；箭头和动词表示发出或收到。
  { key: 'counterpart', title: '往来厂商', defaultWidth: 240, minWidth: 140 },
  { key: 'sender', title: '发送人', defaultWidth: 104, minWidth: 88 },
  { key: 'status', title: '状态', defaultWidth: 180, minWidth: 140 },
  { key: 'files', title: '附件', defaultWidth: 120, minWidth: 96 },
  { key: 'purgeDueAt', title: '到期时间', defaultWidth: 170, minWidth: 140 },
  { key: 'sentAt', title: '提交时间', defaultWidth: 170, minWidth: 140 },
  { key: 'actions', title: '操作', defaultWidth: 176, minWidth: 160, locked: true },
]
// 厂商门户里往来对象总是“SAA”，列名不写“厂商”。
const PORTAL_TRANSFER_COLUMNS: readonly ColumnLayoutSpec[] = OEM_TRANSFER_COLUMNS
  .map((spec) => spec.key === 'counterpart' ? { ...spec, title: '往来' } : spec)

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

function CreateTransferModal({ visible, onClose }: { visible: boolean; onClose: () => void }) {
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

const canPreview = (file: TransferFile) => file.previewable && Boolean(oemPreviewKind(file.ext)) && file.sizeBytes <= OEM_PREVIEW_MAX_BYTES

/** Lists a transfer's readable files when there is more than one: each previews or starts its own browser download. */
function DownloadPicker({ title, files, onPreview, onClose }: {
  title: string; files: TransferFile[]; onPreview: (file: TransferFile) => void; onClose: () => void
}) {
  const { api } = useOem()
  const [busyId, setBusyId] = useState<number | null>(null)
  const download = async (file: TransferFile) => {
    setBusyId(file.id)
    try {
      await downloadOemFile(api, file.id)
    } catch {
      // The HTTP client already shows the reason.
    } finally {
      setBusyId(null)
    }
  }
  return (
    <Modal title={title} visible footer={null} onCancel={onClose} unmountOnExit style={{ width: 640 }}>
      <ResizableTable<TransferFile>
        tableId="oem-download-picker"
        growKey="name"
        rowKey="id"
        size="small"
        pagination={false}
        data={files}
        columns={[
          { key: 'name', title: '文件名', dataIndex: 'originalName', align: 'left' as const, ellipsis: true },
          { key: 'size', title: '大小', width: 96, render: (_: unknown, file: TransferFile) => fmtSize(file.sizeBytes) },
          {
            key: 'actions', title: '操作', width: 176,
            render: (_: unknown, file: TransferFile) => actionSlots([
              canPreview(file) && (
                <Button key="preview" size="mini" icon={<IconEye />} aria-label={`预览 ${file.originalName}`} onClick={() => onPreview(file)}>预览</Button>
              ),
              file.downloadable && <Button key="download" size="mini" icon={<IconDownload />} aria-label={`下载 ${file.originalName}`}
                loading={busyId === file.id} disabled={busyId !== null && busyId !== file.id}
                onClick={() => void download(file)}>下载</Button>,
            ], 'oem-file'),
          },
        ]}
      />
    </Modal>
  )
}

/** 日期选择器给出本地日期（YYYY-MM-DD）；转成本地当天 0 点的时刻，止日取次日 0 点（不含）。 */
function dayStart(day: string, offsetDays = 0) {
  const date = new Date(`${day}T00:00:00`)
  date.setDate(date.getDate() + offsetDays)
  return date.toISOString()
}

// 停用的组织仍可选（用于查历史），但要标出来，和组织架构页的“停用”一致。
function organizationTree(nodes: DepartmentNode[]): { key: string; value: string; title: string; children: ReturnType<typeof organizationTree> }[] {
  return nodes.map(node => ({
    key: String(node.id),
    value: String(node.id),
    title: node.status === 'DISABLED' ? `${node.name}（已停用）` : node.name,
    children: organizationTree(node.children),
  }))
}

function hasDepartment(nodes: DepartmentNode[], id: number): boolean {
  return nodes.some(node => node.id === id || hasDepartment(node.children, id))
}

const EMPTY_SELECTION: (string | number)[] = []
// Arco 自动加在最左边的勾选列宽度，要计入表格总宽，否则中等屏幕会多出横向滚动条。
const SELECTION_COLUMN_WIDTH = 40

export default function TransferListPage() {
  const { api, realm, base, queryScope, userId } = useOem()
  const can = useCan()
  const navigate = useNavigate()
  // 筛选和页码都放在网址里：刷新或从详情返回后保持原样。
  const [page, setPage] = useUrlNumber('page', 1)
  const [pageSize, setPageSize] = useUrlNumber('pageSize', DEFAULT_PAGE_SIZE)
  const [direction, setDirection] = useUrlString('direction')
  // 厂商页签使用 ?companyId=，刷新或直接打开地址时保留筛选。
  const [companyRaw, setCompanyRaw] = useUrlOptional('companyId')
  const companyParam = Number(companyRaw)
  const companyId = realm === 'internal' && Number.isSafeInteger(companyParam) && companyParam > 0 ? companyParam : undefined
  const [departmentRaw, setDepartmentRaw] = useUrlOptional('departmentId')
  const departmentParam = Number(departmentRaw)
  const departmentId = realm === 'internal' && Number.isSafeInteger(departmentParam) && departmentParam > 0 ? departmentParam : undefined
  const changeDepartment = (value: string | undefined) => {
    setDepartmentRaw(value)
    setPage(1)
  }
  const changeCompany = (value: number | undefined) => {
    setCompanyRaw(value ? String(value) : undefined)
    setPage(1)
  }
  const [status, setStatus] = useUrlOptional('status')
  const [keyword, setKeyword] = useUrlString('q')
  const [searchText, setSearchText] = useState(keyword)
  const [mine, setMine] = useUrlFlag('mine')
  const [toMe, setToMe] = useUrlFlag('toMe')
  const [scope, setScope] = useUrlOneOf('scope', ['latest', 'purged'] as const)
  const [sender, setSender] = useUrlString('sender')
  const [senderDraft, setSenderDraft] = useState(sender)
  const [sentFrom, setSentFrom] = useUrlOptional('from')
  const [sentTo, setSentTo] = useUrlOptional('to')
  const sentRange = useMemo<[string, string] | undefined>(() => (sentFrom && sentTo ? [sentFrom, sentTo] : undefined), [sentFrom, sentTo])
  const setSentRange = (value: [string, string] | undefined) => { setSentFrom(value?.[0]); setSentTo(value?.[1]) }
  const hasActiveFilters = Boolean(direction || status || keyword || searchText || departmentId || sentRange || mine || toMe || sender)
  const resetFilters = () => {
    setDirection('')
    setStatus(undefined)
    setSearchText('')
    setKeyword('')
    if (departmentId) changeDepartment(undefined)
    setSentRange(undefined)
    setMine(false)
    setToMe(false)
    setSenderDraft('')
    setSender('')
    setPage(1)
  }
  const [creating, setCreating] = useState(false)
  const [downloadingId, setDownloadingId] = useState<number | null>(null)
  const [busyAction, setBusyAction] = useState<'download' | 'preview'>('download')
  // 勾选只跨页保留；换了筛选条件后，上一个视图里的行不再可见，也不该被批量下载带上，
  // 所以勾选记着它属于哪一组筛选条件，条件变了就视为空。
  const filterKey = JSON.stringify([scope, direction, status, keyword, mine, toMe, companyId, sender, sentRange, departmentId])
  const [selection, setSelection] = useState<{ key: string; ids: (string | number)[] }>({ key: '', ids: [] })
  const selectedIds = selection.key === filterKey ? selection.ids : EMPTY_SELECTION
  const setSelectedIds = (ids: (string | number)[]) => setSelection({ key: filterKey, ids })
  const [batching, setBatching] = useState(false)
  const [batchProgress, setBatchProgress] = useState('')
  const [picking, setPicking] = useState<{ title: string; files: TransferFile[] } | null>(null)
  const [previewing, setPreviewing] = useState<TransferFile | null>(null)
  const tableHostRef = useRef<HTMLDivElement>(null)
  useEllipsisTitle(tableHostRef)

  const transfers = useQuery({
    queryKey: ['oem', ...queryScope, 'transfers', { page, pageSize, direction, status, keyword, mine, toMe, companyId, scope, sender, sentRange, departmentId }],
    queryFn: () => api.listTransfers({
      page, pageSize, direction: direction || undefined, status, keyword: keyword || undefined, mine, toMe, companyId, scope,
      sender: sender || undefined,
      departmentId,
      sentFrom: sentRange ? dayStart(sentRange[0]) : undefined,
      sentTo: sentRange ? dayStart(sentRange[1], 1) : undefined,
    }),
  })
  const companyOptions = useQuery({
    queryKey: ['oem', ...queryScope, 'company-options'],
    queryFn: () => api.companyOptions(),
    enabled: realm === 'internal',
    retry: false,
  })
  const departments = useQuery({
    queryKey: ['oem', ...queryScope, 'department-options'],
    queryFn: () => api.departments(),
    enabled: realm === 'internal',
    retry: false,
  })
  // 地址里的组织已不存在时补一个说明项，避免下拉框只显示一串编号（列表此时为空）。
  const departmentOptions = useMemo(() => {
    const tree = organizationTree(departments.data ?? [])
    if (!departmentId || !departments.data || hasDepartment(departments.data, departmentId)) return tree
    return [...tree, { key: String(departmentId), value: String(departmentId), title: `组织 #${departmentId}（已不存在）`, children: [] }]
  }, [departments.data, departmentId])
  const rows: TransferSummary[] = transfers.data?.list ?? []
  // 删除、筛选后总页数变少时退回最后一页，避免停在空白页上。
  useClampPage(page, pageSize, setPage, transfers.isSuccess ? transfers.data : undefined)
  // 选项只含启用的厂商；地址指定已停用厂商时，从列表补上厂商名。
  const companyFilterOptions = useMemo(() => {
    const options = companyOptions.data ?? []
    if (!companyId || options.some((company) => company.id === companyId)) return options
    const name = transfers.data?.list.find((row) => row.companyId === companyId)?.companyName ?? `厂商 #${companyId}`
    return [...options, { id: companyId, name, canReceive: false }]
  }, [companyId, companyOptions.data, transfers.data])
  const total = transfers.data?.total ?? 0
  // The row count can be stale; the detail's per-file flags decide what is offered. One file acts at once;
  // several open a picker with preview and download per file.
  const openRow = useCallback(async (row: TransferSummary, action: 'download' | 'preview') => {
    setBusyAction(action)
    setDownloadingId(row.id)
    try {
      const detail = await api.transfer(row.id)
      const files = detail.files.filter((file) => file.downloadable || canPreview(file))
      if (!files.some((file) => action === 'download' ? file.downloadable : canPreview(file))) {
        Message.warning(action === 'download' ? '文件已不可下载' : '文件已不可预览')
        void transfers.refetch()
      } else if (files.length > 1) {
        setPicking({ title: detail.summary.title, files })
      } else if (action === 'download') {
        await downloadOemFile(api, files[0].id)
      } else {
        setPreviewing(files[0])
      }
    } catch {
      // The HTTP client already shows the reason.
    } finally {
      setDownloadingId(null)
    }
  }, [api, transfers])
  // Batch download: every downloadable file of the ticked transfers, one after another (a single archive of large engineering files would not fit in memory).
  const downloadSelected = useCallback(async () => {
    setBatching(true)
    try {
      const files: TransferFile[] = []
      for (const [index, id] of selectedIds.entries()) {
        setBatchProgress(`读取 ${index + 1}/${selectedIds.length}`)
        const detail = await api.transfer(Number(id))
        files.push(...detail.files.filter((file) => file.downloadable))
      }
      if (files.length === 0) {
        Message.warning('所选传递单没有可下载的文件')
        return
      }
      for (const [index, file] of files.entries()) {
        if (index > 0) await new Promise((resolve) => setTimeout(resolve, 600))
        setBatchProgress(`下载 ${index + 1}/${files.length}`)
        try {
          await downloadOemFile(api, file.id)
        } catch (error) {
          // 中途失败时说清楚已经开始了几个，免得重新下载时重复。
          if (index > 0) Message.warning(`已开始下载 ${index} 个，第 ${index + 1} 个失败，其余未下载`)
          throw error
        }
      }
      Message.success(`已开始下载 ${files.length} 个文件`)
      setSelection({ key: '', ids: [] })
    } catch {
      // The HTTP client already shows the reason.
    } finally {
      setBatching(false)
      setBatchProgress('')
    }
  }, [api, selectedIds])
  const transferColumns = useMemo(() => [
    {
      key: 'title', title: '文件', dataIndex: 'title', align: 'left' as const, ellipsis: true,
      render: (value: string, row: TransferSummary) => (
        <Link className="table-link" to={`${base}/transfers/${row.id}`} title={value} onClick={(event) => event.stopPropagation()}>{value}</Link>
      ),
    },
    { key: 'workOrderNo', title: '工令', dataIndex: 'workOrderNo', ellipsis: true, render: (value?: string | null) => value || '-' },
    {
      key: 'counterpart', title: realm === 'internal' ? '往来厂商' : '往来', align: 'left' as const,
      render: (_: unknown, row: TransferSummary) => <Counterpart direction={row.direction} companyName={row.companyName} recipientNames={row.recipientNames}
        senderName={row.sender.realm === 'internal' ? row.sender.realName : undefined} realm={realm} />,
    },
    // A vendor-sent transfer shows the contact who signed it, with the shared login in brackets (as in Robot).
    {
      key: 'sender', title: '发送人',
      render: (_: unknown, row: TransferSummary) => row.signerName ? `${row.signerName}（${row.sender.realName}）` : row.sender.realName,
      filteredValue: sender ? [sender] : [],
      filterIcon: <IconSearch />,
      filterDropdown: ({ confirm }: { confirm?: Function }) => (
        <div className="oem-sender-filter" style={{ padding: 8 }}>
          <Input.Search allowClear autoFocus aria-label="筛选发送人" placeholder="输入发送人姓名或账号" value={senderDraft} style={{ width: 200 }}
            onChange={(value) => { setSenderDraft(value); if (!value) { setSender(''); setPage(1) } }}
            onSearch={(value) => { const next = value.trim(); setSenderDraft(next); setSender(next); setPage(1); confirm?.() }}
            onClear={() => { setSenderDraft(''); setSender(''); setPage(1); confirm?.() }} />
        </div>
      ),
    },
    {
      key: 'status', title: '状态',
      render: (_: unknown, row: TransferSummary) => (
        <Space size={4} wrap>
          <LifecycleTag value={row.lifecycleStatus} />
          {row.direction === 'INTERNAL_TO_OEM' && row.lifecycleStatus === 'SEALED' && <ApprovalTag value={row.approvalStatus} />}
          {row.lifecycleStatus === 'SEALED' && row.validationSummary !== 'VALID' && <ValidationTag value={row.validationSummary} />}
        </Space>
      ),
    },
    { key: 'files', title: '附件', render: (_: unknown, row: TransferSummary) => `${row.fileCount} 个 / ${fmtSize(row.totalBytes)}` },
    { key: 'purgeDueAt', title: '到期时间', render: (_: unknown, row: TransferSummary) => (row.purgeDueAt ? fmtTime(row.purgeDueAt) : '-') },
    { key: 'sentAt', title: '提交时间', render: (_: unknown, row: TransferSummary) => (row.sentAt ? fmtTime(row.sentAt) : '-') },
    {
      key: 'actions', title: '操作', fixed: 'right' as const,
      render: (_: unknown, row: TransferSummary) => {
        const previewDisabled = row.previewableCount === 0 || (downloadingId !== null && downloadingId !== row.id)
        const previewReason = row.previewableCount === 0
          ? '当前没有可预览的文件'
          : '正在处理其他文件，请稍候'
        const downloadDisabled = row.downloadableCount === 0 || (downloadingId !== null && downloadingId !== row.id)
        const downloadReason = row.downloadableCount === 0
          ? '当前没有可下载的文件'
          : '正在处理其他文件，请稍候'
        const previewBtn = (
          <Button size="mini" icon={<IconEye />} aria-label={`预览 ${row.title}`}
            loading={downloadingId === row.id && busyAction === 'preview'} disabled={previewDisabled}
            onClick={() => void openRow(row, 'preview')}>预览</Button>
        )
        const downloadBtn = (
          <Button size="mini" icon={<IconDownload />} aria-label={`下载 ${row.title}`}
            loading={downloadingId === row.id && busyAction === 'download'}
            disabled={downloadDisabled}
            onClick={() => void openRow(row, 'download')}>下载</Button>
        )
        return (
          <div className="oem-row-actions" role="presentation" onClick={(event) => event.stopPropagation()}>
            {/* Every row shows both buttons; one that cannot be used is greyed out, so the column lines up. */}
            {actionSlots([
              <Tooltip key="preview" content={previewReason} disabled={!previewDisabled} trigger={['hover', 'click']}>{previewBtn}</Tooltip>,
              <Tooltip key="download" content={downloadReason} disabled={!downloadDisabled} trigger={['hover', 'click']}>{downloadBtn}</Tooltip>,
            ], 'oem-file')}
          </div>
        )
      },
    },
  ], [base, realm, downloadingId, busyAction, openRow, sender, senderDraft, setPage, setSender])
  const tableId = realm === 'oem' ? 'oem-portal-transfers' : 'oem-transfers'
  const columnSpecs = realm === 'internal' ? OEM_TRANSFER_COLUMNS : PORTAL_TRANSFER_COLUMNS
  const table = useAdjustableColumns(tableId, userId, columnSpecs, transferColumns, 'title', tableHostRef, true, false, SELECTION_COLUMN_WIDTH)

  return (
    <Card
      className="page-card page-card--table"
      title={<h1 className="visually-hidden">文件传递单</h1>}
    >
      {realm === 'internal' && (
        // 一个厂商一个页签；“全部”包含所有厂商（含已停用厂商的历史记录）。
        <Tabs className="oem-vendor-tabs" aria-label="往来厂商" activeTab={companyId ? String(companyId) : 'all'}
          onChange={(key) => changeCompany(key === 'all' ? undefined : Number(key))}>
          <Tabs.TabPane key="all" title="全部" />
          {companyFilterOptions.map((company) => <Tabs.TabPane key={String(company.id)} title={company.name} />)}
        </Tabs>
      )}
      <div className="oem-scope-bar">
        <Tabs className="oem-scope-tabs" type="capsule" aria-label="传递单范围" activeTab={scope}
          onChange={(key) => { setScope(key as 'latest' | 'purged'); setPage(1) }}>
          <Tabs.TabPane key="latest" title="最新" />
          <Tabs.TabPane key="purged" title="历史（已删除）" />
        </Tabs>
        {can.createTransfer && <Button type="primary" icon={<IconUpload />} onClick={() => setCreating(true)}>发送文件</Button>}
      </div>
      <div className="page-toolbar responsive-toolbar">
        <ResponsiveFilters active={hasActiveFilters} primary={(
          <Input.Search
            allowClear
            placeholder={realm === 'internal' ? '搜索文件或厂商' : '搜索传递记录'}
            style={{ width: 220 }}
            value={searchText}
            onChange={(value) => { setSearchText(value); if (!value) { setKeyword(''); setPage(1) } }}
            onSearch={(value) => { setSearchText(value); setKeyword(value); setPage(1) }}
            onClear={() => { setSearchText(''); setKeyword(''); setPage(1) }}
          />
        )}>
          {realm === 'internal' && (
            <Radio.Group type="button" value={direction} onChange={(value) => { setDirection(value); setPage(1) }}>
              <Radio value="">全部</Radio>
              <Radio value="INTERNAL_TO_OEM">SAA发出</Radio>
              <Radio value="OEM_TO_INTERNAL">ODM/OEMA 发来</Radio>
            </Radio.Group>
          )}
          <Select allowClear aria-label="状态" placeholder="状态" style={{ width: 140 }} value={status} options={LIFECYCLE_OPTIONS}
            onChange={(value) => { setStatus(value); setPage(1) }} />
          {realm === 'internal' && <TreeSelect
            allowClear showSearch aria-label="发送人组织" placeholder="发送人组织" style={{ width: 190 }}
            treeData={departmentOptions} loading={departments.isFetching}
            filterTreeNode={(input, node) => String(node.props.title ?? '').toLowerCase().includes(input.trim().toLowerCase())}
            value={departmentId ? String(departmentId) : undefined}
            onChange={changeDepartment}
          />}
          <SmartRangePicker aria-label="提交时间" style={{ width: 240 }} placeholder={['提交时间起', '提交时间止']}
            value={sentRange}
            onChange={(value) => { setSentRange(value?.length === 2 ? [value[0], value[1]] : undefined); setPage(1) }} />
          <Checkbox checked={mine} onChange={(value) => {
            setMine(value)
            if (value) setToMe(false)
            setPage(1)
          }}>只看我发送的</Checkbox>
          {realm === 'internal' && (
            <Checkbox checked={toMe} onChange={(value) => {
              setToMe(value)
              if (value) setMine(false)
              setPage(1)
            }}>只看发给我的</Checkbox>
          )}
          {hasActiveFilters && (
            <Button onClick={resetFilters}>重置筛选</Button>
          )}
        </ResponsiveFilters>
        <Space wrap>
          <Button icon={<IconDownload />} disabled={selectedIds.length === 0} loading={batching} onClick={() => void downloadSelected()}>
            {batching && batchProgress ? `批量下载 ${batchProgress}` : `批量下载${selectedIds.length > 0 ? `（${selectedIds.length}）` : ''}`}
          </Button>
        </Space>
      </div>
      {realm === 'internal' && departments.isError && (
        <Alert type="error" style={{ marginBottom: 12 }} content="发送人组织加载失败，请重试"
          action={<Button size="small" loading={departments.isFetching} onClick={() => void departments.refetch()}>重新加载组织</Button>} />
      )}
      {transfers.isError && (
        <Alert type="error" style={{ marginBottom: 12 }}
          content={oemRequestError(transfers.error, '传递单列表加载失败，请重试')}
          action={<Button size="small" loading={transfers.isFetching} onClick={() => void transfers.refetch()}>重试</Button>} />
      )}
      <ColumnResizeProvider actions={table.actions} picker={table.picker}>
        <div ref={tableHostRef} className={`${table.hostClassName} page-table-host`}>
          <Table
            className={`page-table ${table.tableClassName}`}
            rowKey="id"
            scroll={{ x: table.scrollX + SELECTION_COLUMN_WIDTH, y: 'var(--page-table-scroll-y)' }}
            loading={transfers.isPending || transfers.isFetching}
            data={rows}
            noDataElement={transfers.isPending || transfers.isFetching ? <span /> : (
              <Empty description={hasActiveFilters
                ? <Space direction="vertical" align="center"><span>没有符合筛选条件的传递单</span><Button onClick={resetFilters}>清除筛选</Button></Space>
                : '暂无传递单'} />
            )}
            columns={table.columns}
            components={table.components}
            rowSelection={{
              fixed: table.picker.entries.some((entry) => entry.pinned),
              type: 'checkbox', selectedRowKeys: selectedIds, preserveSelectedRowKeys: true, onChange: (keys) => setSelectedIds(keys),
              checkboxProps: (row) => ({ disabled: row.downloadableCount === 0 }),
              // 不能勾选的行说明原因；禁用的勾选框收不到鼠标事件，提示挂在外面一层。
              renderCell: (node, _checked, row) => row.downloadableCount === 0
                ? <Tooltip content="当前没有可下载的文件，不能批量下载" trigger={['hover', 'click']}><span className="oem-select-disabled">{node}</span></Tooltip>
                : node,
            }}
            onRow={(row) => ({
              onClick: (event) => {
                // Ticking a row's checkbox must not open its detail page.
                if ((event.target as HTMLElement).closest('.arco-table-cell-check-box, .arco-checkbox')) return
                navigate(`${base}/transfers/${row.id}`)
              },
              style: { cursor: 'pointer' },
            })}
            pagination={{ ...TABLE_PAGINATION, current: page, total, pageSize, onChange: (nextPage, nextSize) => { setPage(nextPage); setPageSize(nextSize) } }}
          />
        </div>
      </ColumnResizeProvider>
      {creating && <CreateTransferModal visible onClose={() => setCreating(false)} />}
      {picking && <DownloadPicker title={picking.title} files={picking.files} onPreview={setPreviewing} onClose={() => setPicking(null)} />}
      <OemFilePreview file={previewing} onClose={() => setPreviewing(null)} />
    </Card>
  )
}
