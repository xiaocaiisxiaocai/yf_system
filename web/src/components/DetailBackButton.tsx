import { Button, Tooltip } from '@arco-design/web-react'
import { IconLeft } from '@arco-design/web-react/icon'

/** 详情页统一的返回按钮：圆形图标按钮，悬停提示去向，读屏读出同样的文字。 */
export default function DetailBackButton({ label, onClick, className }: { label: string; onClick: () => void; className?: string }) {
  return (
    <Tooltip content={label}>
      <Button className={className} shape="circle" size="small" icon={<IconLeft />} aria-label={label} onClick={onClick} />
    </Tooltip>
  )
}
