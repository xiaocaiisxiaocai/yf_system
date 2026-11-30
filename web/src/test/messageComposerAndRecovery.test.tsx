import { useState } from 'react'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import SessionRecoveryScreen from '../components/SessionRecoveryScreen'
import { MessageComposer } from '../components/message-panel/MessageComposer'

const ImageComposer = () => <div data-testid="image-composer" />

function setup(overrides: Partial<Parameters<typeof MessageComposer>[0]> = {}) {
  const props = {
    content: '',
    images: [] as File[],
    sending: false,
    loading: false,
    listLength: 3,
    onContentChange: vi.fn(),
    onImagesChange: vi.fn(),
    onSend: vi.fn(),
    pasteMessageImages: vi.fn(),
    ImageComposer,
    ...overrides,
  }
  render(<MessageComposer {...props} />)
  return props
}

describe('MessageComposer', () => {
  it('没有文字也没有图片时不能发送；有文字后可以发送', () => {
    setup()
    expect(screen.getByRole('button', { name: '发送' })).toBeDisabled()
    setup({ content: '你好' })
    expect(screen.getAllByRole('button', { name: '发送' })[1]).toBeEnabled()
  })

  it('只有图片也可以发送；只有空白文字不行', () => {
    setup({ images: [new File(['x'], 'a.png', { type: 'image/png' })] })
    expect(screen.getByRole('button', { name: '发送' })).toBeEnabled()
    setup({ content: '   ' })
    expect(screen.getAllByRole('button', { name: '发送' })[1]).toBeDisabled()
  })

  it('列表首次加载中（还没有任何留言）时不能发送', () => {
    setup({ content: '你好', loading: true, listLength: 0 })
    expect(screen.getByRole('button', { name: '发送' })).toBeDisabled()
  })

  it('Ctrl+Enter 或 Cmd+Enter 发送，单独 Enter 不发送', () => {
    const props = setup({ content: '你好' })
    const input = screen.getByPlaceholderText('输入留言，Ctrl+Enter 发送')
    fireEvent.keyDown(input, { key: 'Enter' })
    expect(props.onSend).not.toHaveBeenCalled()
    fireEvent.keyDown(input, { key: 'Enter', ctrlKey: true })
    fireEvent.keyDown(input, { key: 'Enter', metaKey: true })
    expect(props.onSend).toHaveBeenCalledTimes(2)
  })

  it('供应商共用账号必须填写签名才能发送', async () => {
    const user = userEvent.setup()
    function Harness() {
      const [signer, setSigner] = useState('')
      return <MessageComposer content="你好" images={[]} sending={false} loading={false} listLength={1}
        onContentChange={() => {}} onImagesChange={() => {}} onSend={() => {}} pasteMessageImages={() => {}}
        ImageComposer={ImageComposer} signerName={signer} onSignerNameChange={setSigner} />
    }
    render(<Harness />)
    expect(screen.getByRole('button', { name: '发送' })).toBeDisabled()
    await user.type(screen.getByLabelText('签名'), '张三')
    expect(screen.getByRole('button', { name: '发送' })).toBeEnabled()
  })

  it('内部账号不显示签名框；发送中禁用签名并忽略粘贴的图片', () => {
    const internal = setup({ content: '你好' })
    expect(screen.queryByLabelText('签名')).toBeNull()
    fireEvent.paste(screen.getByPlaceholderText('输入留言，Ctrl+Enter 发送'))
    expect(internal.pasteMessageImages).toHaveBeenCalledTimes(1)

    const sending = setup({ content: '你好', sending: true, signerName: '张三', onSignerNameChange: vi.fn() })
    expect(screen.getByLabelText('签名')).toBeDisabled()
    fireEvent.paste(screen.getAllByPlaceholderText('输入留言，Ctrl+Enter 发送')[1])
    expect(sending.pasteMessageImages).not.toHaveBeenCalled()
  })
})

describe('SessionRecoveryScreen', () => {
  it('重试期间「重新登录」被禁用，重复点击只触发一次重试，完成后恢复', async () => {
    const user = userEvent.setup()
    let finish: () => void = () => {}
    const onRetry = vi.fn(() => new Promise<void>((resolve) => { finish = resolve }))
    const onRelogin = vi.fn()
    render(<SessionRecoveryScreen onRetry={onRetry} onRelogin={onRelogin} />)

    const retry = screen.getByRole('button', { name: /重试恢复会话/ })
    await user.click(retry)
    await user.click(retry)
    expect(onRetry).toHaveBeenCalledTimes(1)
    expect(screen.getByRole('button', { name: '重新登录' })).toBeDisabled()

    finish()
    await waitFor(() => expect(screen.getByRole('button', { name: '重新登录' })).toBeEnabled())
    await user.click(screen.getByRole('button', { name: '重新登录' }))
    expect(onRelogin).toHaveBeenCalledTimes(1)
  })
})
