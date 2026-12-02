import { describe, expect, it, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { Form, Input } from '@arco-design/web-react'
import { useDiscardGuard } from '../hooks/useDiscardGuard'

function Harness({ onClose }: { onClose: () => void }) {
  const [form] = Form.useForm()
  const confirmDiscard = useDiscardGuard(form)
  return (
    <>
      <Form form={form} initialValues={{ name: '初始值' }}>
        <Form.Item label="名称" field="name"><Input aria-label="名称" /></Form.Item>
      </Form>
      <button type="button" onClick={() => confirmDiscard(onClose)}>关闭</button>
    </>
  )
}

describe('useDiscardGuard', () => {
  it('closes at once when the user changed nothing', async () => {
    const onClose = vi.fn()
    render(<Harness onClose={onClose} />)
    await userEvent.click(screen.getByRole('button', { name: '关闭' }))
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('asks before closing once the user typed, and only closes on confirm', async () => {
    const onClose = vi.fn()
    render(<Harness onClose={onClose} />)
    await userEvent.type(screen.getByLabelText('名称'), '改动')
    await userEvent.click(screen.getByRole('button', { name: '关闭' }))
    expect(onClose).not.toHaveBeenCalled()
    await userEvent.click(await screen.findByRole('button', { name: '继续编辑' }))
    expect(onClose).not.toHaveBeenCalled()
    await userEvent.click(screen.getByRole('button', { name: '关闭' }))
    await userEvent.click(await screen.findByRole('button', { name: '放弃并关闭' }))
    expect(onClose).toHaveBeenCalledTimes(1)
  })
})
