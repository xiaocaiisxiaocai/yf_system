import { useEffect, type RefObject } from 'react'

/**
 * 表格里 `ellipsis: true` 的列被截断后，鼠标移上去时补一个原生 `title` 显示全文。
 * Arco 只给纯字符串单元格加 title；渲染成标签、数字或自定义节点的单元格没有，所以在宿主上统一补。
 * 只在文字确实被截断时设置，并跟随当前内容更新；自己带 Tooltip 的单元格不受影响。
 */
export function useEllipsisTitle(hostRef: RefObject<HTMLElement>) {
  useEffect(() => {
    const host = hostRef.current
    if (!host) return undefined
    const onMouseOver = (event: MouseEvent) => {
      const cell = (event.target as Element | null)?.closest<HTMLElement>('.arco-table-cell-text-ellipsis')
      if (!cell || cell.scrollWidth <= cell.clientWidth) return
      const text = cell.textContent?.trim()
      if (text && cell.title !== text) cell.title = text
    }
    host.addEventListener('mouseover', onMouseOver)
    return () => host.removeEventListener('mouseover', onMouseOver)
  }, [hostRef])
}
