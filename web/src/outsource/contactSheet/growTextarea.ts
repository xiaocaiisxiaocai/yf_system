/** 编辑框随内容长高（含自动换行的行），不出现内部滚动条。 */
export const growToContent = (element: HTMLTextAreaElement | null) => {
  if (!element) return
  element.style.height = 'auto'
  element.style.height = `${element.scrollHeight}px`
}
