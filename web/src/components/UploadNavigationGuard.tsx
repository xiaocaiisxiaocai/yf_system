import { useContext, useEffect, type ReactNode } from 'react'
import { UNSAFE_DataRouterContext, useBlocker } from 'react-router-dom'
import { confirmUploadLeave } from './uploadLeave'
import { hasActiveUpload } from './uploadActivity'
import { confirmUnsavedLeave, hasUnsavedChanges } from './unsavedChanges'

function Blocker() {
  // 跨页面的 push（菜单、Link、按钮跳转）和 pop（浏览器后退/前进）在存在进行中的上传或未保存的修改时拦下二次确认。
  // replace 多用于强制重定向（登录失效、项目无权访问），不拦；同一页面只改 search/hash 也不拦。
  const blocker = useBlocker(({ currentLocation, nextLocation, historyAction }) =>
    historyAction !== 'REPLACE' && currentLocation.pathname !== nextLocation.pathname && (hasActiveUpload() || hasUnsavedChanges()))
  const { state } = blocker
  const proceed = blocker.state === 'blocked' ? blocker.proceed : undefined
  const reset = blocker.state === 'blocked' ? blocker.reset : undefined
  useEffect(() => {
    if (state !== 'blocked' || !proceed || !reset) return
    if (hasActiveUpload()) confirmUploadLeave(proceed, reset)
    else confirmUnsavedLeave(proceed, reset)
  }, [state, proceed, reset])
  return null
}

/** 需要数据路由（createBrowserRouter）；在没有数据路由的环境（部分测试）里不做拦截。 */
export default function UploadNavigationGuard({ children }: { children: ReactNode }) {
  const dataRouter = useContext(UNSAFE_DataRouterContext)
  return <>{dataRouter ? <Blocker /> : null}{children}</>
}
