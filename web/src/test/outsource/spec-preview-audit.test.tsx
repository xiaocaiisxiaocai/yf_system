import { fireEvent, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import axios from 'axios'
import { afterEach, expect, it, vi } from 'vitest'
import { OemApi } from '../../oem/api/OemApi'
import { OemProvider } from '../../oem/OemContext'
import FunctionSpecPopover from '../../outsource/components/FunctionSpecPopover'

afterEach(() => {
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

it('reports only a rendered preview, separating a failed image from a successful retry', async () => {
  const user = userEvent.setup({ pointerEventsCheck: 0 })
  const client = axios.create()
  const api = new OemApi(client)
  const post = vi.spyOn(client, 'post').mockResolvedValue({ data: {} })
  const get = vi.spyOn(client, 'get')
    .mockResolvedValueOnce({ data: new Blob(), headers: { 'x-spec-ticket': 'first' } })
    .mockResolvedValueOnce({ data: new Blob(), headers: { 'x-spec-ticket': 'retry' } })
  vi.stubGlobal('URL', class extends URL {
    static createObjectURL() { return 'blob:preview' }
    static revokeObjectURL() {}
  })
  const path = '/oem/outsource-items/7/function-spec/files/8'
  render(<OemProvider value={{ api, base: '', realm: 'oem', permissions: new Set(), userId: 1, queryScope: [] }}>
    <FunctionSpecPopover name="设备"
      loadSpec={async () => ({ name: '设备', canPreview: true, canDownload: false, files: [{ id: 8, name: '图.png', kind: 'ATTACHMENT', sizeBytes: 10 }] })}
      loadBlob={(id, signal, progress) => api.itemFunctionSpecBlob(7, id, signal, progress)}
      reportEvent={(id, event) => api.reportSpecEvent(7, id, event)} />
  </OemProvider>)
  await user.click(screen.getByRole('button', { name: '功能规范书：设备' }))
  const preview = await screen.findByRole('button', { name: '预览 图.png' })
  expect(get).not.toHaveBeenCalled()
  await user.click(preview)
  const image = await screen.findByAltText('图.png')
  expect(get).toHaveBeenCalledWith(path + '/content', expect.anything())
  expect(post).not.toHaveBeenCalled()
  fireEvent.error(image)
  expect(post).toHaveBeenCalledWith(path + '/events', { action: 'preview', result: 'failure', ticket: 'first' })
  await user.click(await screen.findByRole('button', { name: '重试图片预览' }))
  const retried = await screen.findByAltText('图.png')
  Object.defineProperties(retried, { naturalWidth: { value: 10 }, naturalHeight: { value: 10 } })
  fireEvent.load(retried)
  fireEvent.load(retried)
  expect(post).toHaveBeenCalledWith(path + '/events', { action: 'preview', result: 'success', ticket: 'retry' })
  expect(post).toHaveBeenCalledTimes(2)
})
