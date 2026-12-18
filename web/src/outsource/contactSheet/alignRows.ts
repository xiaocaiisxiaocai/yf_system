import { useLayoutEffect, type RefObject } from 'react'

/** 行上的对齐键：两侧同键的行取较高者的高度。 */
export const ALIGN_ATTR = 'data-align-row'

/**
 * 左右排列时，迅得与外包是两张独立的表，同一行的内容多少不同就会一高一低。
 * 量出两侧同键行的自然高度，再把两边都设成较高者；上下排列时清掉设定的高度。
 */
export function alignSideRows(container: HTMLElement, enabled: boolean) {
  const tables = Array.from(container.querySelectorAll<HTMLTableElement>(':scope > .contact-sheet-scroll > table'))
  const rows = tables.flatMap((table) => Array.from(table.querySelectorAll<HTMLTableRowElement>(`tr[${ALIGN_ATTR}]`)))
  for (const row of rows) row.style.height = ''
  if (!enabled || tables.length !== 2) return
  // 「左右」在窄屏时会自动折成上下两行，这时不对齐，否则上面那张表会被撑出空白。
  const [first, second] = tables.map((table) => table.parentElement!.getBoundingClientRect())
  if (second.top >= first.bottom - 1) return
  // 先全部读出再写，避免每写一次就触发一次重排。
  const tallest = new Map<string, number>()
  const measured = rows.map((row) => {
    const key = row.getAttribute(ALIGN_ATTR) ?? ''
    const height = row.getBoundingClientRect().height
    tallest.set(key, Math.max(tallest.get(key) ?? 0, height))
    return { row, key, height }
  })
  for (const { row, key, height } of measured) {
    const target = tallest.get(key) ?? height
    if (target > height) row.style.height = `${target}px`
  }
}

/** 内容、列宽或窗口变化时重新对齐（表格尺寸变化由 ResizeObserver 通知）。 */
export function useAlignedSideRows(ref: RefObject<HTMLElement | null>, enabled: boolean, revision: unknown) {
  useLayoutEffect(() => {
    const container = ref.current
    if (!container) return
    let frame = 0
    const run = () => { cancelAnimationFrame(frame); frame = requestAnimationFrame(() => alignSideRows(container, enabled)) }
    alignSideRows(container, enabled)
    if (typeof ResizeObserver === 'undefined') return
    // 设定高度后尺寸若不再变化，观察器不会再次通知，因此不会循环。
    const observer = new ResizeObserver(run)
    container.querySelectorAll(':scope > .contact-sheet-scroll, :scope > .contact-sheet-scroll > table').forEach((node) => observer.observe(node))
    return () => { observer.disconnect(); cancelAnimationFrame(frame) }
  }, [ref, enabled, revision])
}
