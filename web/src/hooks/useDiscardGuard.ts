import { useCallback } from 'react'
import { Modal } from '@arco-design/web-react'

/**
 * 表单弹窗关闭前的确认：用户改过任何字段才询问，没动过直接关。
 * 只有用户在控件里的输入算「改过」，打开时程序带入的初始值不算；
 * 复用同一个 form 的弹窗要在每次打开时 resetFields，才不会带着上一次的改动标记。
 */
export function useDiscardGuard(form: { getTouchedFields: () => unknown[] }) {
  return useCallback((close: () => void) => confirmDiscard(form.getTouchedFields().length > 0, close), [form])
}

export interface DiscardWording { title?: string; content?: string; okText?: string }

/**
 * 没有表单实例的弹窗（自管状态、带上传队列等）自己判断是否有改动，再走同一个确认。
 * 不是关闭弹窗的场景（如退出整页的编辑状态）传入自己的说法。
 */
export function confirmDiscard(dirty: boolean, close: () => void, wording: DiscardWording = {}) {
  if (!dirty) { close(); return }
  Modal.confirm({
    title: wording.title ?? '放弃未保存的内容？',
    content: wording.content ?? '已填写的内容将丢失。',
    okText: wording.okText ?? '放弃并关闭',
    cancelText: '继续编辑',
    okButtonProps: { status: 'danger' },
    onOk: close,
  })
}
