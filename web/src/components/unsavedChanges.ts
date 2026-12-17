import { useEffect } from 'react'
import { Modal } from '@arco-design/web-react'

type Listener = () => void

let holders = 0
const listeners = new Set<Listener>()

function notify() {
  for (const listener of listeners) listener()
}

/** 一处「编辑后统一保存」的页面在有未保存修改时持有一次；重复释放不计入。 */
export function retainUnsavedChanges(): () => void {
  holders += 1
  notify()
  let released = false
  return () => {
    if (released) return
    released = true
    holders = Math.max(0, holders - 1)
    notify()
  }
}

export function hasUnsavedChanges(): boolean {
  return holders > 0
}

export function subscribeUnsavedChanges(listener: Listener): () => void {
  listeners.add(listener)
  return () => { listeners.delete(listener) }
}

/** dirty 为真期间登记未保存修改：刷新、关闭标签页和站内换页都会先确认。 */
export function useUnsavedChanges(dirty: boolean) {
  useEffect(() => (dirty ? retainUnsavedChanges() : undefined), [dirty])
}

export const UNSAVED_LEAVE_TITLE = '放弃未保存的修改？'
export const UNSAVED_LEAVE_CONTENT = '还有未保存的修改，离开后将丢失。'

/** 站内离开（换页、换厂商）前的确认；没有未保存修改时直接放行。 */
export function confirmUnsavedLeave(proceed: () => void, cancel?: () => void) {
  if (!hasUnsavedChanges()) { proceed(); return }
  Modal.confirm({
    title: UNSAVED_LEAVE_TITLE,
    content: UNSAVED_LEAVE_CONTENT,
    okText: '放弃并离开',
    okButtonProps: { status: 'danger' },
    cancelText: '继续编辑',
    onOk: proceed,
    onCancel: () => cancel?.(),
  })
}

/** Resets the registry between Vitest runs. */
export function resetUnsavedChangesForTests() {
  holders = 0
  listeners.clear()
}
