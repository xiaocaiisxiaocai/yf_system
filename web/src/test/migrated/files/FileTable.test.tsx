import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({
  get: vi.fn(),
  post: vi.fn(),
  delete: vi.fn(),
  downloadFile: vi.fn(),
  downloadFiles: vi.fn(),
  permissions: new Set<string>(),
  user: { id: 1, userType: 'INTERNAL', employeeNo: 'E-007', realName: '测试用户' },
  revision: '',
  status: 'ready',
}))

vi.mock('../../../api/client', () => ({
  default: { get: mocks.get, post: mocks.post, delete: mocks.delete },
}))
vi.mock('../../../api/download', () => ({
  downloadFile: mocks.downloadFile,
  downloadFiles: mocks.downloadFiles,
}))
vi.mock('../../../store/auth', () => ({
  useAuth: () => ({ user: mocks.user, hasPerm: (permission: string) => mocks.permissions.has(permission) }),
}))
vi.mock('../../../store/collaboration', () => ({
  useCollaboration: (selector: (state: { revision: string; status: string }) => unknown) => selector({
    revision: mocks.revision,
    status: mocks.status,
  }),
}))
vi.mock('../../../components/ChunkUploader', () => ({
  default: () => <div data-testid="chunk-uploader" />,
}))
vi.mock('../../../components/PdfPreview', () => ({ default: () => <div data-testid="pdf-preview" /> }))
vi.mock('../../../components/ExcelPreview', () => ({ default: () => <div data-testid="excel-preview" /> }))
vi.mock('../../../components/PptxPreview', () => ({ default: () => <div data-testid="pptx-preview" /> }))
vi.mock('../../../components/DocxPreview', () => ({ default: () => <div data-testid="docx-preview" /> }))
vi.mock('../../../components/VideoPreview', () => ({ default: () => <div data-testid="video-preview" /> }))
vi.mock('../../../components/ImagePreview', () => ({ default: () => <div data-testid="image-preview" /> }))

import FileTable from '../../../components/FileTable'
import { MessageImages } from '../../../components/MessageImages'

type FileRow = {
  id: number
  originalName: string
  ext: string
  sizeBytes: number
  direction: 'C2S' | 'S2C'
  uploaderName: string
  createdAt: string
  canDelete: boolean
  isCopiedReference?: boolean
  withdrawableUntil?: string | null
  withdrawn?: boolean
  canRestore?: boolean
}

function row(id: number, name: string, ext: string, sizeBytes: number, extra: Partial<FileRow> = {}): FileRow {
  return {
    id,
    originalName: name,
    ext,
    sizeBytes,
    direction: 'C2S',
    uploaderName: '上传人',
    createdAt: '2026-09-23T00:00:00Z',
    canDelete: false,
    ...extra,
  }
}

function response(list: FileRow[]) {
  return { data: { list, total: list.length, page: 1, pageSize: 50 } }
}

async function renderTable(list: FileRow[], props: Partial<React.ComponentProps<typeof FileTable>> = {}) {
  mocks.get.mockResolvedValue(response(list))
  const view = render(<FileTable projectId={1} projectStatus="IN_PROGRESS" {...props} />)
  if (list.length) await screen.findByText(list[0].originalName)
  else await waitFor(() => expect(mocks.get).toHaveBeenCalled())
  return view
}

function tableRow(name: string) {
  const cell = screen.getByText(name)
  const tr = cell.closest('tr')
  if (!tr) throw new Error(`table row not found for ${name}`)
  return within(tr)
}

describe('FileTable DOM contracts', () => {
  beforeEach(() => {
    mocks.permissions.clear()
    mocks.get.mockReset()
    mocks.post.mockReset()
    mocks.delete.mockReset()
    mocks.downloadFile.mockReset()
    mocks.downloadFiles.mockReset()
    mocks.revision = ''
    mocks.status = 'ready'
  })

  it('changing file page size resets to page one and requests the selected size', async () => {
    mocks.get.mockImplementation(async (_url, { params }) => ({
      data: { list: [row(1, '工艺.pdf', 'pdf', 128)], total: 720, page: params.page, pageSize: params.pageSize },
    }))
    const user = userEvent.setup()
    render(<FileTable projectId={1} projectStatus="IN_PROGRESS" compact />)
    await screen.findByText('工艺.pdf')
    expect(mocks.get.mock.lastCall?.[1].params).toMatchObject({ page: 1, pageSize: 100 })
    await user.click(screen.getByText('2', { selector: '.arco-pagination-item' }))
    await waitFor(() => expect(mocks.get.mock.lastCall?.[1].params).toMatchObject({ page: 2, pageSize: 100 }))
    const footer = document.querySelector<HTMLElement>('.arco-pagination')!
    await user.click(within(footer).getByRole('combobox'))
    fireEvent.click(await screen.findByRole('option', { name: /^200\s/ }))
    await waitFor(() => expect(mocks.get.mock.lastCall?.[1].params).toMatchObject({ page: 1, pageSize: 200 }))
  })

  it('preview dispatch offers PPTX within the parser limit and streamed videos independently of document size', async () => {
    mocks.permissions.add('file:preview')
    const limit = 50 * 1024 * 1024
    const supported = [
      row(1, 'inside.PPTX', 'PPTX', limit),
      row(3, 'movie.mp4', 'mp4', 1024 * 1024 * 1024),
      row(4, 'movie.webm', 'webm', 1024 * 1024 * 1024),
      row(5, 'movie.ogv', 'ogv', 1024 * 1024 * 1024),
      row(6, 'inside.png', 'png', limit),
      row(8, 'inside.JPEG', 'JPEG', limit),
      row(14, 'inside.DOCX', 'DOCX', limit),
    ]
    const unsupported = [
      row(2, 'outside.pptx', 'pptx', limit + 1),
      row(7, 'outside.png', 'png', limit + 1),
      row(9, 'unsafe.svg', 'svg', 1024),
      row(10, 'legacy.ppt', 'ppt', 1024),
      row(11, 'page.html', 'html', 1024),
      row(12, 'legacy.avi', 'avi', 1024),
      row(13, 'legacy.mkv', 'mkv', 1024),
      row(15, 'outside.docx', 'docx', limit + 1),
      row(16, 'legacy.doc', 'doc', 1024),
    ]
    const firstView = await renderTable(supported)

    for (const name of ['inside.PPTX', 'movie.mp4', 'movie.webm', 'movie.ogv', 'inside.png', 'inside.JPEG']) {
      expect(tableRow(name).getByRole('button', { name: '预览文件' })).toBeInTheDocument()
    }
    firstView.unmount()
    await renderTable(unsupported)
    for (const name of ['outside.pptx', 'outside.png', 'unsafe.svg', 'legacy.ppt', 'page.html', 'legacy.avi', 'legacy.mkv']) {
      expect(tableRow(name).queryByRole('button', { name: '预览文件' })).not.toBeInTheDocument()
    }
  })

  it('PDF preview accepts the 50 MiB boundary and leaves larger files download-only', async () => {
    mocks.permissions.add('file:preview')
    const limit = 50 * 1024 * 1024
    await renderTable([
      row(1, 'boundary.pdf', 'pdf', limit),
      row(2, 'too-large.pdf', 'pdf', limit + 1),
    ])

    expect(tableRow('boundary.pdf').getByRole('button', { name: '预览文件' })).toBeInTheDocument()
    expect(tableRow('too-large.pdf').queryByRole('button', { name: '预览文件' })).not.toBeInTheDocument()
  })

  it('copied project files expose a compact copy-history action without changing preview behavior', async () => {
    mocks.permissions.add('file:preview')
    const openHistory = vi.fn()
    await renderTable([
      row(7, '引用文件.pdf', 'pdf', 100, { isCopiedReference: true }),
      row(8, '普通文件.pdf', 'pdf', 100),
    ], { projectStatus: 'DRAFT', onOpenCopyHistory: openHistory })

    const copied = tableRow('引用文件.pdf')
    await userEvent.click(copied.getByRole('button', { name: '查看文件「引用文件.pdf」的复制履历' }))
    expect(openHistory).toHaveBeenCalledOnce()
    expect(copied.getByRole('button', { name: '预览文件' })).toBeInTheDocument()
    expect(tableRow('普通文件.pdf').queryByRole('button', { name: /复制履历/ })).not.toBeInTheDocument()
  })

  it('file filtering clears a selection that is no longer visible', async () => {
    mocks.permissions.add('file:download')
    const initial = row(23, 'selected.pdf', 'pdf', 1)
    mocks.get.mockImplementation((url: string) => {
      if (String(url).includes('upload-sessions')) return Promise.resolve({ data: { total: 0, items: [] } })
      const shown = mocks.get.mock.calls.filter(([called]) => String(called).includes('/files')).length
      return Promise.resolve(response(shown <= 1 ? [initial] : []))
    })
    render(<FileTable projectId={1} projectStatus="IN_PROGRESS" />)
    await screen.findByText(initial.originalName)
    const rowCheckbox = tableRow(initial.originalName).getByRole('checkbox')
    await userEvent.click(rowCheckbox)
    expect(screen.getByRole('button', { name: '打包下载（1）' })).toBeInTheDocument()

    const search = screen.getByPlaceholderText('文件名')
    await userEvent.type(search, 'different-file')
    fireEvent.keyDown(search, { key: 'Enter', code: 'Enter', keyCode: 13, charCode: 13, which: 13 })

    await waitFor(() => expect(mocks.get.mock.calls.filter(([url]) => String(url).includes('/files'))).toHaveLength(2))
    await waitFor(() => expect(screen.queryByRole('button', { name: '打包下载（1）' })).not.toBeInTheDocument())
  })

  it('撤销文件权限关闭旧预览、清除选择并禁用旧行删除，重新授权不恢复旧弹窗', async () => {
    const file = row(1, '旧预览.pdf', 'pdf', 1, { canDelete: true })
    mocks.permissions.add('file:preview').add('file:download').add('file:delete').add('file:upload')
    mocks.get.mockResolvedValue(response([file]))
    const renderFiles = () => <FileTable projectId={1} projectStatus="IN_PROGRESS" />
    const view = render(renderFiles())
    await screen.findByText(file.originalName)
    const current = () => tableRow(file.originalName)
    expect(current().getByRole('button', { name: '删除文件' })).toBeEnabled()
    fireEvent.click(current().getByRole('checkbox'))
    fireEvent.click(current().getByRole('button', { name: '预览文件' }))
    expect(await screen.findByTestId('pdf-preview')).toBeInTheDocument()
    mocks.permissions.clear()
    view.rerender(renderFiles())
    await waitFor(() => expect(screen.queryByTestId('pdf-preview')).toBeNull())
    expect(current().getByRole('button', { name: '删除文件' })).toBeDisabled()
    expect(current().queryByRole('button', { name: '预览文件' })).toBeNull()
    expect(current().queryByRole('button', { name: '下载文件' })).toBeNull()
    mocks.permissions.add('file:preview').add('file:download')
    view.rerender(renderFiles())
    expect(current().getByRole('checkbox')).not.toBeChecked()
    expect(screen.queryByTestId('pdf-preview')).toBeNull()
  })

  it('file preview, download and delete icon actions expose accessible names', async () => {
    mocks.permissions.add('file:preview')
    mocks.permissions.add('file:download')
    await renderTable([row(1, '图纸.pdf', 'pdf', 1, { canDelete: true })])
    const current = tableRow('图纸.pdf')

    expect(current.getByRole('button', { name: '预览文件' })).toBeInTheDocument()
    expect(current.getByRole('button', { name: '下载文件' })).toBeInTheDocument()
    expect(current.getByRole('button', { name: '删除文件' })).toBeInTheDocument()

    await userEvent.click(current.getByRole('button', { name: '预览文件' }))
    expect(await screen.findByTestId('pdf-preview')).toBeInTheDocument()
    expect(document.querySelector('.file-preview-modal .arco-modal-footer')).not.toBeInTheDocument()
  })

  it('a supplier withdraws its own file in time, the button expires on its own, and a withdrawn file is restorable but not downloadable', async () => {
    mocks.permissions.add('file:preview')
    mocks.permissions.add('file:download')
    mocks.user = { id: 201, userType: 'SUPPLIER', employeeNo: 'S-201', realName: '厂商' }
    mocks.post.mockResolvedValue({ data: {} })
    try {
      await renderTable([
        row(1, '刚传的.pdf', 'pdf', 1, { direction: 'S2C', withdrawableUntil: new Date(Date.now() + 60_000).toISOString() }),
        row(2, '快到期.pdf', 'pdf', 1, { direction: 'S2C', withdrawableUntil: new Date(Date.now() + 800).toISOString() }),
        row(3, '已撤回.pdf', 'pdf', 1, { direction: 'S2C', withdrawn: true, canRestore: true }),
      ])
      expect(tableRow('快到期.pdf').getByRole('button', { name: '撤回文件' })).toBeInTheDocument()
      await waitFor(() => expect(tableRow('快到期.pdf').getByRole('button', { name: '撤回文件' })).toBeDisabled(),
        { timeout: 3000 })

      const withdrawn = tableRow('已撤回.pdf')
      expect(withdrawn.getByText('已撤回')).toBeInTheDocument()
      expect(withdrawn.getByRole('button', { name: '下载文件' })).toBeDisabled()
      expect(withdrawn.queryByRole('button', { name: '预览文件' })).not.toBeInTheDocument()
      expect(withdrawn.getByRole('checkbox')).toBeDisabled()

      await userEvent.click(tableRow('刚传的.pdf').getByRole('button', { name: '撤回文件' }))
      fireEvent.click(screen.getByRole('button', { name: '确定' }))
      await waitFor(() => expect(mocks.post).toHaveBeenCalledWith('/files/1/withdraw'))
      await userEvent.click(tableRow('已撤回.pdf').getByRole('button', { name: '恢复文件' }))
      fireEvent.click(screen.getAllByRole('button', { name: '确定' }).at(-1)!)
      await waitFor(() => expect(mocks.post).toHaveBeenCalledWith('/files/3/restore'))
    } finally {
      mocks.user = { id: 1, userType: 'INTERNAL', employeeNo: 'E-007', realName: '测试用户' }
    }
  })

  it('internal staff keep previewing and downloading a file its supplier withdrew', async () => {
    mocks.permissions.add('file:preview')
    mocks.permissions.add('file:download')
    await renderTable([row(1, '厂商撤回.pdf', 'pdf', 1, { direction: 'S2C', withdrawn: true })])
    const current = tableRow('厂商撤回.pdf')
    expect(current.getByText('已撤回')).toBeInTheDocument()
    expect(current.getByRole('button', { name: '下载文件' })).toBeInTheDocument()
    expect(current.getByRole('button', { name: '预览文件' })).toBeInTheDocument()
    expect(current.queryByRole('button', { name: '恢复文件' })).not.toBeInTheDocument()
  })

  it('handles a failed file deletion without removing the row and permits retry', async () => {
    mocks.permissions.add('file:delete')
    mocks.delete.mockRejectedValueOnce(new Error('delete failed')).mockResolvedValueOnce({ data: {} })
    await renderTable([row(1, '保留.pdf', 'pdf', 1, { canDelete: true })])

    await userEvent.click(tableRow('保留.pdf').getByRole('button', { name: '删除文件' }))
    fireEvent.click(screen.getByRole('button', { name: '确定' }))
    await waitFor(() => expect(mocks.delete).toHaveBeenCalledTimes(1))
    expect(screen.getByText('保留.pdf')).toBeVisible()

    await userEvent.click(tableRow('保留.pdf').getByRole('button', { name: '删除文件' }))
    fireEvent.click(screen.getByRole('button', { name: '确定' }))
    await waitFor(() => expect(mocks.delete).toHaveBeenCalledTimes(2))
  })

  it('all file preview branches and message image preview mount the existing watermark layer', async () => {
    mocks.permissions.add('file:preview')
    const previews = [
      row(1, 'sheet.xlsx', 'xlsx', 1),
      row(2, 'document.pdf', 'pdf', 1),
      row(3, 'picture.png', 'png', 1),
      row(4, 'slides.pptx', 'pptx', 1),
      row(5, 'movie.mp4', 'mp4', 1024),
      row(6, 'report.docx', 'docx', 1),
    ]

    for (const file of previews) {
      mocks.get.mockResolvedValue(response([file]))
      const view = render(<FileTable projectId={1} projectStatus="IN_PROGRESS" />)
      await screen.findByText(file.originalName)
      await userEvent.click(tableRow(file.originalName).getByRole('button', { name: '预览文件' }))
      await waitFor(() => expect(document.querySelector('.preview-watermark')).toBeInTheDocument())
      expect(document.querySelector('.preview-watermark')).toHaveTextContent('E-007 测试用户')
      view.unmount()
    }

    const originalCreateObjectURL = URL.createObjectURL
    const originalRevokeObjectURL = URL.revokeObjectURL
    URL.createObjectURL = vi.fn(() => 'blob:message-image')
    URL.revokeObjectURL = vi.fn()
    mocks.get.mockResolvedValue({ data: new Blob(['image']) })
    const callsBeforeMessageImage = mocks.get.mock.calls.length
    render(<MessageImages
      messageId={5}
      images={[{ id: 9, name: '留言.png', sizeBytes: 5, mimeType: 'image/png' }]}
      watermarkEmployeeNo="E-008"
      watermarkRealName="留言用户"
    />)
    const image = await screen.findByAltText('留言.png')
    fireEvent.load(image)
    await userEvent.click(screen.getByRole('button', { name: '预览图片：留言.png' }))
    await waitFor(() => expect(document.querySelector('.preview-watermark')).toBeInTheDocument())
    expect(document.querySelector('.preview-watermark')).toHaveTextContent('E-008 留言用户')
    expect(mocks.get).toHaveBeenCalledTimes(callsBeforeMessageImage + 1)
    URL.createObjectURL = originalCreateObjectURL
    URL.revokeObjectURL = originalRevokeObjectURL
  })

  it('switching previewed files without closing the modal resets the watermark openedAt timestamp', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    try {
      vi.setSystemTime(new Date(2026, 10, 26, 9, 0, 0))
      mocks.permissions.add('file:preview')
      await renderTable([
        row(101, 'first.pdf', 'pdf', 1),
        row(102, 'second.pdf', 'pdf', 1),
      ])

      fireEvent.click(tableRow('first.pdf').getByRole('button', { name: '预览文件' }))
      await waitFor(() => expect(document.querySelector('.preview-watermark')).toHaveTextContent('2026-11-26 09:00:00'))

      vi.setSystemTime(new Date(2026, 10, 26, 9, 5, 30))
      fireEvent.click(tableRow('second.pdf').getByRole('button', { name: '预览文件' }))
      await waitFor(() => expect(document.querySelector('.preview-watermark')).toHaveTextContent('2026-11-26 09:05:30'))
    } finally {
      vi.useRealTimers()
    }
  })

  it('batch download uses a synchronous in-flight latch against repeated clicks', async () => {
    mocks.permissions.add('file:download')
    let release!: () => void
    mocks.downloadFiles.mockReturnValue(new Promise<void>((resolve) => { release = resolve }))
    await renderTable([row(7, 'a.pdf', 'pdf', 1)])
    await userEvent.click(tableRow('a.pdf').getByRole('checkbox'))
    const button = screen.getByRole('button', { name: '打包下载（1）' })

    act(() => {
      button.click()
      button.click()
    })
    expect(mocks.downloadFiles).toHaveBeenCalledTimes(1)
    expect(mocks.downloadFiles).toHaveBeenCalledWith([7])
    await act(async () => release())
  })

  it('file download actions delegate to the native authenticated download helper', async () => {
    mocks.permissions.add('file:download')
    mocks.downloadFile.mockResolvedValue(undefined)
    await renderTable([row(7, '图纸.pdf', 'pdf', 1)])

    await userEvent.click(tableRow('图纸.pdf').getByRole('button', { name: '下载文件' }))

    expect(mocks.downloadFile).toHaveBeenCalledWith(7)
  })
  it('a realtime signal does not abort the in-flight list; it refetches once afterwards, and unmount aborts', async () => {
    const signals: AbortSignal[] = []
    const pending: Array<(value: unknown) => void> = []
    mocks.get.mockImplementation((url: string, config: { signal: AbortSignal }) => {
      if (String(url).includes('upload-sessions')) return Promise.resolve({ data: { total: 0, items: [] } })
      signals.push(config.signal)
      return new Promise((resolve) => { pending.push(resolve) })
    })
    const view = render(<FileTable projectId={1} projectStatus="IN_PROGRESS" />)
    await waitFor(() => expect(signals).toHaveLength(1))
    mocks.revision = 'next'
    view.rerender(<FileTable projectId={1} projectStatus="IN_PROGRESS" compact />)
    await new Promise((resolve) => setTimeout(resolve, 400))
    expect(signals).toHaveLength(1)
    expect(signals[0].aborted).toBe(false)
    await act(async () => { pending[0](response([])) })
    await waitFor(() => expect(signals).toHaveLength(2))
    view.unmount()
    expect(signals[1].aborted).toBe(true)
  })

  it('a phone-width full page drops secondary columns so direction and actions fit without horizontal scrolling', async () => {
    const original = globalThis.ResizeObserver
    class WidthObserver implements ResizeObserver {
      private readonly callback: ResizeObserverCallback
      constructor(callback: ResizeObserverCallback) { this.callback = callback }
      observe(target: Element) {
        this.callback([{ target, contentRect: { width: 346 } } as ResizeObserverEntry], this)
      }
      unobserve() {}
      disconnect() {}
    }
    vi.stubGlobal('ResizeObserver', WidthObserver)
    try {
      mocks.permissions.add('file:download')
      const view = await renderTable([row(1, '图纸.pdf', 'pdf', 1024, { direction: 'S2C' })])

      const headers = Array.from(view.container.querySelectorAll('th')).map(cell => cell.textContent)
      expect(headers).toEqual(expect.arrayContaining(['文件名', '方向', '操作']))
      expect(headers).not.toContain('大小')
      expect(headers).not.toContain('上传人')
      expect(headers).not.toContain('上传时间')
      expect(view.container.querySelector('.file-table')).toHaveClass('file-table--narrow')
      expect(view.container.querySelector('.file-table')).not.toHaveClass('file-table--compact')
      expect(tableRow('图纸.pdf').getByText('供→SAA')).toBeInTheDocument()
      expect(tableRow('图纸.pdf').getByRole('button', { name: '下载文件' })).toBeInTheDocument()
    } finally {
      vi.stubGlobal('ResizeObserver', original)
    }
  })

  it('displays total selected file size and asks the server for the chosen file category', async () => {
    mocks.permissions.add('file:download')
    const all = [row(1, '总装图.step', 'step', 2048), row(2, '说明文档.pdf', 'pdf', 1024)]
    // 类型筛选在服务端生效：请求带上类别的扩展名，返回的 list/total 才是这一类的文件。
    mocks.get.mockImplementation((_url: string, config?: { params?: { ext?: string } }) => {
      const ext = config?.params?.ext
      const list = ext ? all.filter((file) => ext.split(',').includes(file.ext)) : all
      return Promise.resolve({ data: { list, total: list.length, page: 1, pageSize: 50 } })
    })
    render(<FileTable projectId={1} projectStatus="IN_PROGRESS" />)
    await screen.findByText('总装图.step')

    await userEvent.click(tableRow('总装图.step').getByRole('checkbox'))
    expect(screen.getByLabelText('已选文件大小')).toHaveTextContent('共 2.0 KB')
    expect(screen.getByRole('button', { name: '打包下载（1）' })).toBeInTheDocument()

    await userEvent.click(screen.getByRole('combobox', { name: '文件类型' }))
    fireEvent.click(await screen.findByRole('option', { name: '文档与演示' }))

    await waitFor(() => expect(screen.queryByText('总装图.step')).not.toBeInTheDocument())
    expect(screen.getByText('说明文档.pdf')).toBeInTheDocument()
    expect(mocks.get).toHaveBeenLastCalledWith('/projects/1/files', expect.objectContaining({
      params: expect.objectContaining({ page: 1, ext: expect.stringContaining('pdf') }),
    }))
    expect(screen.queryByRole('button', { name: '打包下载（1）' })).not.toBeInTheDocument()
  })
})
