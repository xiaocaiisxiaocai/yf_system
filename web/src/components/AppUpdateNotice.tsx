import { useEffect, useRef, useState, useSyncExternalStore } from 'react'
import { useLocation } from 'react-router-dom'
import { Alert, Button } from '@arco-design/web-react'
import { newerServerBuild, reloadIntoNewerBuild, subscribeNewerBuild } from '../api/appBuild'
import { documentNavigation } from './documentNavigation'

/**
 * 服务端已发布新版本时：右下角常驻提示，可立即刷新；切换页面时自动刷新（有未保存修改或上传中时除外，
 * 见 `reloadIntoNewerBuild`）。内部系统和厂商门户共用，挂在 App 根部。
 */
export default function AppUpdateNotice() {
  const newer = useSyncExternalStore(subscribeNewerBuild, newerServerBuild)
  const { pathname } = useLocation()
  const lastPath = useRef(pathname)
  const [dismissed, setDismissed] = useState<string | null>(null)

  useEffect(() => {
    if (pathname === lastPath.current) return
    lastPath.current = pathname
    reloadIntoNewerBuild()
  }, [pathname])

  if (!newer || dismissed === newer) return null
  return (
    <div className="app-update-notice" role="status">
      <Alert
        type="info"
        title="系统已更新"
        content="已发布新版本，刷新后使用新版本；切换页面时会自动刷新。"
        closable
        onClose={() => setDismissed(newer)}
        action={<Button type="primary" size="mini" onClick={() => documentNavigation.reload()}>立即刷新</Button>}
      />
    </div>
  )
}
