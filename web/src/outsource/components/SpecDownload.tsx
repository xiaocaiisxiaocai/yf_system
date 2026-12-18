import { useState } from 'react'
import { Button, Message } from '@arco-design/web-react'
import { requestErrorMessage } from '../../api/requestError'
import { useOem } from '../../oem/OemContext'
import { saveBlob } from '../../utils/saveBlob'

// The first IPMS export may resolve to a different extension than the listing suggested.
function downloadName(header: unknown, fallback: string) {
  const encoded = typeof header === 'string' && /filename\*=UTF-8''([^;]+)/i.exec(header)?.[1]
  let name = fallback
  if (encoded) {
    try { name = decodeURIComponent(encoded) } catch { /* Keep the name from the listing. */ }
  }
  return name.split(/[\\/]/).pop() || '功能规范书'
}

export default function SpecDownload({ itemId, fileId, name, entry, onStale }: {
  itemId: number; fileId: number; name: string; entry?: { id: number; version: string }; onStale?: () => void
}) {
  const { api, realm } = useOem()
  const [busy, setBusy] = useState(false)
  const download = async () => {
    if (busy) return
    setBusy(true)
    try {
      const response = await api.downloadSpec(realm, itemId, fileId, entry)
      saveBlob(response.data as Blob, downloadName(response.headers?.['content-disposition'], name))
    } catch (error) {
      if (onStale && (error as { response?: { status?: number } })?.response?.status === 409) {
        onStale()
        Message.warning('压缩包已更新，已重新读取目录，请重新下载')
      } else Message.error(requestErrorMessage(error, '下载失败'))
    } finally { setBusy(false) }
  }
  return <Button type="text" size="mini" aria-label={'下载 ' + name} loading={busy} onClick={download}>下载</Button>
}
