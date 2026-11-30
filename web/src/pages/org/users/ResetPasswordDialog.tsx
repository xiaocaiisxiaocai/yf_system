import { useRef } from 'react'
import { Form, Message, Modal } from '@arco-design/web-react'
import { useMutation } from '@tanstack/react-query'
import http from '../../../api/client'
import { queryClient } from '../../../api/queryClient'
import type { ApiResponses } from '../../../api/types'
import EnterSubmit from '../../../components/EnterSubmit'
import PasswordInput from '../../../components/PasswordInput'
import { passwordRule } from '../../../utils/password'
import type { UserRow } from './shared'

/** 管理员重置某个账号的密码。 */
export default function ResetPasswordDialog({ user, onClose, onDone }: {
  user: UserRow
  onClose: () => void
  onDone: () => void
}) {
  const [form] = Form.useForm()
  const inFlight = useRef(false)
  const mutation = useMutation({
    mutationFn: ({ id, newPassword }: { id: number; newPassword: string }) =>
      http.put<ApiResponses['PUT /admin/users/{id}/password']>(`/admin/users/${id}/password`, { newPassword }),
    onSuccess: onDone,
  }, queryClient)
  const busy = mutation.isPending

  const submit = async () => {
    if (inFlight.current) return
    inFlight.current = true
    try {
      const v = await form.validate().catch(() => null)
      if (!v) return
      await mutation.mutateAsync({ id: user.id, newPassword: v.newPassword })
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
      <Form onSubmit={() => void submit()} form={form} layout="vertical">
        <Form.Item label="新密码" field="newPassword" rules={[{ required: true, message: '请输入新密码' }, passwordRule]}>
          <PasswordInput autoFocus placeholder="5-20 位" />
        </Form.Item>
        <div className="dialog-note">重置后，该用户的全部登录会话将立即退出</div>
        <EnterSubmit />
      </Form>
    </Modal>
  )
}
