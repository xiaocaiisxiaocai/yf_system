/**
 * 弹窗和抽屉关闭后，把键盘焦点还给打开它的那个按钮；否则焦点落回 `document.body`，键盘和读屏用户要从页面顶部重新找。
 * 通过 ConfigProvider 的 Modal / Drawer 默认属性接入，页面不需要逐个处理；自己传了 afterOpen / afterClose 的实例不受影响。
 */
const OPENER_SELECTOR = 'button, a[href], [role="button"], [role="menuitem"], input, select, textarea, [tabindex]'
const OPENER_MAX_AGE_MS = 10_000

const DIALOG_SELECTOR = '.arco-modal-wrapper, .arco-drawer-container'

let pending: { element: HTMLElement; at: number } | null = null
const openers: Array<HTMLElement | null> = []

/** 记下最近一次点击的控件；弹窗往往在点击之后（甚至等接口返回后）才打开。 */
function rememberOpener(event: Event) {
  const element = (event.target as Element | null)?.closest?.<HTMLElement>(OPENER_SELECTOR)
  if (element) pending = { element, at: Date.now() }
}

export function installFocusReturn() {
  document.addEventListener('click', rememberOpener, true)
  return () => document.removeEventListener('click', rememberOpener, true)
}

function onOpen() {
  const fresh = pending && Date.now() - pending.at < OPENER_MAX_AGE_MS ? pending.element : null
  openers.push(fresh)
  pending = null
}

/**
 * 焦点已经丢失才归还：落在 body，或还停在弹窗/抽屉内部（关闭动画期间它们仍在 DOM 里，之后浏览器才会把焦点丢到 body）。
 * 页面主动把焦点放到弹窗之外的普通控件时不抢。
 */
function focusLost(): boolean {
  const active = document.activeElement
  return !active || active === document.body || Boolean(active.closest(DIALOG_SELECTOR))
}

function onClose() {
  const opener = openers.pop()
  if (!opener) return
  // afterClose 触发时弹窗节点可能还没卸载，等它卸载、焦点落回 body 之后再判断。
  setTimeout(() => {
    if (opener.isConnected && focusLost()) opener.focus({ preventScroll: true })
  }, 50)
}

export const focusReturnProps = { afterOpen: onOpen, afterClose: onClose }

/** 仅测试用：清空记录。 */
export function resetFocusReturnForTests() {
  pending = null
  openers.length = 0
}
