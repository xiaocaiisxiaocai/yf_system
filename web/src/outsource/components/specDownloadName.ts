// The first IPMS export may resolve to a different extension than the listing suggested.
export function downloadName(header: unknown, fallback: string) {
  const encoded = typeof header === 'string' && /filename\*=UTF-8''([^;]+)/i.exec(header)?.[1]
  let name = fallback
  if (encoded) {
    try { name = decodeURIComponent(encoded) } catch { /* Keep the name from the listing. */ }
  }
  return name.split(/[\\/]/).pop() || '功能规范书'
}
