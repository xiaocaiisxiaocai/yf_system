import { useState } from 'react'
import { Button, Result, Space } from '@arco-design/web-react'

/** 启动时恢复登录状态失败（网络或服务暂时不可用）：保留本地会话，让用户重试或重新登录。内部端与供应商门户共用。 */
export default function SessionRecoveryScreen({ onRetry, onRelogin }: { onRetry: () => Promise<unknown>; onRelogin: () => void }) {
  const [retrying, setRetrying] = useState(false)
  const handleRetry = async () => {
    if (retrying) return
    setRetrying(true)
    try {
      await onRetry()
    } finally {
      setRetrying(false)
    }
  }
  return (
    <div className="app-boot">
      <img src="/saa-logo.svg" alt="SAA" />
      <Result
        status="warning"
        title="暂时无法恢复登录状态"
        subTitle="当前网络连接异常或服务暂时不可用，已保留本地会话。您可以重试恢复，或重新登录。"
        extra={(
          <Space>
            <Button type="primary" loading={retrying} onClick={() => void handleRetry()}>重试恢复会话</Button>
            <Button disabled={retrying} onClick={onRelogin}>重新登录</Button>
          </Space>
        )}
      />
    </div>
  )
}
