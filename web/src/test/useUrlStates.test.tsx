import { useEffect } from 'react'
import { act, render } from '@testing-library/react'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { describe, expect, it } from 'vitest'
import { useUrlFlag, useUrlNumber, useUrlString } from '../hooks/useUrlStates'

interface Api { setQ: (v: string) => void; setPage: (v: number) => void; setMine: (v: boolean) => void; key: string; search: string }
const holder: { current: Api | null } = { current: null }
const get = () => holder.current!

function Probe() {
  const [, setQ] = useUrlString('q')
  const [, setPage] = useUrlNumber('page', 1)
  const [, setMine] = useUrlFlag('mine')
  const location = useLocation()
  useEffect(() => { holder.current = { setQ, setPage, setMine, key: location.key, search: location.search } })
  return null
}

const flush = () => act(async () => { await Promise.resolve() })

describe('网址状态 hooks', () => {
  it('同一轮里的多次修改合并成一次导航，且互不覆盖', async () => {
    render(<MemoryRouter initialEntries={['/list']}><Probe /></MemoryRouter>)
    await act(async () => { get().setQ('abc'); get().setPage(3); get().setMine(true) })
    await flush()
    expect(new URLSearchParams(get().search).toString()).toBe('q=abc&page=3&mine=1')
  })

  it('取值与默认值相同时不写网址；与网址里已有的值相同时不发起导航', async () => {
    render(<MemoryRouter initialEntries={['/list?q=abc&page=3']}><Probe /></MemoryRouter>)
    const before = get().key
    await act(async () => { get().setQ('abc'); get().setPage(3) })
    await flush()
    expect(get().key).toBe(before)

    await act(async () => { get().setPage(1) })
    await flush()
    expect(get().search).toBe('?q=abc')
  })

  it('同一轮里先改后改回，以最后一次为准', async () => {
    render(<MemoryRouter initialEntries={['/list']}><Probe /></MemoryRouter>)
    await act(async () => { get().setPage(2); get().setPage(1) })
    await flush()
    expect(get().search).toBe('')
  })
})
