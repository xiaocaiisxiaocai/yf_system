import { useEffect } from 'react'
import { act, render } from '@testing-library/react'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { describe, expect, it } from 'vitest'
import { useUrlMirror } from '../hooks/useUrlMirror'
import { useUrlTab } from '../hooks/useUrlTab'

const TABS = ['smtp', 'rules', 'logs'] as const
const seen: { search: string; key: string; tab: string; setTab: (tab: (typeof TABS)[number]) => void } = {
  search: '', key: '', tab: '', setTab: () => {},
}

function TabProbe() {
  const [tab, setTab] = useUrlTab(TABS)
  const location = useLocation()
  useEffect(() => { Object.assign(seen, { search: location.search, key: location.key, tab, setTab }) })
  return null
}

function MirrorProbe({ values }: { values: Record<string, string> }) {
  useUrlMirror(values)
  const location = useLocation()
  useEffect(() => { Object.assign(seen, { search: location.search, key: location.key }) })
  return null
}

describe('useUrlTab', () => {
  it('网址里没有或不认识的页签回到第一项', () => {
    render(<MemoryRouter initialEntries={['/sys']}><TabProbe /></MemoryRouter>)
    expect(seen.tab).toBe('smtp')
    render(<MemoryRouter initialEntries={['/sys?tab=nope']}><TabProbe /></MemoryRouter>)
    expect(seen.tab).toBe('smtp')
  })

  it('认识的页签从网址恢复；切换写入网址，切回第一项则去掉参数，其他参数保留', async () => {
    render(<MemoryRouter initialEntries={['/sys?tab=rules&q=a']}><TabProbe /></MemoryRouter>)
    expect(seen.tab).toBe('rules')
    await act(async () => { seen.setTab('logs') })
    expect(seen.tab).toBe('logs')
    expect(new URLSearchParams(seen.search).get('tab')).toBe('logs')
    expect(new URLSearchParams(seen.search).get('q')).toBe('a')
    await act(async () => { seen.setTab('smtp') })
    expect(new URLSearchParams(seen.search).has('tab')).toBe(false)
    expect(new URLSearchParams(seen.search).get('q')).toBe('a')
  })
})

describe('useUrlMirror', () => {
  it('把非空状态写进网址，空串从网址里去掉', async () => {
    const view = render(<MemoryRouter initialEntries={['/log?kind=old&x=1']}><MirrorProbe values={{ kind: 'audit', range: '7d' }} /></MemoryRouter>)
    await act(async () => {})
    expect(new URLSearchParams(seen.search).get('kind')).toBe('audit')
    expect(new URLSearchParams(seen.search).get('range')).toBe('7d')
    expect(new URLSearchParams(seen.search).get('x')).toBe('1')
    view.rerender(<MemoryRouter initialEntries={['/log?kind=old&x=1']}><MirrorProbe values={{ kind: '', range: '7d' }} /></MemoryRouter>)
    await act(async () => {})
    expect(new URLSearchParams(seen.search).has('kind')).toBe(false)
  })

  it('状态与网址已一致时不发起导航', async () => {
    render(<MemoryRouter initialEntries={['/log?kind=audit']}><MirrorProbe values={{ kind: 'audit', range: '' }} /></MemoryRouter>)
    const before = seen.key
    await act(async () => {})
    expect(seen.key).toBe(before)
  })
})
