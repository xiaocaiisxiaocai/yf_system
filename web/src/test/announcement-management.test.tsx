import { QueryClientProvider } from '@tanstack/react-query'
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { createAppQueryClient } from '../api/queryClient'
import { useAuth } from '../store/auth'
import AnnouncementEditor from '../announcements/AnnouncementEditor'
import AnnouncementManagementPage from '../announcements/AnnouncementManagementPage'
import { managementApi, type ManageDetail } from '../announcements/managementApi'
import { announcementUploads } from '../announcements/announcementUpload'

const options = { departmentId: 4, departmentName: '研发部', departments: [{ id: 4, name: '研发部' }, { id: 7, name: '采购部' }],
  companies: [{ id: 8, name: '甲公司', accountCount: 2 }, { id: 9, name: '乙公司', accountCount: 0 }] }
const source: ManageDetail = {
  id: 12, version: 3, title: '发货要求', body: '包装规则已更新', departmentId: 4, departmentName: '研发部',
  documentJson: null, assets: [],
  status: 'WITHDRAWN', internalScope: 'OWN', externalScope: 'SELECTED', departments: [], companies: [{ id: 8, name: '甲公司' }],
  publisherId: 1, publisherName: '甲员工', publishedAt: '2026-11-26T09:00:00Z', updatedAt: '2026-11-26T15:00:00Z',
  pinnedAt: null, withdrawnAt: '2026-11-26T15:00:00Z', withdrawnByName: '甲员工',
  canEdit: false, canPublish: false, canWithdraw: false, canPin: false, canReadDetails: true, canDelete: false,
}
const click = (button: string) => fireEvent.click(screen.getByRole('button', { name: button }))
const radio = (label: string) => screen.getByRole('radio', { name: label })
const mountPage = (client = createAppQueryClient()) => render(<QueryClientProvider client={client}><AnnouncementManagementPage /></QueryClientProvider>)

afterEach(() => { vi.restoreAllMocks(); window.localStorage.clear() })
beforeEach(() => { useAuth.setState({ permissions: ['announcement:publish', 'announcement:external'] }) })
beforeAll(() => {
  // The real rich-text editor measures the caret when pasting. jsdom has no layout.
  if (!Range.prototype.getClientRects) Object.defineProperty(Range.prototype, 'getClientRects', { value: () => [] })
  if (!Range.prototype.getBoundingClientRect) Object.defineProperty(Range.prototype, 'getBoundingClientRect', { value: () => new DOMRect() })
})

describe('公告管理端', () => {
  it('只有内部发布时，复制公告也不带出厂商受众', async () => {
    useAuth.setState({ permissions: ['announcement:publish'] })
    const create = vi.spyOn(managementApi, 'create').mockResolvedValue({ ...source, status: 'DRAFT', externalScope: null, companies: [] })
    const publish = vi.spyOn(managementApi, 'publish').mockResolvedValue(undefined)
    render(<AnnouncementEditor copy source={source} options={options} onClose={vi.fn()} onSaved={vi.fn()} />)
    expect(screen.queryByRole('radio', { name: '全部 ODM/OEMA 公司' })).toBeNull()
    expect(screen.queryByRole('radio', { name: '指定 ODM/OEMA 公司' })).toBeNull()
    click('发布')
    expect(screen.getByText(/外部：不对外发布/)).toBeVisible()
    click('确认发布')
    await waitFor(() => expect(publish).toHaveBeenCalledOnce())
    expect(create).toHaveBeenCalledWith(expect.objectContaining({ externalScope: null, companyIds: [] }))
  })

  it.each(['新建公告', '复制'])('%s 缺少发布部门时先提示并支持重新检查，不建立空草稿', async action => {
    useAuth.setState({ permissions: ['announcement:publish'] })
    vi.spyOn(managementApi, 'list').mockResolvedValue({ list: [source], total: 1, page: 1, pageSize: 100 })
    vi.spyOn(managementApi, 'options').mockResolvedValueOnce({ ...options, departmentId: null, departmentName: null })
      .mockResolvedValue(options)
    vi.spyOn(managementApi, 'detail').mockResolvedValue(source)
    const create = vi.spyOn(managementApi, 'create')
    mountPage()
    fireEvent.click(await screen.findByRole('button', { name: action }))
    expect(await screen.findByText(/请联系管理员将账号分配到启用的部门或其下属课别/)).toBeVisible()
    expect(screen.queryByRole('textbox', { name: '公告标题' })).not.toBeInTheDocument()
    expect(create).not.toHaveBeenCalled()
    click('重新检查')
    expect(await screen.findByRole('textbox', { name: '公告标题' })).toHaveValue(action === '复制' ? source.title : '')
  })

  it('复制既有公告直接发布时拆开不合规的引用，保留图片、文字和顺序', async () => {
    const paragraph = (text: string) => ({ type: 'paragraph', content: [{ type: 'text', text }] })
    const image = { type: 'image', attrs: { assetId: 33, width: 100, caption: '步骤' } }
    const quote = (...content: object[]) => ({ type: 'blockquote', content })
    const documentJson = JSON.stringify({ type: 'doc', content: [
      quote(paragraph('前言'), image, quote(paragraph('说明')), paragraph('后记')),
    ] })
    const create = vi.spyOn(managementApi, 'create').mockResolvedValue({ ...source, id: 21, version: 1, status: 'DRAFT' })
    vi.spyOn(managementApi, 'publish').mockResolvedValue(undefined)
    const saved = vi.fn()
    render(<AnnouncementEditor copy source={{ ...source, documentJson }} options={options} onClose={vi.fn()} onSaved={saved} />)
    click('发布')
    click('确认发布')
    await waitFor(() => expect(saved).toHaveBeenCalledOnce())
    expect(JSON.parse(create.mock.calls[0][0].documentJson!)).toEqual({ type: 'doc', content: [
      quote(paragraph('前言')), image, quote(paragraph('说明')), quote(paragraph('后记')),
    ] })
  })

  it('后台刷新不遮挡复制操作，网络失败保留结果并允许重试', async () => {
    useAuth.setState({ permissions: ['announcement:publish'] })
    const result = { list: [source], total: 1, page: 1, pageSize: 100 }
    let failRefresh!: (error: unknown) => void
    const list = vi.spyOn(managementApi, 'list').mockResolvedValue(result)
      .mockResolvedValueOnce(result).mockImplementationOnce(() => new Promise((_resolve, reject) => { failRefresh = reject }))
    vi.spyOn(managementApi, 'options').mockResolvedValue(options)
    vi.spyOn(managementApi, 'detail').mockResolvedValue(source)
    const client = createAppQueryClient()
    const view = mountPage(client)
    const copy = await screen.findByRole('button', { name: '复制' })
    await act(async () => { void client.refetchQueries({ queryKey: ['announcement-management-list'] }) })
    expect(list).toHaveBeenCalledTimes(2)
    expect(view.container.querySelector('.arco-spin-loading-layer')).not.toBeInTheDocument()
    fireEvent.click(copy)
    expect(await screen.findByText('复制为新公告')).toBeVisible()
    await act(async () => failRefresh({ code: 'ERR_NETWORK' }))
    expect(await screen.findByText('刷新失败，当前显示上次加载的公告。')).toBeInTheDocument()
    expect(copy).toBeInTheDocument()
    click('取消')
    click('重试')
    await waitFor(() => expect(screen.queryByText('刷新失败，当前显示上次加载的公告。')).not.toBeInTheDocument())
    expect(screen.getByRole('button', { name: '复制' })).toBeVisible()
  })

  it.each([401, 403])('后台返回 %s 后移除缓存公告、操作和弹窗，断网重试不能恢复它们', async status => {
    useAuth.setState({ permissions: ['announcement:publish'] })
    const result = { list: [source], total: 1, page: 1, pageSize: 100 }
    const list = vi.spyOn(managementApi, 'list').mockResolvedValueOnce(result)
      .mockRejectedValueOnce({ response: { status } }).mockRejectedValueOnce({ code: 'ERR_NETWORK' })
    vi.spyOn(managementApi, 'options').mockResolvedValue(options)
    vi.spyOn(managementApi, 'detail').mockResolvedValue(source)
    const client = createAppQueryClient()
    mountPage(client)
    fireEvent.click(await screen.findByRole('button', { name: '复制' }))
    expect(await screen.findByText('复制为新公告')).toBeVisible()
    await act(async () => { await client.refetchQueries({ queryKey: ['announcement-management-list'] }) })
    expect(await screen.findByText('公告管理列表加载失败')).toBeVisible()
    for (const name of ['新建公告', '发布', '发货要求']) expect(screen.queryByRole('button', { name })).not.toBeInTheDocument()
    click('重试')
    await waitFor(() => {
      expect(list).toHaveBeenCalledTimes(3)
      expect(client.isFetching({ queryKey: ['announcement-management-list'] })).toBe(0)
    })
    expect(screen.queryByRole('button', { name: '复制' })).not.toBeInTheDocument()
  })

  it('新公告默认仅本部门，明确选择全部厂商后发布前预览列出无账号厂商，发布重试复用已保存草稿', async () => {
    const create = vi.spyOn(managementApi, 'create').mockResolvedValue({ ...source, id: 21, version: 1, status: 'DRAFT' })
    const publish = vi.spyOn(managementApi, 'publish').mockRejectedValueOnce(new Error('暂时无法发布')).mockResolvedValue(undefined)
    const saved = vi.fn()
    render(<AnnouncementEditor copy={false} options={options} onClose={vi.fn()} onSaved={saved} />)
    expect(radio('本部门')).toBeChecked()
    expect(radio('不对外发布')).toBeChecked()
    fireEvent.click(radio('全部 ODM/OEMA 公司'))
    fireEvent.change(screen.getByRole('textbox', { name: '公告标题' }), { target: { value: '收货要求' } })
    const user = userEvent.setup()
    const textbox = await screen.findByRole('textbox', { name: '公告正文' })
    act(() => textbox.focus())
    await user.paste('请留存记录')
    fireEvent.click(radio('指定部门'))
    click('发布')
    expect(screen.getByText('请选择有效的内部部门')).toBeVisible()
    fireEvent.click(radio('全体内部人员'))
    expect(radio('全部 ODM/OEMA 公司')).toBeChecked()
    click('发布')
    expect(screen.getAllByText('暂无可登录账号：乙公司')[0]).toBeVisible()
    expect(screen.getByText('全部 ODM/OEMA 公司（2 家）')).toBeVisible()
    click('确认发布')
    expect(await screen.findByText('暂时无法发布')).toBeVisible()
    click('确认发布')
    await waitFor(() => expect(saved).toHaveBeenCalledTimes(1))
    expect(create).toHaveBeenCalledTimes(1)
    expect(create).toHaveBeenCalledWith(expect.objectContaining({ internalScope: 'ALL', externalScope: 'ALL' }))
    expect(publish.mock.calls).toEqual([[21, 1], [21, 1]])
  })

  it('复制归档公告后直接预览发布，保留原正文与指定公司并使用当前部门署名', async () => {
    const create = vi.spyOn(managementApi, 'create').mockResolvedValue({ ...source, id: 22, status: 'DRAFT', departmentId: 7, departmentName: '采购部' })
    const publish = vi.spyOn(managementApi, 'publish').mockResolvedValue(undefined)
    const update = vi.spyOn(managementApi, 'update')
    const saved = vi.fn()
    render(<AnnouncementEditor copy source={source} options={{ ...options, departmentId: 7, departmentName: '采购部' }} onClose={vi.fn()} onSaved={saved} />)
    expect(screen.getAllByText('采购部')[0]).toBeVisible()
    expect(radio('指定 ODM/OEMA 公司')).toBeChecked()
    click('发布')
    click('确认发布')
    await waitFor(() => expect(saved).toHaveBeenCalledTimes(1))
    expect(create).toHaveBeenCalledWith(expect.objectContaining({ title: source.title, body: source.body, companyIds: [8] }))
    expect(publish).toHaveBeenCalledWith(22, source.version)
    expect(update).not.toHaveBeenCalled()
  })

  it('仅附件草稿可移序，单个上传失败可重试，发布复用同一暂存草稿', async () => {
    const draft = { ...source, id: 21, version: 1, body: '', status: 'DRAFT' }
    const create = vi.spyOn(managementApi, 'create').mockResolvedValue(draft)
    const update = vi.spyOn(managementApi, 'update').mockResolvedValue({ ...draft, version: 2 })
    const publish = vi.spyOn(managementApi, 'publish').mockResolvedValue(undefined)
    const fileMeta = (id: number, name: string) => ({ id, kind: 'ATTACHMENT', fileName: name, sizeBytes: 9, contentType: 'application/pdf' })
    const send = vi.spyOn(announcementUploads, 'send').mockResolvedValueOnce(fileMeta(31, '装箱单.pdf'))
      .mockRejectedValueOnce(new Error('连接中断')).mockResolvedValueOnce(fileMeta(32, '检查表.pdf'))
    const finish = vi.fn()
    render(<AnnouncementEditor copy={false} options={options} onClose={vi.fn()} onSaved={finish} />)
    fireEvent.change(screen.getByRole('textbox', { name: '公告标题' }), { target: { value: '附件要求' } })
    fireEvent.click(radio('全部 ODM/OEMA 公司'))
    fireEvent.change(screen.getByLabelText('添加公告附件'), { target: { files: [
      new File(['a'], '装箱单.pdf'), new File(['b'], '检查表.pdf'),
    ] } })
    expect(await screen.findByText('连接中断')).toBeVisible()
    expect(create).toHaveBeenCalledTimes(1)
    click('发布')
    expect(screen.getByText('请先完成上传，或移除未完成的文件')).toBeVisible()
    click('重试')
    await waitFor(() => expect(screen.queryByText('连接中断')).not.toBeInTheDocument())
    expect(send).toHaveBeenCalledTimes(3)
    expect(send.mock.calls[1][3]).toBe(send.mock.calls[2][3])
    click('上移 检查表.pdf')
    click('发布')
    const preview = await screen.findByRole('complementary', { name: '实时预览' })
    const first = within(preview).getAllByText('检查表.pdf').find(node => !node.closest('[hidden]'))
    expect(first).toBeVisible()
    click('确认发布')
    await waitFor(() => expect(finish).toHaveBeenCalledTimes(1))
    expect(update).toHaveBeenCalledOnce()
    expect(update).toHaveBeenCalledWith(21, expect.objectContaining({ version: 1, attachmentIds: [32, 31] }))
    expect(publish).toHaveBeenCalledWith(21, 2)
    expect(create).toHaveBeenCalledTimes(1)
  })

  it('复制发布时创建结果丢失会复用创建编号并带上后来修改的标题及附件顺序', async () => {
    const doc = JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [{ type: 'text', text: '装箱要求' }] }] })
    const original = { ...source, documentJson: doc, assets: [
      { id: 46, kind: 'ATTACHMENT', fileName: '装箱要求.pdf', sizeBytes: 1024, contentType: 'application/pdf' },
    ] }
    const savedCopy = { ...original, id: 22, status: 'DRAFT', version: 1 }
    const create = vi.spyOn(managementApi, 'create').mockRejectedValueOnce(new Error('响应丢失')).mockResolvedValueOnce(savedCopy)
    const update = vi.spyOn(managementApi, 'update').mockResolvedValue({ ...savedCopy, title: '修订要求', version: 2 })
    vi.spyOn(managementApi, 'publish').mockResolvedValue(undefined)
    const finish = vi.fn()
    render(<AnnouncementEditor source={original} copy options={options} onClose={vi.fn()} onSaved={finish} />)
    click('发布')
    click('确认发布')
    expect(await screen.findByText('响应丢失')).toBeVisible()
    click('返回编辑')
    fireEvent.change(screen.getByRole('textbox', { name: '公告标题' }), { target: { value: '修订要求' } })
    click('发布')
    click('确认发布')
    await waitFor(() => expect(finish).toHaveBeenCalledTimes(1))
    expect(create.mock.calls[0][0].createKey).toBeTruthy()
    expect(create.mock.calls[1][0]).toMatchObject({ createKey: create.mock.calls[0][0].createKey,
      copyFromId: original.id, documentJson: doc, attachmentIds: [46] })
    expect(update).toHaveBeenCalledWith(22, expect.objectContaining({ version: 1, title: '修订要求', attachmentIds: [46] }))
  })

  it.each([true, false])('暂存草稿的保存回执丢失后核对所写内容，匹配=%s', async matches => {
    const linked = (href: string) => JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [
      { type: 'text', text: '图纸', marks: [{ type: 'link', attrs: { href } }] },
    ] }] })
    const initial = { ...source, documentJson: linked('https://example.com'), status: 'DRAFT' }
    const next = { ...initial, version: initial.version + 1, title: '第一次修改',
      documentJson: linked(matches ? 'https://example.com/' : 'https://example.com/different-drawing') }
    const read = vi.spyOn(managementApi, 'detail').mockResolvedValue(next)
    vi.spyOn(managementApi, 'publish').mockResolvedValue(undefined)
    const update = vi.spyOn(managementApi, 'update').mockRejectedValueOnce(new Error('读取回执超时'))
      .mockResolvedValueOnce({ ...next, title: '第二次修改', version: next.version + 1 })
    const finish = vi.fn()
    render(<AnnouncementEditor source={initial} copy={false} options={options} onClose={vi.fn()} onSaved={finish} />)
    const title = screen.getByRole('textbox', { name: '公告标题' })
    fireEvent.change(title, { target: { value: '第一次修改' } })
    click('发布')
    click('确认发布')
    expect(await screen.findByText('读取回执超时')).toBeVisible()
    click('返回编辑')
    fireEvent.change(title, { target: { value: '第二次修改' } })
    click('发布')
    click('确认发布')
    await waitFor(() => expect(read).toHaveBeenCalledTimes(1))
    if (matches) {
      await waitFor(() => expect(finish).toHaveBeenCalledOnce())
      expect(update).toHaveBeenLastCalledWith(initial.id, expect.objectContaining({ version: next.version, title: '第二次修改' }))
    } else {
      expect(await screen.findByText('草稿已在其他窗口变更，当前编辑内容已保留，请先核对')).toBeVisible()
      expect(title).toHaveValue('第二次修改')
      expect(update).toHaveBeenCalledTimes(1)
      expect(finish).not.toHaveBeenCalled()
    }
  })

  it('仅明细权限可以查看已下架公告的读者，页面不请求发布目录', async () => {
    useAuth.setState({ permissions: ['announcement:reads'] })
    vi.spyOn(managementApi, 'list').mockResolvedValue({ list: [source], total: 1, page: 1, pageSize: 100 })
    const optionsCall = vi.spyOn(managementApi, 'options')
    vi.spyOn(managementApi, 'reads').mockResolvedValue({ list: [{
      realm: 'oem', accountId: 8, accountName: 'odm01', displayName: '甲公司账号', firstReadAt: '2026-11-26T10:00:00Z', lastReadAt: '2026-11-26T12:00:00Z',
    }, {
      realm: 'internal', accountId: 8, accountName: 'staff01', displayName: '内部员工', firstReadAt: '2026-11-26T09:00:00Z', lastReadAt: '2026-11-26T09:00:00Z',
    }], total: 2, page: 1, pageSize: 100 })
    mountPage()
    fireEvent.click(await screen.findByRole('button', { name: '阅读明细' }))
    expect(await screen.findByText('odm01')).toBeVisible()
    expect(screen.getByText('内部账号')).toBeVisible()
    expect(screen.getByText('ODM/OEMA')).toBeVisible()
    expect(screen.queryByRole('button', { name: '置顶' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '新建公告' })).not.toBeInTheDocument()
    expect(optionsCall).not.toHaveBeenCalled()
  })

  it('同部门也不能下架他人公告，自己的在架公告需要确认', async () => {
    useAuth.setState({ permissions: ['announcement:withdraw'] })
    const other = { ...source, status: 'PUBLISHED', id: 13, title: '同事公告', canReadDetails: false }
    const mine = { ...other, id: 14, title: '本人公告', canWithdraw: true }
    vi.spyOn(managementApi, 'list').mockResolvedValue({ list: [other, mine], total: 2, page: 1, pageSize: 100 })
    const withdraw = vi.spyOn(managementApi, 'withdraw').mockResolvedValue(undefined)
    mountPage()
    const disabled = (item: HTMLElement) => item.className.includes('disabled')
    fireEvent.click(await screen.findByRole('button', { name: '同事公告更多操作' }))
    expect(disabled(await screen.findByRole('menuitem', { name: '下架' }))).toBe(true)
    expect(screen.queryByRole('menuitem', { name: '删除' })).not.toBeInTheDocument()
    fireEvent.click(await screen.findByRole('button', { name: '本人公告更多操作' }))
    const items = await screen.findAllByRole('menuitem', { name: '下架' })
    const enabled = items.filter(item => !disabled(item))
    expect(enabled).toHaveLength(1)
    fireEvent.click(enabled[0])
    expect(withdraw).not.toHaveBeenCalled()
    click('确认下架')
    await waitFor(() => expect(withdraw).toHaveBeenCalledWith(14))
  })

  it('已下架公告只有发布人或管理员能删除，删除前需要确认；在架公告不能删除', async () => {
    useAuth.setState({ permissions: ['announcement:delete'] })
    const mine = { ...source, id: 21, status: 'WITHDRAWN', title: '我的下架公告', canDelete: true }
    const others = { ...mine, id: 22, title: '他人下架公告', canDelete: false }
    const published = { ...source, id: 23, status: 'PUBLISHED', title: '在架公告', canDelete: false }
    vi.spyOn(managementApi, 'list').mockResolvedValue({ list: [mine, others, published], total: 3, page: 1, pageSize: 100 })
    const remove = vi.spyOn(managementApi, 'remove').mockResolvedValue(undefined)
    mountPage()
    const disabled = (item: HTMLElement) => item.className.includes('disabled')
    for (const title of ['他人下架公告', '在架公告']) {
      fireEvent.click(await screen.findByRole('button', { name: `${title}更多操作` }))
    }
    const blocked = await screen.findAllByRole('menuitem', { name: '删除' })
    expect(screen.queryByRole('menuitem', { name: '下架' })).not.toBeInTheDocument()
    expect(blocked.every(disabled)).toBe(true)
    fireEvent.click(await screen.findByRole('button', { name: '我的下架公告更多操作' }))
    const usable = (await screen.findAllByRole('menuitem', { name: '删除' })).filter(item => !disabled(item))
    expect(usable).toHaveLength(1)
    fireEvent.click(usable[0])
    expect(remove).not.toHaveBeenCalled()
    fireEvent.click(await screen.findByRole('button', { name: '确认删除' }))
    await waitFor(() => expect(remove).toHaveBeenCalledWith(21))
  })

  it('关闭未发布的编辑器会删除已建的暂存草稿', async () => {
    vi.spyOn(managementApi, 'create').mockResolvedValue({ ...source, id: 21, version: 1, status: 'DRAFT' })
    vi.spyOn(managementApi, 'publish').mockRejectedValue(new Error('暂时无法发布'))
    const remove = vi.spyOn(managementApi, 'remove').mockResolvedValue(undefined)
    const close = vi.fn()
    render(<AnnouncementEditor copy={false} options={options} onClose={close} onSaved={vi.fn()} />)
    fireEvent.change(screen.getByRole('textbox', { name: '公告标题' }), { target: { value: '收货要求' } })
    const user = userEvent.setup()
    const textbox = await screen.findByRole('textbox', { name: '公告正文' })
    act(() => textbox.focus())
    await user.paste('请留存记录')
    fireEvent.click(radio('全部 ODM/OEMA 公司'))
    click('发布')
    click('确认发布')
    expect(await screen.findByText('暂时无法发布')).toBeVisible()
    click('返回编辑')
    click('取消')
    click('放弃并关闭')
    await waitFor(() => expect(close).toHaveBeenCalledOnce())
    expect(remove).toHaveBeenCalledWith(21)
  })

  it('新公告预填上次的内部范围，默认不对外发布，改选指定时带出上次的公司（已不存在的剔除）', async () => {
    window.localStorage.setItem('yf:announcement-audience:anonymous', JSON.stringify({
      internalScope: 'SELECTED', externalScope: 'SELECTED', departmentIds: [7, 99], companyIds: [8, 77],
    }))
    render(<AnnouncementEditor copy={false} options={options} onClose={vi.fn()} onSaved={vi.fn()} />)
    expect(radio('指定部门')).toBeChecked()
    expect(radio('不对外发布')).toBeChecked()
    fireEvent.click(radio('指定 ODM/OEMA 公司'))
    expect(screen.getAllByText('甲公司').length).toBeGreaterThan(0)
  })

  it('发布成功后记住范围，下次新建公告直接带出', async () => {
    vi.spyOn(managementApi, 'create').mockResolvedValue({ ...source, id: 21, version: 1, status: 'DRAFT' })
    vi.spyOn(managementApi, 'publish').mockResolvedValue(undefined)
    const saved = vi.fn()
    render(<AnnouncementEditor copy={false} options={options} onClose={vi.fn()} onSaved={saved} />)
    fireEvent.change(screen.getByRole('textbox', { name: '公告标题' }), { target: { value: '收货要求' } })
    const user = userEvent.setup()
    const textbox = await screen.findByRole('textbox', { name: '公告正文' })
    act(() => textbox.focus())
    await user.paste('请留存记录')
    fireEvent.click(radio('全体内部人员'))
    fireEvent.click(radio('全部 ODM/OEMA 公司'))
    click('发布')
    click('确认发布')
    await waitFor(() => expect(saved).toHaveBeenCalledTimes(1))
    expect(JSON.parse(window.localStorage.getItem('yf:announcement-audience:anonymous') ?? '{}'))
      .toMatchObject({ internalScope: 'ALL', externalScope: 'ALL' })
  })

  it('没有填写内容时直接关闭，有内容时先确认是否放弃', async () => {
    const close = vi.fn()
    render(<AnnouncementEditor copy={false} options={options} onClose={close} onSaved={vi.fn()} />)
    fireEvent.change(screen.getByRole('textbox', { name: '公告标题' }), { target: { value: '写了一半' } })
    click('取消')
    expect(await screen.findByText('公告尚未发布，关闭后已填写的内容不会保留。')).toBeVisible()
    expect(close).not.toHaveBeenCalled()
    click('继续编辑')
    expect(close).not.toHaveBeenCalled()
  })

  it('空白的编辑器取消时不弹确认', async () => {
    const close = vi.fn()
    render(<AnnouncementEditor copy={false} options={options} onClose={close} onSaved={vi.fn()} />)
    click('取消')
    await waitFor(() => expect(close).toHaveBeenCalledOnce())
    expect(screen.queryByText('公告尚未发布，关闭后已填写的内容不会保留。')).not.toBeInTheDocument()
  })

  it('只调整已有附件顺序，关闭也要确认', async () => {
    const close = vi.fn()
    const original = { ...source, assets: ['第一份.pdf', '第二份.pdf'].map((fileName, i) => ({
      id: 61 + i, kind: 'ATTACHMENT', fileName, sizeBytes: 1024, contentType: 'application/pdf',
    })) }
    render(<AnnouncementEditor source={original} copy options={options} onClose={close} onSaved={vi.fn()} />)
    click('上移 第二份.pdf')
    click('取消')
    expect(await screen.findByText('公告尚未发布，关闭后已填写的内容不会保留。')).toBeVisible()
    expect(close).not.toHaveBeenCalled()
  })

  it('仅改可见范围也要确认放弃，继续编辑保留当前选择', async () => {
    const close = vi.fn()
    render(<AnnouncementEditor copy={false} options={options} onClose={close} onSaved={vi.fn()} />)
    fireEvent.click(radio('全体内部人员'))
    click('取消')
    expect(await screen.findByText('公告尚未发布，关闭后已填写的内容不会保留。')).toBeVisible()
    click('继续编辑')
    expect(close).not.toHaveBeenCalled()
    expect(radio('全体内部人员')).toBeChecked()
  })
})
