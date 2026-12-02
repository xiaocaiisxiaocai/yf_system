import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import http from '../../api/client'
import ContactSheetPanel from '../../outsource/contactSheet/ContactSheetPanel'

const person = (id: number, name: string) => ({ personId: id, kind: 'PERSON', name, phone: '1380000000' + id, email: null, wechat: null, scopeType: 'INTERNAL', status: 'ACTIVE' })
const row = (id: number, project: string) => ({
  id, sortNo: id * 10, project, internalNote: '内部', groupChat: '', remark: '', version: 1,
  internalWindow: [person(1, '窗口甲')], internalManager: [], vendorWindow: [], vendorManager: [],
})
const sheet = (rows = [row(1, '电控'), row(2, '机构')]) => ({ vendorId: 7, vendorName: '甲厂商', handoffText: '串接说明', handoffVersion: 1, rows, canManage: true })

function mockGet(rows = [row(1, '电控'), row(2, '机构')]) {
  vi.spyOn(http, 'get').mockImplementation(async (url: string) => {
    if (url.endsWith('/sheet')) return { data: sheet(rows) }
    return { data: { people: [], vendors: [{ id: 7, name: '甲厂商', status: 'ACTIVE' }, { id: 8, name: '乙厂商', status: 'ACTIVE' }] } }
  })
}

describe('ContactSheetPanel', () => {
  afterEach(() => { vi.restoreAllMocks() })

  it('read-only users see the sheet without edit actions', async () => {
    mockGet()
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage={false} />)
    expect(await screen.findByText('串接说明')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '新增项目' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: '导出联络表' })).toBeInTheDocument()
  })

  it('managers reorder rows through the order endpoint', async () => {
    mockGet()
    const put = vi.spyOn(http, 'put').mockResolvedValue({ data: {} })
    const user = userEvent.setup()
    render(<ContactSheetPanel vendorId={7} vendorName="甲厂商" canManage />)
    await screen.findByText('串接说明')
    await user.click(screen.getAllByRole('button', { name: '下移' })[0])
    await waitFor(() => expect(put).toHaveBeenCalledWith('/outsource/contacts/vendors/7/rows/order', { rowIds: [2, 1] }))
  })
})
