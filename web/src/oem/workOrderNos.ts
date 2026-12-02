/** 工令输入里的多个工令：中英文逗号或换行分隔，去掉空项和不分大小写的重复项。 */
export function splitWorkOrderNos(text: string): string[] {
  const seen = new Set<string>()
  return text.split(/[,，\r\n]+/).map((part) => part.trim()).filter((part) => {
    const key = part.toLowerCase()
    if (!part || seen.has(key)) return false
    seen.add(key)
    return true
  })
}

/**
 * 粘贴含换行或制表符的文本（例如从 Excel 竖着复制一列工令）时，把它们转成逗号分隔，
 * 并与光标前后已有的内容用逗号衔接。普通单行文本返回 null，交给浏览器照常粘贴。
 */
export function pasteWorkOrders(current: string, selectionStart: number, selectionEnd: number, pasted: string): string | null {
  if (!/[\r\n\t]/.test(pasted)) return null
  const incoming = pasted.split(/[\r\n\t,，]+/).map((part) => part.trim()).filter(Boolean)
  if (incoming.length === 0) return null
  const before = current.slice(0, selectionStart).replace(/[\s,，]+$/, '')
  const after = current.slice(selectionEnd).replace(/^[\s,，]+/, '')
  return [before, incoming.join('，'), after].filter(Boolean).join('，')
}
