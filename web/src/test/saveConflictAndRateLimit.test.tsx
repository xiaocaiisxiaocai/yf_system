import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { AxiosError } from 'axios'
import { describe, expect, it, vi } from 'vitest'
import { EditDialog } from '../outsource/pages/ItemDialogs'
import type { FieldColumn, Item } from '../outsource/pages/itemListOptions'
import { waitOutRateLimit } from '../utils/waitOutRateLimit'

const mocks = vi.hoisted(() => ({ put: vi.fn(), list: vi.fn() }))
vi.mock('../api/client', () => ({ default: { put: mocks.put } }))
vi.mock('../outsource/itemRequests', () => ({ listOutsourceItems: mocks.list }))

const conflict = () => new AxiosError('conflict', undefined, undefined, undefined,
  { status: 409, data: { code: 40903 } } as never)

describe('保存冲突后重试', () => {
  it('换用最新版本号，改过的项保留输入，没改过的项跟随最新值', async () => {
    const item = { id: 5, workOrderNo: 'S1', outsourceDate: '2026-12-01', vendorId: 1, typeId: 2, status: 'NORMAL', remark: null, updatedAt: 'v1', customValues: {} } as unknown as Item
    const latest = { ...item, outsourceDate: '2026-12-09', status: 'PAUSED', remark: '别人写的备注', updatedAt: 'v2' }
    const fields = [{ key: 'outsourceDate' }, { key: 'status' }, { key: 'remark' }] as unknown as FieldColumn[]
    mocks.put.mockRejectedValueOnce(conflict()).mockResolvedValue({ data: {} })
    mocks.list.mockResolvedValue({ data: { list: [latest] } })
    const onConflict = vi.fn()
    const onSaved = vi.fn().mockResolvedValue(undefined)
    const user = userEvent.setup()
    render(<EditDialog item={item} vendors={[]} types={[]} fields={fields} onClose={() => {}} onSaved={onSaved} onConflict={onConflict} />)

    await user.type(await screen.findByRole('textbox', { name: '备注' }), '我写的备注')
    await user.click(screen.getByRole('button', { name: '保存' }))
    await waitFor(() => expect(onConflict).toHaveBeenCalledOnce())
    await user.click(screen.getByRole('button', { name: '保存' }))

    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce())
    expect(mocks.put.mock.calls[1][1]).toMatchObject({ outsourceDate: '2026-12-09', remark: '我写的备注', status: 'PAUSED', expectedUpdatedAt: 'v2' })
  })
})

describe('超过每分钟限次时等待后继续', () => {
  const limited = { response: { status: 429 } }

  it('429 等待后重发直到成功', async () => {
    const start = vi.fn().mockRejectedValueOnce(limited).mockRejectedValueOnce(limited).mockResolvedValue('ok')
    const pause = vi.fn().mockResolvedValue(undefined)
    await expect(waitOutRateLimit(start, undefined, pause)).resolves.toBe('ok')
    expect(pause).toHaveBeenCalledTimes(2)
  })

  it('其他错误不重试，一直限流时最终放弃且等待总长超过一分钟', async () => {
    const failed = { response: { status: 500 } }
    const once = vi.fn().mockRejectedValue(failed)
    await expect(waitOutRateLimit(once)).rejects.toBe(failed)
    expect(once).toHaveBeenCalledOnce()

    const pause = vi.fn().mockResolvedValue(undefined)
    await expect(waitOutRateLimit(vi.fn().mockRejectedValue(limited), undefined, pause)).rejects.toBe(limited)
    expect(pause.mock.calls.reduce((total, [ms]) => total + (ms as number), 0)).toBeGreaterThan(60_000)
  })
})
