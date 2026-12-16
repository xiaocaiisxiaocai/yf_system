import { useState } from 'react'
import { Alert, Button, Descriptions, Modal, Progress, Space, Tag } from '@arco-design/web-react'
import { IconDown } from '@arco-design/web-react/icon'
import { fmtTime, type ApiResponses } from '../../api/types'
import ResizableTable from '../../components/ResizableTable'

type SyncStatus = ApiResponses['GET /outsource/sync-status']

interface SyncProps {
  status: SyncStatus
  onRetry?: (runId: string) => void
  submitting: boolean
}

function syncResult(status: SyncStatus) {
  if (status.running) return { label: '同步中', color: 'arcoblue' }
  const report = status.lastReport
  if (status.lastError || report?.failed || report?.unprocessed) {
    return report?.succeeded ? { label: '部分失败', color: 'orangered' } : { label: '同步失败', color: 'red' }
  }
  if (status.lastMissing) return { label: '查无工令 ' + status.lastMissing, color: 'orange' }
  if (status.lastSuccessAt) return { label: '同步', color: 'green' }
  return { label: '尚未同步', color: 'gray' }
}

export function SyncDetailsButton({ status, onRefresh, ...actions }: SyncProps & { onRefresh: () => Promise<void> }) {
  const [open, setOpen] = useState(false)
  const [failedRefresh, setFailedRefresh] = useState(false)
  const result = syncResult(status)
  const time = !status.running && status.lastFinishedAt ? ' ' + fmtTime(status.lastFinishedAt).slice(5, 16) : ''
  const live = status.running && status.live
  const label = live ? `IPMS ${live.stage}${live.total > 0 ? ' ' + live.processed + '/' + live.total : ''}`
    : status.ipmsConfigured ? 'IPMS ' + result.label + time : 'IPMS 未设定'
  const show = () => {
    setOpen(true)
    setFailedRefresh(false)
    void onRefresh().catch(() => setFailedRefresh(true))
  }
  return <>
    <Button size="small" type="text" title="查看 IPMS 同步明细" onClick={show}>
      <Tag color={status.ipmsConfigured ? result.color : 'gray'}>{label}</Tag>
      {status.pendingImports > 0 && <span>待同步 {status.pendingImports}</span>}
      <IconDown />
    </Button>
    {open && <Modal visible title="外发工令 · IPMS 同步明细" footer={null} onCancel={() => setOpen(false)}
      style={{ width: 'min(830px, 96vw)' }} autoFocus={false}>
      <div style={{ maxHeight: '72vh', overflow: 'auto' }}>
        {failedRefresh && <Alert type="warning" content="刷新失败，当前显示上次读取的状态" />}
        <SyncDetails status={status} {...actions} />
      </div>
    </Modal>}
  </>
}

export function SyncDetails({ status, onRetry, submitting }: SyncProps) {
  if (status.vendorRestricted) return <Alert type="info" content="已限定厂商范围，无法显示全局同步明细。" />
  const live = status.running && status.live
  const runId = status.runId
  const report = status.running ? null : status.lastReport
  const source = status.lastTrigger === 'SCHEDULED' ? '定时' : status.lastTrigger === 'MANUAL' ? '手动' : status.lastTrigger === 'IMPORT' ? '导入后' : ''
  const result = syncResult(status)
  const issues = report?.issues ?? []
  const current = status.running ? status.lastStartedAt : status.lastFinishedAt
  return <Space direction="vertical" style={{ width: '100%' }}>
    {!status.ipmsConfigured ? <Alert type="warning" content="IPMS 未配置，请先完成连接设定" />
      : status.workerEnabled === false && <Alert type="warning" content="后台服务未启用，定时同步和导入后自动同步已暂停" />}
    <Space wrap>
      <Tag color={result.color}>{result.label === '同步' ? '同步成功' : result.label}</Tag>
      {current && <span>{source}{status.running ? '开始于' : '完成于'} {fmtTime(current)}</span>}
      {status.pendingImports > 0 && <Tag color="orange">导入待同步 {status.pendingImports} 条</Tag>}
      {status.lastSuccessAt && (status.lastSuccessAt !== current || result.color !== 'green') && <span>最近成功 {fmtTime(status.lastSuccessAt)}</span>}
      {!status.running && onRetry && runId && status.retryable > 0 &&
        <Button type="primary" size="small" loading={submitting} disabled={!status.ipmsConfigured || submitting}
          onClick={() => onRetry(runId)}>重试失败工令 ({status.retryable})</Button>}
    </Space>
    {live && <div role="status" aria-label="IPMS 同步进度">
      <Space wrap>
        <strong>{live.stage}</strong>
        {live.workOrderNo && <span>当前工令 {live.workOrderNo}</span>}
        <span>已处理 {live.processed} / {live.total}</span>
        <span>成功 {live.succeeded}，失败 {live.failed}，IPMS 查无 {live.missing}</span>
      </Space>
      {live.total > 0 && <Progress percent={Math.min(100, Math.floor(live.processed * 100 / live.total))} />}
    </div>}
    {!status.running && status.lastError && <Alert type="error" content={status.lastError} />}
    {!status.running && (current || status.lastProcessed > 0 || report) && <Descriptions column={1} border data={[
      { label: '外发工令', value: report
        ? <div>
          <div>共 {report.total}，成功 {report.succeeded}，失败 {report.failed}，IPMS 查无 {status.lastMissing}，未处理 {report.unprocessed}</div>
          <div>变更 {status.lastChanged}，结案 {status.lastClosed}</div>
        </div>
        : `处理 ${status.lastProcessed}，变更 ${status.lastChanged}，结案 ${status.lastClosed}，IPMS 查无 ${status.lastMissing}` },
      ...(report ? [
        { label: '生产任务单', value: `抓取 ${report.taskCount} 条` },
        { label: '规范书详情', value: <div>
          <div>新增 {report.specsAdded}，更新 {report.specsUpdated}，未变 {report.specsUnchanged}，缓存跳过 {report.specsCached}</div>
          <div>无关联 {report.specsAbsent}，移除 {report.specsRemoved}</div>
        </div> },
      ] : []),
    ]} />}
    {issues.length > 0 && <ResizableTable key={current} tableId="outsource-ipms-issues"
      rowKey={issue => issue.workOrderNo + ':' + issue.stage} size="small" data={issues}
      columns={[
        { title: '工令编号', dataIndex: 'workOrderNo', width: 130 },
        { title: '环节', dataIndex: 'stage', width: 110 },
        { title: '异常原因', dataIndex: 'reason', width: 235 },
        { title: '处理建议', dataIndex: 'suggestion', width: 235 },
      ]} scroll={{ x: 710 }} pagination={issues.length > 10 ? { pageSize: 10 } : false} />}
  </Space>
}
