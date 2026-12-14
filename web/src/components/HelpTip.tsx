import { Tooltip } from '@arco-design/web-react'
import { IconQuestionCircle } from '@arco-design/web-react/icon'

/** 问号说明：悬停、聚焦或点击都能看到。只放解释，影响他人或扩大授权的后果要直接写在页面上。 */
export default function HelpTip({ label, content }: { label: string; content: string }) {
  return (
    <Tooltip content={content} trigger={['hover', 'focus', 'click']}>
      <button type="button" className="help-tip" aria-label={`${label}的说明`}><IconQuestionCircle /></button>
    </Tooltip>
  )
}
