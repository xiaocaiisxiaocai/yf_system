import { useRef } from 'react'
import { Message, Modal } from '@arco-design/web-react'
import { useMutation } from '@tanstack/react-query'
import http from '../../../api/client'
import { queryClient } from '../../../api/queryClient'
import type { ApiResponses } from '../../../api/types'
import type { UserRow } from './shared'

/** 管理员重置某个账号的密码。 */
export default function ResetPasswordDialog({ user, onClose, onDone }: {
  user: UserRow
  onClose: () => void
  onDone: () => void
}) {
  const inFlight = useRef(false)
  const mutation = useMutation({
    mutationFn: (id: number) =>
      http.put<ApiResponses['PUT /admin/users/{id}/password']>(`/admin/users/${id}/password`, { newPassword: '123456' }),
    onSuccess: onDone,
  }, queryClient)
  const busy = mutation.isPending

  const submit = async () => {
    if (inFlight.current) return
    inFlight.current = true
    try {
      await mutation.mutateAsync(user.id)
      Message.success('密码已重置，该用户所有登录态已失效')
      onClose()
    } finally {
      inFlight.current = false
    }
  }

  return (
    <Modal
      className="form-dialog"
      title={`重置密码 · ${user.employeeNo}`}
      visible
      unmountOnExit
      confirmLoading={busy}
      closable={!busy}
      maskClosable={!busy}
      escToExit={!busy}
      cancelButtonProps={{ disabled: busy }}
      okText="确认重置"
      onOk={submit}
      onCancel={() => { if (!busy) onClose() }}
    >
      <p>确认将临时密码重置为 <strong>123456</strong>？该用户的全部登录会话将立即失效，下次登录必须修改密码。</p>
    </Modal>
  )
}
