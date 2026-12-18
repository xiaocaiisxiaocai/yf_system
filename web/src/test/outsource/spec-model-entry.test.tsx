import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import axios from 'axios'
import { useEffect, useState } from 'react'
import { afterEach, expect, it, vi } from 'vitest'
import { usePreviewOutcome } from '../../components/previewOutcome'
import { OemApi } from '../../oem/api/OemApi'
import { usePortalAuth } from '../../oem/api/portalSession'
import { oemPreviewKind } from '../../oem/components/oemPreview'
import { OemProvider } from '../../oem/OemContext'
import FunctionSpecPopover from '../../outsource/components/FunctionSpecPopover'
import { specPreviewKind } from '../../outsource/components/specPreviewKind'

// jsdom has no GPU. Keep the content request and receipt lifecycle while controlling the first rendered frame.
vi.mock('../../components/ModelPreview', () => ({
  default: function MockModel({ ext, loadContent }: { ext: string; loadContent: (signal: AbortSignal) => Promise<ArrayBuffer> }) {
    const [loaded, setLoaded] = useState(false)
    const [ready, setReady] = useState(false)
    usePreviewOutcome(ready ? 'ready' : 'loading')
    useEffect(() => {
      const controller = new AbortController()
      void loadContent(controller.signal).then(bytes => setLoaded(bytes.byteLength > 0))
      return () => controller.abort()
    }, [loadContent])
    return loaded && <button onClick={() => setReady(true)}>渲染 {ext}</button>
  },
}))

afterEach(() => {
  vi.restoreAllMocks()
  usePortalAuth.setState({ account: null, token: null })
})

it.each(['STEP', 'stP', 'STL', 'Obj'])('功能规范书及压缩包均允许 %s，普通传递单保持原有格式限制', ext => {
  expect(specPreviewKind(ext)).toBe('model')
  expect(specPreviewKind(ext, true)).toBe('model')
  expect(oemPreviewKind(ext)).toBeNull()
})

it.each([false, true])('厂商模型预览保留水印和只读限制，首帧后记录阅读，包内文件 %s', async archived => {
  usePortalAuth.setState({ account: { id: 31, employeeNo: 'OEM31', companyId: 9, companyName: '测试厂商' }, token: 't' })
  const user = userEvent.setup({ pointerEventsCheck: 0 })
  const client = axios.create()
  const api = new OemApi(client)
  const post = vi.spyOn(client, 'post').mockResolvedValue({ data: {} })
  const get = vi.spyOn(client, 'get')
  const version = 'a'.repeat(64)
  if (archived) get.mockResolvedValueOnce({ data: { version, entries: [
    { id: 2, path: '图纸/支架.STEP', directory: false, sizeBytes: 800, encrypted: false },
  ] }, headers: { 'x-spec-ticket': 'directory' } })
  get.mockResolvedValueOnce({ data: new Blob(['mesh']), headers: { 'x-spec-ticket': 'model' } })
  const name = archived ? '零件.7z' : '支架.STEP'
  const path = '/oem/outsource-items/7/function-spec/files/8'
  const view = render(<OemProvider value={{ api, base: '', realm: 'oem', permissions: new Set(), userId: 31, queryScope: [] }}>
    <FunctionSpecPopover name="设备" itemId={7}
      loadSpec={async () => ({ name: '设备', canPreview: true, canDownload: false, files: [{ id: 8, name, kind: 'ATTACHMENT', sizeBytes: 800 }] })}
      loadBlob={(id, signal, progress) => api.itemFunctionSpecBlob(7, id, signal, progress)}
      reportEvent={(id, event) => api.reportSpecEvent(7, id, event)} />
  </OemProvider>)
  await user.click(screen.getByRole('button', { name: '功能规范书：设备' }))
  await user.click(await screen.findByRole('button', { name: '预览 ' + name }))
  if (archived) await user.click(await screen.findByRole('button', { name: '预览 图纸/支架.STEP' }))
  const frame = await screen.findByText('渲染 step')
  expect(get).toHaveBeenLastCalledWith(path + (archived ? '/archive/2/content' : '/content'),
    archived ? expect.objectContaining({ params: { version } }) : expect.anything())
  expect(document.querySelector('.preview-watermark')).toHaveTextContent('OEM31')
  expect(screen.queryByText('阅读明细')).toBeNull()
  expect(screen.queryByRole('button', { name: /下载|保存|导出/ })).toBeNull()
  expect(fireEvent.contextMenu(frame)).toBe(false)
  expect(fireEvent.keyDown(document, { key: 's', ctrlKey: true })).toBe(false)
  expect(post).toHaveBeenCalledTimes(archived ? 1 : 0)
  await user.click(frame)
  await waitFor(() => expect(post).toHaveBeenLastCalledWith(path + '/events', { action: 'preview', result: 'success', ticket: 'model' }))
  view.unmount()
  expect(fireEvent.keyDown(document, { key: 's', ctrlKey: true })).toBe(true)
})
