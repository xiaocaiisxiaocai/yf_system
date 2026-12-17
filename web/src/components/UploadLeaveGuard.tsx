import { useEffect, useState } from 'react'
import { hasActiveUpload, subscribeUploadActivity } from './uploadActivity'
import { hasUnsavedChanges, subscribeUnsavedChanges, UNSAVED_LEAVE_CONTENT } from './unsavedChanges'

export const UPLOAD_LEAVE_MESSAGE = '文件仍在上传，离开后服务端上传会话会保留，提交或终止可能被拒绝。'

/** 拦浏览器层面的离开（刷新、关闭标签页）：上传进行中或有未保存的修改时；站内路由切换由 UploadNavigationGuard 确认。 */
export default function UploadLeaveGuard() {
  const [active, setActive] = useState(hasActiveUpload)
  const [unsaved, setUnsaved] = useState(hasUnsavedChanges)

  useEffect(() => subscribeUploadActivity(() => setActive(hasActiveUpload())), [])
  useEffect(() => subscribeUnsavedChanges(() => setUnsaved(hasUnsavedChanges())), [])

  useEffect(() => {
    if (!active && !unsaved) return undefined
    const message = active ? UPLOAD_LEAVE_MESSAGE : UNSAVED_LEAVE_CONTENT
    const onBeforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault()
      event.returnValue = message
      return message
    }
    window.addEventListener('beforeunload', onBeforeUnload)
    return () => window.removeEventListener('beforeunload', onBeforeUnload)
  }, [active, unsaved])

  return null
}
