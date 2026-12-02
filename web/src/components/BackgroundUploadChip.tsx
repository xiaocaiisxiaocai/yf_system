import { Button, Progress, Typography } from '@arco-design/web-react'
import { IconUpload } from '@arco-design/web-react/icon'

export interface BackgroundUploadItem {
  key: string | number
  name: string
  percent: number
  /** 当前阶段文字，例如“上传中”“等待上传”。 */
  status: string
  failed?: boolean
}

/** 上传弹窗收起后留在页面右下角的进度面板：上传仍在继续，列出每个文件的进度，点击“查看”回到弹窗。 */
export default function BackgroundUploadChip({ title, items, onOpen }: { title: string; items: BackgroundUploadItem[]; onOpen: () => void }) {
  const total = items.length
  const overall = total === 0 ? 0 : Math.round(items.reduce((sum, item) => sum + item.percent, 0) / total)
  return (
    <div role="status" aria-live="polite" aria-label="后台传输进度" style={{
      position: 'fixed', right: 24, bottom: 24, zIndex: 1100, width: 320, maxHeight: 360, overflowY: 'auto',
      padding: 12, borderRadius: 8, background: 'var(--color-bg-popup, #fff)', border: '1px solid var(--color-border-2, #e5e6eb)',
      boxShadow: '0 4px 14px rgba(0, 0, 0, 0.15)',
    }}>
      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8 }}>
        <Typography.Text bold><IconUpload style={{ marginRight: 6 }} />{title}</Typography.Text>
        <Button type="text" size="mini" onClick={onOpen}>查看</Button>
      </div>
      <Progress size="small" percent={overall} style={{ marginTop: 8 }} />
      <ul style={{ listStyle: 'none', margin: '8px 0 0', padding: 0 }}>
        {items.map((item) => (
          <li key={item.key} style={{ marginTop: 6 }}>
            <div style={{ display: 'flex', justifyContent: 'space-between', gap: 8 }}>
              <Typography.Text ellipsis style={{ flex: '1 1 0', minWidth: 0, margin: 0 }}>{item.name}</Typography.Text>
              <Typography.Text type={item.failed ? 'error' : 'secondary'} style={{ flex: 'none' }}>{item.status}</Typography.Text>
            </div>
            <Progress size="small" showText={false} percent={item.percent} status={item.failed ? 'error' : 'normal'} />
          </li>
        ))}
      </ul>
    </div>
  )
}
