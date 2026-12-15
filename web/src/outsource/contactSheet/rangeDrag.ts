/**
 * 按住鼠标跨格拖动是在框选格子，不是划选文字。浏览器在按住期间会不断重新生成文字选区，
 * 只清一次拦不住，所以拖动期间让容器整体不可选字，松开鼠标再恢复；单格内划选文字不受影响。
 */
const DRAGGING = 'is-range-dragging'

export function lockTextSelectionWhileRangeDragging(container: HTMLElement | null) {
  if (container === null || container.classList.contains(DRAGGING)) return
  container.classList.add(DRAGGING)
  window.getSelection()?.removeAllRanges()
  window.addEventListener('mouseup', () => container.classList.remove(DRAGGING), { once: true })
}
