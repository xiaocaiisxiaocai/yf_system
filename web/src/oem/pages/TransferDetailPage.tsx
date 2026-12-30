import { useEllipsisTitle } from '../../components/useEllipsisTitle'
import { useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { actionSlots } from '../../components/ActionSlots'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import {
  Alert, Button, Card, Descriptions, Empty, Input, Message, Modal, Popconfirm, Popover, Result, Space, Spin, Table, Tooltip, Typography,
} from '@arco-design/web-react'
import DangerPopconfirm from '../../components/DangerPopconfirm'
import DetailBackButton from '../../components/DetailBackButton'
import { IconDownload, IconEye } from '@arco-design/web-react/icon'
import { useNavigate, useParams } from 'react-router-dom'
import { useGoBack } from '../../hooks/useGoBack'
import { downloadOemFile } from '../components/downloadOemFile'
import RecipientChoiceSelect from '../components/RecipientChoiceSelect'
import { useRecipientChoices } from '../components/useRecipientChoices'
import { fmtSize, fmtTime } from '../../api/types'
import { isVersionConflict } from '../../api/versionConflict'
import type { ApprovalInfo, ApprovalStatus, ApprovalTask, TransferDetail, TransferFile } from '../api/types'
import OemFilePreview from '../components/OemFilePreview'
import OemUploader, { type OemUploaderHandle } from '../components/OemUploader'
import { OEM_PREVIEW_MAX_BYTES, oemPreviewKind } from '../components/oemPreview'
import { ApprovalTag, FileStatusTag, LifecycleTag } from '../components/StatusTags'
import { transferClosedNotice } from '../components/statusLabels'
import Counterpart from '../components/Counterpart'
import { useCan, useOem } from '../OemContext'
import { ColumnResizeProvider } from '../../components/columnResize'
import { type ColumnLayoutSpec } from '../../components/tableColumnLayout'
import { useAdjustableColumns } from '../../components/useAdjustableColumns'

const OEM_TRANSFER_FILE_COLUMNS: readonly ColumnLayoutSpec[] = [
  { key: 'name', title: '文件名', defaultWidth: 270, minWidth: 160, maxWidth: 2400, locked: true },
  { key: 'size', title: '大小', defaultWidth: 80, minWidth: 80 },
  { key: 'status', title: '状态', defaultWidth: 140, minWidth: 100 },
  { key: 'receipt', title: '接收 / 删除', defaultWidth: 210, minWidth: 140 },
  { key: 'actions', title: '操作', defaultWidth: 210, minWidth: 120, maxWidth: 320, locked: true },
]

const OEM_APPROVAL_COLUMN: ColumnLayoutSpec = { key: 'approval', title: '审批', defaultWidth: 150, minWidth: 120, maxWidth: 320 }

function promptText(title: string, placeholder: string, initial = ''): Promise<string | null> {
  return new Promise((resolve) => {
    let text = initial
    Modal.confirm({
      title,
      content: <Input.TextArea autoFocus defaultValue={initial} placeholder={placeholder} maxLength={512} onChange={(value) => { text = value }} />,
      okButtonProps: { status: 'danger' },
      onOk: () => {
        if (!text.trim()) {
          Message.warning('请填写原因')
          return Promise.reject(new Error('empty'))
        }
        resolve(text.trim())
        return Promise.resolve()
      },
      onCancel: () => resolve(null),
    })
  })
}

/**
 * The approver's decision buttons sit in the attachment card's header (next to the files being reviewed). The approval progress is
 * the last column of the attachment table; approvers are not reassigned from here.
 */
function ApprovalPanel({ detail, onChanged, toolbarHost }: { detail: TransferDetail; onChanged: (next: TransferDetail) => void; toolbarHost: HTMLElement | null }) {
  const { api, userId, base } = useOem()
  const navigate = useNavigate()
  const approval = detail.approval as ApprovalInfo
  const [deciding, setDeciding] = useState<'approve' | 'reject' | null>(null)
  const decidingRef = useRef(false)

  const myTask = approval.nodes.flatMap((node) => node.tasks).find((task) => task.status === 'PENDING' && task.approverUserId === userId)

  /** One decision at a time; failures are already reported by the HTTP layer. */
  const decide = async (kind: 'approve' | 'reject', run: () => Promise<boolean>) => {
    if (decidingRef.current) return
    decidingRef.current = true
    setDeciding(kind)
    try {
      await run()
    } catch {
      // Reported by the request layer; the task stays pending so the approver can retry.
    } finally {
      decidingRef.current = false
      setDeciding(null)
    }
  }
  const refreshAggregate = async () => {
    const latest = await api.transfer(detail.summary.id).catch(() => null)
    if (latest) onChanged(latest)
    return latest
  }
  const approve = (task: ApprovalTask) => decide('approve', async () => {
    try {
      onChanged(await api.approve(task.id, task.version))
    } catch (error) {
      if (isVersionConflict(error)) await refreshAggregate()
      throw error
    }
    Message.success('已审批通过')
    // 处理完回到待我审批，接着处理下一条。
    navigate(`${base}/approvals?tab=inbox`)
    return true
  })
  const reject = (task: ApprovalTask) => decide('reject', async () => {
    let version = task.version
    let draft = ''
    for (;;) {
      const text = await promptText('驳回传递单', '请输入驳回原因（发送人将收到通知）', draft)
      if (!text) return false
      draft = text
      try {
        onChanged(await api.reject(task.id, version, text))
        Message.success('已驳回')
        navigate(`${base}/approvals?tab=inbox`)
        return true
      } catch (error) {
        if (!isVersionConflict(error)) throw error
        const latest = await refreshAggregate()
        const fresh = latest?.approval?.nodes.flatMap((node) => node.tasks).find((item) => item.id === task.id)
        if (fresh) version = fresh.version
      }
    }
  })
  const decisionButtons = myTask && toolbarHost ? createPortal(
    <Space size={8}>
      <Popconfirm title="确认审批通过？通过后将按流程继续发送给厂商。" okText="确认通过" onOk={() => approve(myTask)}>
        <Button type="primary" size="small" loading={deciding === 'approve'} disabled={deciding !== null}>审批通过</Button>
      </Popconfirm>
      <Button status="danger" size="small" loading={deciding === 'reject'} disabled={deciding !== null}
        onClick={() => void reject(myTask)}>驳回</Button>
    </Space>,
    toolbarHost,
  ) : null
  return (
    <>
    {decisionButtons}
    </>
  )
}

/** 审批列只留状态和时间：时间取最近一次审批处理的时间，还没处理过就不显示；悬浮可查看各节点详情。 */
function ApprovalProgress({ approval, status }: { approval: ApprovalInfo; status: ApprovalStatus | null }) {
  const decidedAt = approval.nodes.flatMap((node) => node.tasks).map((task) => task.decidedAt)
    .filter((value): value is string => Boolean(value)).sort().pop()
  const content = (
    <Space direction="vertical" size={2} align="center">
      <ApprovalTag value={status} />
      {decidedAt && <Typography.Text type="secondary" style={{ fontSize: 12 }}>{fmtTime(decidedAt)}</Typography.Text>}
    </Space>
  )
  if (approval.nodes.length === 0) return content
  return (
    <Popover
      trigger={['hover', 'focus', 'click']}
      content={
        <div style={{ maxWidth: 320, fontSize: 13 }}>
          {approval.nodes.map((node) => (
            <div key={node.sortNo} style={{ marginBottom: 6 }}>
              <div><b>{node.sortNo}. {node.name}</b>（<ApprovalTag value={node.status as ApprovalStatus} />）</div>
              {node.tasks.map((task) => (
                <div key={task.id} style={{ paddingLeft: 12, color: 'var(--color-text-2)' }}>
                  {task.approverName}{task.approverEmployeeNo ? `（${task.approverEmployeeNo}）` : ''}
                  {task.reason ? `：${task.reason}` : ''}
                </div>
              ))}
            </div>
          ))}
        </div>
      }
    >
      <span tabIndex={0}>{content}</span>
    </Popover>
  )
}

function TransferFilesTable({ files, approval, approvalStatus, canEdit, onDownload, onPreview, onRemove }: {
  files: TransferFile[]
  /** 内部账号看得到：审批进度放在附件表的最后一列（整张传递单一份，合并成一格）。 */
  approval?: ApprovalInfo | null
  approvalStatus?: ApprovalStatus | null
  canEdit: boolean
  onDownload: (file: TransferFile) => void
  onPreview: (file: TransferFile) => void
  onRemove: (file: TransferFile) => Promise<void>
}) {
  const { userId, realm } = useOem()
  const tableHostRef = useRef<HTMLDivElement>(null)
  useEllipsisTitle(tableHostRef)
  const columns = [
    {
      key: 'name', title: '文件名', dataIndex: 'originalName', align: 'left' as const, ellipsis: true,
      render: (value: string) => <span title={value}>{value}</span>,
    },
    { key: 'size', title: '大小', render: (_: unknown, file: TransferFile) => fmtSize(file.sizeBytes) },
    {
      key: 'status', title: '状态',
      render: (_: unknown, file: TransferFile) => (
        <Space direction="vertical" size={0}>
          <FileStatusTag file={file} />
          {file.validationStatus !== 'VALID' && file.validationMessage && (
            <Typography.Text type="secondary" style={{ fontSize: 12 }}>{file.validationMessage}</Typography.Text>
          )}
        </Space>
      ),
    },
    {
      key: 'receipt', title: '接收 / 删除',
      render: (_: unknown, file: TransferFile) => (
        <Space direction="vertical" size={0} style={{ fontSize: 12 }}>
          {file.firstRecipientDownloadAt && <span>首次接收：{fmtTime(file.firstRecipientDownloadAt)}</span>}
          {file.purgedAt ? <span>已删除：{fmtTime(file.purgedAt)}</span> : file.purgeDueAt && <span>计划删除：{fmtTime(file.purgeDueAt)}</span>}
        </Space>
      ),
    },
    {
      key: 'actions', title: '操作',
      // 只有可编辑时才有“移除”位。预览、下载不可用时按钮保留但置灰，各行上下对齐。
      render: (_: unknown, file: TransferFile) => {
        const previewable = Boolean(file.previewable && oemPreviewKind(file.ext) && file.sizeBytes <= OEM_PREVIEW_MAX_BYTES)
        const previewReason = file.purgedAt
          ? '文件已删除，无法预览'
          : !oemPreviewKind(file.ext)
            ? '该文件类型不支持在线预览'
            : file.sizeBytes > OEM_PREVIEW_MAX_BYTES
              ? '文件超过在线预览上限'
              : '当前不可预览'
        const downloadReason = !file.downloadable
          ? (file.purgedAt ? '文件已删除，无法下载' : '当前状态暂不可下载')
          : ''
        const previewBtn = (
          <Button type="text" size="mini" icon={<IconEye />}
            disabled={!previewable} onClick={() => onPreview(file)}>预览</Button>
        )
        const downloadBtn = (
          <Button type="text" size="mini" icon={<IconDownload />}
            disabled={!file.downloadable} onClick={() => onDownload(file)}>下载</Button>
        )
        return actionSlots([
          <Tooltip key="preview" content={previewReason} disabled={previewable}>{previewBtn}</Tooltip>,
          <Tooltip key="download" content={downloadReason} disabled={file.downloadable}>{downloadBtn}</Tooltip>,
          ...(canEdit ? [
            <DangerPopconfirm key="remove" title="移除该附件？" onOk={() => onRemove(file)}>
              <Button type="text" size="mini" status="danger">移除</Button>
            </DangerPopconfirm>,
          ] : []),
        ], 'oem-file')
      },
    },
    ...(approval ? [{
      key: 'approval', title: '审批',
      onCell: (_: TransferFile, index: number) => ({ rowSpan: index === 0 ? files.length : 0 }),
      render: () => <ApprovalProgress approval={approval} status={approvalStatus ?? null} />,
    }] : []),
  ]
  const fileColumnSpecs = approval ? [...OEM_TRANSFER_FILE_COLUMNS, OEM_APPROVAL_COLUMN] : OEM_TRANSFER_FILE_COLUMNS
  const fileTableId = realm === 'oem' ? 'oem-portal-transfer-files' : 'oem-transfer-files'
  // 文件名常很长：屏幕有余量时多出的宽度都给文件名，其余列保持设定宽度。
  const table = useAdjustableColumns(fileTableId, userId, fileColumnSpecs, columns, 'name', tableHostRef, true, true)
  return (
    <>
      <ColumnResizeProvider actions={table.actions} picker={table.picker}>
        <div ref={tableHostRef} className={`${table.hostClassName} page-table-host`}>
          <Table
            className={`page-table ${table.tableClassName}`}
            rowKey="id"
            data={files}
            pagination={false}
            columns={table.columns}
            components={table.components}
            scroll={{ x: table.scrollX, y: 240 }}
          />
        </div>
      </ColumnResizeProvider>
    </>
  )
}

export default function TransferDetailPage() {
  const { api, base, realm, permissions, queryScope } = useOem()
  const can = useCan()
  const navigate = useNavigate()
  const id = Number(useParams().id)
  const queryClient = useQueryClient()
  const uploader = useRef<OemUploaderHandle>(null)
  const sendLocked = useRef(false)
  const cancelLocked = useRef(false)
  const withdrawLocked = useRef(false)
  const [uploadBusy, setUploadBusy] = useState(false)
  const [sending, setSending] = useState(false)
  const [cancelling, setCancelling] = useState(false)
  const [withdrawing, setWithdrawing] = useState(false)
  const [previewing, setPreviewing] = useState<TransferFile | null>(null)
  const [filesToolbar, setFilesToolbar] = useState<HTMLElement | null>(null)
  const [notifyUserIds, setNotifyUserIds] = useState<number[]>([])
  const [signerName, setSignerName] = useState('')
  const recipientChoices = useRecipientChoices()
  const recoveryScoped = realm === 'internal' && can.recover && !permissions.has('oem:transfer_view')
  // 从哪里进来就回哪里；直接打开地址时，处置账号没有传递单查看权限，兜底回审批异常。
  const goBack = useGoBack(recoveryScoped ? `${base}/approvals?tab=blocked` : `${base}/transfers`)
  const detailKey = ['oem', ...queryScope, 'transfer', id] as const
  const detailQuery = useQuery({
    queryKey: detailKey,
    queryFn: () => api.transfer(id),
    enabled: Number.isSafeInteger(id) && id > 0,
    // Validation, approval completion and final release are asynchronous.
    refetchInterval: (query) => {
      const current = query.state.data
      if (!current) return false
      const filesSettling = current.files.some((file) => ['PENDING', 'VALIDATING'].includes(file.validationStatus) || file.payloadStatus === 'PROMOTING')
      if (current.summary.lifecycleStatus === 'DRAFT') return filesSettling ? 5000 : false
      if (current.summary.lifecycleStatus !== 'SEALED') return false
      // A vendor transfer has no approval, so SEALED always moves on by itself. The server reads the transfer before
      // its files: a release in between returns SEALED with files that are already available, which is not the end.
      if (current.summary.direction === 'OEM_TO_INTERNAL') return 5000
      const approvalSettling = ['WAITING_FILES', 'PENDING', 'APPROVED', 'SKIPPED'].includes(current.summary.approvalStatus ?? '')
      return filesSettling || approvalSettling ? 5000 : false
    },
  })
  const detail = detailQuery.data ?? null
  const setDetail = (next: TransferDetail) => queryClient.setQueryData(detailKey, next)
  const load = async () => { await detailQuery.refetch() }
  const missing = (detailQuery.error as { response?: { status?: number } } | null)?.response?.status === 404

  if (missing || !Number.isSafeInteger(id) || id <= 0) return <Result status="404" title="传递单不存在或无权查看" extra={<Button onClick={() => navigate(`${base}/transfers`)}>返回列表</Button>} />
  if (!detail && detailQuery.isError) {
    return (
      <Result status="error" title="传递单加载失败" subTitle="网络或服务暂时不可用，请稍后重试。" extra={(
        <Space>
          <Button type="primary" loading={detailQuery.isFetching} onClick={() => void load()}>重试</Button>
          <Button onClick={() => navigate(`${base}/transfers`)}>返回列表</Button>
        </Space>
      )} />
    )
  }
  if (!detail) return <Spin style={{ display: 'block', marginTop: 80 }} />

  const summary = detail.summary
  const caps = detail.capabilities
  const failedFiles = detail.files.some((file) => ['INVALID', 'ERROR'].includes(file.validationStatus))
  const choices = recipientChoices.data ?? []

  const handleNoLongerDraft = (next: TransferDetail) => {
    setDetail(next)
    const message = transferClosedNotice(next.summary)
    if (!message) return
    Message.info(message)
    if (next.summary.lifecycleStatus === 'ABANDONED') navigate(`${base}/transfers`, { replace: true })
  }

  const send = async () => {
    if (sendLocked.current || uploader.current?.isBusy()) return
    const choosing = realm === 'oem' && summary.direction === 'OEM_TO_INTERNAL'
    if (choosing && notifyUserIds.length === 0) {
      Message.warning((recipientChoices.data?.length ?? 0) > 0 ? '请选择要通知的公司人员' : '没有可通知的公司人员，请联系公司管理员')
      return
    }
    if (choosing && !signerName.trim()) {
      Message.warning('请填写签名')
      return
    }
    sendLocked.current = true
    setSending(true)
    try {
      const latest = await api.transfer(id)
      if (latest.summary.lifecycleStatus !== 'DRAFT') {
        handleNoLongerDraft(latest)
        return
      }
      try {
        const submitted = choosing
          ? await api.send(id, latest.summary.version, notifyUserIds, signerName)
          : await api.send(id, latest.summary.version)
        setDetail(submitted)
        Message.success(submitted.summary.lifecycleStatus === 'RELEASED'
          ? '文件已发送'
          : submitted.summary.direction === 'INTERNAL_TO_OEM' ? '已提交审批，审批完成后将自动发送' : '文件正在处理中')
      } catch (error) {
        const checked = await api.transfer(id)
        if (checked.summary.lifecycleStatus === 'DRAFT') {
          if (isVersionConflict(error)) setDetail(checked)
          throw error
        }
        handleNoLongerDraft(checked)
      }
    } finally {
      sendLocked.current = false
      setSending(false)
    }
  }
  const remove = async () => {
    try {
      await api.deleteDraft(id, summary.version)
    } catch (error) {
      if (isVersionConflict(error)) {
        const latest = await api.transfer(id).catch(() => null)
        if (latest) setDetail(latest)
      }
      throw error
    }
    Message.success('草稿已删除')
    navigate(`${base}/transfers`)
  }
  const cancel = async () => {
    if (cancelLocked.current) return
    cancelLocked.current = true
    setCancelling(true)
    let version = summary.version
    let draft = ''
    try {
      for (;;) {
        const reason = await promptText('终止传递单', '请输入终止原因（发送人将收到通知）', draft)
        if (!reason) return
        draft = reason
        try {
          const next = await api.cancel(id, reason, version)
          Message.success('传递已终止')
          if (recoveryScoped) {
            navigate(`${base}/approvals?tab=blocked`, { replace: true })
            return
          }
          setDetail(next)
          return
        } catch (error) {
          if (!isVersionConflict(error)) return
          const latest = await api.transfer(id).catch(() => null)
          if (latest) {
            version = latest.summary.version
            setDetail(latest)
          }
        }
      }
    } finally {
      cancelLocked.current = false
      setCancelling(false)
    }
  }
  const withdraw = async () => {
    if (withdrawLocked.current) return
    withdrawLocked.current = true
    setWithdrawing(true)
    try {
      const next = await api.withdraw(id, summary.version)
      Message.success('已撤回')
      setDetail(next)
    } catch (error) {
      // The approval may have moved on (approved, rejected, released) or the version is stale: show the current state.
      const latest = await api.transfer(id).catch(() => null)
      if (latest) setDetail(latest)
      if (!isVersionConflict(error)) throw error
      Message.warning('传递单状态已变化，请确认后再操作')
    } finally {
      withdrawLocked.current = false
      setWithdrawing(false)
    }
  }
  const download = (file: TransferFile) => downloadOemFile(api, file.id)
  const preview = (file: TransferFile) => {
    // PDF, images, Excel, PPTX and Word (.docx) open in-page with the viewer watermark; other formats are download-only.
    if (oemPreviewKind(file.ext)) setPreviewing(file)
  }
  const removeFile = async (file: TransferFile) => {
    await api.removeFile(file.id)
    Message.success('已移除附件')
    await load()
  }

  return (
    <div className="oem-transfer-detail">
      <Card
        title={<Space wrap><DetailBackButton label="返回上一页" onClick={goBack} /><h1 className="detail-card-title">{summary.title}</h1>
          <Counterpart direction={summary.direction} companyName={summary.companyName} recipientNames={summary.recipientNames}
            senderName={summary.sender.realm === 'internal' ? summary.sender.realName : undefined} realm={realm} />
          <LifecycleTag value={summary.lifecycleStatus} />
          {summary.direction === 'INTERNAL_TO_OEM' && realm === 'internal' && <ApprovalTag value={summary.approvalStatus} />}</Space>}
        extra={
          <Space wrap>
            {caps.canSend && realm === 'oem' && recipientChoices.isPending && (
              <span role="status" style={{ display: 'inline-flex', alignItems: 'center', gap: 6 }}>
                <Spin size={14} /> 正在加载可通知人员…
              </span>
            )}
            {caps.canSend && realm === 'oem' && recipientChoices.isSuccess && choices.length > 0 && (
              <RecipientChoiceSelect choices={choices} value={notifyUserIds} onChange={setNotifyUserIds}
                disabled={sending} style={{ width: 260 }} />
            )}
            {caps.canSend && realm === 'oem' && (
              <Input aria-label="签名" placeholder="签名（提供人姓名）" maxLength={32} value={signerName} onChange={setSignerName}
                disabled={sending} style={{ width: 180 }} />
            )}
            {caps.canSend && (() => {
              const sendDisabledReason = uploadBusy
                ? '附件仍在上传，完成后可提交'
                : detail.files.length === 0
                  ? '请先上传至少一个附件'
                  : failedFiles
                    ? '请先移除校验未通过的附件'
                    : realm === 'oem' && recipientChoices.isPending
                      ? '正在加载可通知人员，请稍候'
                      : realm === 'oem' && recipientChoices.isError
                        ? '可通知人员加载失败，请重试'
                        : realm === 'oem' && recipientChoices.isSuccess && choices.length === 0
                          ? '没有可通知的公司人员，暂时无法发送'
                          : ''
              const sendDisabled = Boolean(sendDisabledReason)
              const sendBtn = (
                <Button type="primary" loading={sending} disabled={sendDisabled}
                  onClick={() => void send().catch(() => undefined)}>{summary.direction === 'INTERNAL_TO_OEM' ? '提交审批' : '发送文件'}</Button>
              )
              return <Tooltip content={sendDisabledReason} disabled={!sendDisabled} trigger={['hover', 'click']}>{sendBtn}</Tooltip>
            })()}
            {caps.canDelete && (
              <DangerPopconfirm title="删除草稿后附件将被清理，确定删除？" onOk={remove}>
                <Button status="danger">删除草稿</Button>
              </DangerPopconfirm>
            )}
            {caps.canWithdraw && (
              <DangerPopconfirm title="撤回后传递单将终止，附件将被清理，确定撤回？" onOk={() => withdraw().catch(() => undefined)}>
                <Button status="danger" loading={withdrawing}>撤回</Button>
              </DangerPopconfirm>
            )}
            {can.recover && summary.lifecycleStatus === 'SEALED' && <Button status="danger" loading={cancelling} onClick={() => void cancel()}>终止传递</Button>}
          </Space>
        }
      >
        {summary.lifecycleStatus === 'DRAFT' && failedFiles && (
          <Alert type="error" style={{ marginBottom: 12 }} content="有附件未通过文件校验，请移除后再发送。" />
        )}
        {summary.lifecycleStatus === 'DRAFT' && uploadBusy && (
          <Alert type="info" style={{ marginBottom: 12 }} content="附件仍在上传，完成后才能提交。" />
        )}
        {caps.canSend && realm === 'oem' && recipientChoices.isError && (
          <Alert
            type="error"
            style={{ marginBottom: 12 }}
            content="可通知人员加载失败"
            action={<Button size="mini" loading={recipientChoices.isFetching} onClick={() => void recipientChoices.refetch()}>重试</Button>}
          />
        )}
        {caps.canSend && realm === 'oem' && recipientChoices.isSuccess && choices.length === 0 && (
          <Alert
            type="warning"
            style={{ marginBottom: 12 }}
            content="没有可通知的公司人员，暂时无法发送，请联系公司管理员。"
          />
        )}
        {summary.approvalBlockedReason && realm === 'internal' && (
          <Alert type="warning" style={{ marginBottom: 12 }} content={`审批异常：${summary.approvalBlockedReason}`} />
        )}
        {detail.closedReason && <Alert type="warning" style={{ marginBottom: 12 }} content={`结束原因：${detail.closedReason}`} />}
        {/* 带边框的信息表：每行三组“标签 + 内容”，说明占两格；删除策略不在这里展示。 */}
        <Descriptions
          className="oem-transfer-meta"
          border
          size="small"
          column={{ xs: 1, md: 2, xl: 3 }}
          data={[
            { label: '工令', value: summary.workOrderNo || '-' },
            {
              label: '发送人',
              value: summary.signerName ? `${summary.signerName}（${summary.sender.realName}）`
                : summary.sender.employeeNo ? `${summary.sender.realName}（${summary.sender.employeeNo}）` : summary.sender.realName,
            },
            ...(summary.direction === 'OEM_TO_INTERNAL' ? [{ label: '接收人', value: summary.recipientNames.length ? summary.recipientNames.join('、') : '-' }] : []),
            { label: '提交时间', value: summary.sentAt ? fmtTime(summary.sentAt) : '-' },
            { label: '发送时间', value: summary.releasedAt ? fmtTime(summary.releasedAt) : '-' },
            { label: '最晚保留至', value: detail.expiresAt ? fmtTime(detail.expiresAt) : '-' },
            ...(detail.description ? [{ label: '说明', span: 2, value: detail.description }] : []),
          ]}
        />
      </Card>

      <Card className="oem-transfer-files-card" title="附件" extra={<span ref={setFilesToolbar} />}>
        {(caps.canEdit || caps.canSend) && <div style={{ marginBottom: 16 }}><OemUploader ref={uploader} transferId={id} disabled={sending}
          onBusyChange={setUploadBusy} onUploaded={() => void load()} /></div>}
        {can.recover && !caps.canReadContent && detail.files.length === 0 ? (
          <Alert type="info" content="异常处置权限不包含附件内容。" />
        ) : detail.files.length === 0 ? <Empty description="暂无附件" /> : (
          <TransferFilesTable
            files={detail.files}
            approval={realm === 'internal' ? detail.approval : null}
            approvalStatus={summary.approvalStatus}
            canEdit={caps.canEdit || caps.canSend}
            onDownload={(file) => void download(file).catch(() => undefined)}
            onPreview={(file) => void preview(file)}
            onRemove={removeFile}
          />
        )}
        {summary.direction === 'OEM_TO_INTERNAL' || realm === 'oem' ? null : summary.lifecycleStatus === 'SEALED' && !caps.canReadContent && (
          <Typography.Text type="secondary">附件在文件校验与审批完成、正式发布前仅发送人和审批人可查看。</Typography.Text>
        )}
      </Card>

      {detail.approval && realm === 'internal' && <ApprovalPanel detail={detail} onChanged={setDetail} toolbarHost={filesToolbar} />}
      <OemFilePreview file={previewing} onClose={() => setPreviewing(null)} />
    </div>
  )
}
