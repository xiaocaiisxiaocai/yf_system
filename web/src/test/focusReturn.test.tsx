import { useState } from 'react'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { ConfigProvider, Drawer, Modal } from '@arco-design/web-react'
import { afterEach, describe, expect, it } from 'vitest'
import { focusReturnProps, installFocusReturn, resetFocusReturnForTests } from '../utils/focusReturn'

function Page() {
  const [modal, setModal] = useState(false)
  const [drawer, setDrawer] = useState(false)
  return <ConfigProvider componentConfig={{ Modal: focusReturnProps, Drawer: focusReturnProps }}>
    <button onClick={() => setModal(true)}>打开弹窗</button>
    <button onClick={() => setDrawer(true)}>打开抽屉</button>
    <Modal visible={modal} title="弹窗" onCancel={() => setModal(false)} footer={<button onClick={() => setModal(false)}>关闭弹窗</button>}>内容</Modal>
    <Drawer unmountOnExit visible={drawer} title="抽屉" onCancel={() => setDrawer(false)} footer={<button onClick={() => setDrawer(false)}>关闭抽屉</button>}>内容</Drawer>
  </ConfigProvider>
}

describe('弹窗与抽屉关闭后的焦点回归', () => {
  const uninstall = installFocusReturn()
  afterEach(() => resetFocusReturnForTests())
  it.each([['弹窗'], ['抽屉']])('关闭%s后焦点回到打开它的按钮', async (kind) => {
    render(<Page />)
    const opener = screen.getByRole('button', { name: `打开${kind}` })
    opener.focus()
    fireEvent.click(opener)
    const close = await screen.findByRole('button', { name: `关闭${kind}` })
    // afterOpen 在进入动画结束后才触发。
    await new Promise((resolve) => setTimeout(resolve, 600))
    close.focus()
    fireEvent.click(close)
    await waitFor(() => expect(opener).toHaveFocus(), { timeout: 3000 })
  })
  it('卸载监听', () => { uninstall() })
})
