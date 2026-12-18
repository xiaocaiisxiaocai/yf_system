import { fireEvent, render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import axios from 'axios'
import { afterEach, expect, it, vi } from 'vitest'
import * as downloads from '../../utils/saveBlob'
import { OemApi } from '../../oem/api/OemApi'
import { OemProvider } from '../../oem/OemContext'
import FunctionSpecPopover from '../../outsource/components/FunctionSpecPopover'

afterEach(() => {
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

const entries = ['图纸/装配.png', '图纸/底座.dwg', '工艺/文档.docx', '机密.pdf', '附件.7z', '超大.xlsx']
  .map((path, id) => ({ id: id + 1, path, directory: false, sizeBytes: id === 5 ? 60 * 1024 * 1024 : 1024, encrypted: id === 3 }))

it.each(['rar', 'ZIP', '7z'])('在厂商端浏览 %s，按需请求成员并单独回报预览结果', async ext => {
  const user = userEvent.setup({ pointerEventsCheck: 0 })
  const client = axios.create()
  const api = new OemApi(client)
  const post = vi.spyOn(client, 'post').mockResolvedValue({ data: {} })
  const get = vi.spyOn(client, 'get')
    .mockResolvedValueOnce({ data: { version: 'a'.repeat(64), entries }, headers: { 'x-spec-ticket': 'listing' } })
    .mockResolvedValueOnce({ data: new Blob(), headers: { 'x-spec-ticket': 'child' } })
  vi.stubGlobal('URL', class extends URL {
    static createObjectURL() { return 'blob:preview' }
    static revokeObjectURL() {}
  })
  const path = '/oem/outsource-items/7/function-spec/files/8'
  render(<OemProvider value={{ api, base: '', realm: 'oem', permissions: new Set(), userId: 1, queryScope: [] }}>
    <FunctionSpecPopover name="设备" itemId={7}
      loadSpec={async () => ({ name: '设备', canPreview: true, canDownload: false, files: [{ id: 8, name: '图.' + ext, kind: 'ATTACHMENT', sizeBytes: 60 * 1024 * 1024 }] })}
      loadBlob={(id, signal, progress) => api.itemFunctionSpecBlob(7, id, signal, progress)}
      reportEvent={(id, event) => api.reportSpecEvent(7, id, event)} />
  </OemProvider>)
  await user.click(screen.getByRole('button', { name: '功能规范书：设备' }))
  await user.click(await screen.findByRole('button', { name: '预览 图.' + ext }))
  const listing = await screen.findByRole('table')
  expect(get).toHaveBeenCalledWith(path + '/archive', expect.anything())
  expect(post).toHaveBeenCalledWith(path + '/events', { action: 'preview', result: 'success', ticket: 'listing' })
  expect(within(listing).getByText('装配.png').closest('tr')).toHaveTextContent('1.0 KB')
  expect(within(listing).getByText('机密.pdf').closest('tr')).toHaveTextContent('已加密')
  expect(within(listing).getByText('附件.7z').closest('tr')).toHaveTextContent('不支持预览')
  expect(within(listing).getByText('超大.xlsx').closest('tr')).toHaveTextContent('超过 50 MB')
  expect(screen.queryByText('访问记录')).toBeNull()
  expect(screen.queryByRole('button', { name: /下载/ })).toBeNull()
  await user.click(within(listing).getByRole('button', { name: '图纸' }))
  expect(within(listing).queryByText('装配.png')).toBeNull()
  fireEvent.change(screen.getByPlaceholderText('搜索文件名或路径'), { target: { value: '装配' } })
  expect(within(listing).getByText('图纸/装配.png')).toBeInTheDocument()
  expect(get).toHaveBeenCalledTimes(1)
  await user.click(within(listing).getByRole('button', { name: '预览 图纸/装配.png' }))
  const image = await screen.findByAltText('图纸/装配.png')
  expect(get).toHaveBeenCalledWith(path + '/archive/1/content', expect.objectContaining({ params: { version: 'a'.repeat(64) } }))
  expect(post).toHaveBeenCalledTimes(1)
  Object.defineProperties(image, { naturalWidth: { value: 10 }, naturalHeight: { value: 10 } })
  fireEvent.load(image)
  expect(post).toHaveBeenCalledWith(path + '/events', { action: 'preview', result: 'success', ticket: 'child' })
  expect(post).toHaveBeenCalledTimes(2)
})

it('压缩包在目录读取后更新（409）时关闭预览并重新读取目录', async () => {
  const user = userEvent.setup({ pointerEventsCheck: 0 })
  const client = axios.create()
  const api = new OemApi(client)
  vi.spyOn(client, 'post').mockResolvedValue({ data: {} })
  const get = vi.spyOn(client, 'get')
    .mockResolvedValueOnce({ data: { version: 'a'.repeat(64), entries }, headers: {} })
    .mockRejectedValueOnce({ response: { status: 409 } })
    .mockResolvedValueOnce({ data: { version: 'b'.repeat(64), entries }, headers: {} })
  render(<OemProvider value={{ api, base: '', realm: 'oem', permissions: new Set(), userId: 1, queryScope: [] }}>
    <FunctionSpecPopover name="设备" itemId={7}
      loadSpec={async () => ({ name: '设备', canPreview: true, canDownload: false, files: [{ id: 8, name: '图.zip', kind: 'ATTACHMENT', sizeBytes: 1024 }] })}
      loadBlob={(id, signal, progress) => api.itemFunctionSpecBlob(7, id, signal, progress)}
      reportEvent={(id, event) => api.reportSpecEvent(7, id, event)} />
  </OemProvider>)
  await user.click(screen.getByRole('button', { name: '功能规范书：设备' }))
  await user.click(await screen.findByRole('button', { name: '预览 图.zip' }))
  const listing = await screen.findByRole('table')
  fireEvent.change(screen.getByPlaceholderText('搜索文件名或路径'), { target: { value: '装配' } })
  await user.click(within(listing).getByRole('button', { name: '预览 图纸/装配.png' }))
  await vi.waitFor(() => expect(get).toHaveBeenCalledTimes(3))
  expect(get).toHaveBeenLastCalledWith('/oem/outsource-items/7/function-spec/files/8/archive', expect.anything())
  expect(await screen.findByRole('table')).toBeInTheDocument()
})

it('厂商获准下载时单独下载压缩包原始成员并附带版本，不上报预览', async () => {
  const user = userEvent.setup({ pointerEventsCheck: 0 })
  const client = axios.create()
  const api = new OemApi(client)
  const reportEvent = vi.fn()
  const save = vi.spyOn(downloads, 'saveBlob').mockImplementation(() => undefined)
  const version = 'a'.repeat(64)
  const get = vi.spyOn(client, 'get')
    .mockResolvedValueOnce({ data: { version, entries }, headers: { 'x-spec-ticket': 'listing' } })
    .mockResolvedValueOnce({ data: new Blob(['original']), headers: {} })
  render(<OemProvider value={{ api, base: '', realm: 'oem', permissions: new Set(), userId: 1, queryScope: [] }}>
    <FunctionSpecPopover name="设备" itemId={7}
      loadSpec={async () => ({ name: '设备', canPreview: false, canDownload: true, files: [{ id: 8, name: '图.zip', kind: 'ATTACHMENT', sizeBytes: 1024 }] })}
      loadBlob={vi.fn()} reportEvent={reportEvent} />
  </OemProvider>)
  await user.click(screen.getByRole('button', { name: '功能规范书：设备' }))
  await user.click(await screen.findByRole('button', { name: '目录 图.zip' }))
  const listing = await screen.findByRole('table')
  expect(within(listing).queryByRole('button', { name: /^预览/ })).toBeNull()
  expect(within(listing).queryByRole('button', { name: '下载 机密.pdf' })).toBeNull()
  await user.click(within(listing).getByRole('button', { name: '下载 图纸/装配.png' }))
  expect(get).toHaveBeenLastCalledWith('/oem/outsource-items/7/function-spec/files/8/archive/1/download',
    expect.objectContaining({ params: { version }, responseType: 'blob' }))
  expect(reportEvent).not.toHaveBeenCalled()
  expect(save).toHaveBeenCalledWith(expect.any(Blob), '装配.png')
})
