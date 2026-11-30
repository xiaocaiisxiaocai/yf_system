import { act, renderHook } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { canWithdraw, useWithdrawClock } from '../hooks/useWithdrawClock'
import { useMediaQuery } from '../hooks/useMediaQuery'
import { newClientUuid } from '../utils/clientUuid'
import { mailReasonText, MAIL_REASON_LABELS } from '../utils/mailReasons'

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('canWithdraw', () => {
  it('只有截止时间还没到才可撤回', () => {
    const now = Date.parse('2026-11-30T10:00:00Z')
    expect(canWithdraw('2026-11-30T10:05:00Z', now)).toBe(true)
    expect(canWithdraw('2026-11-30T10:00:00Z', now)).toBe(false)
    expect(canWithdraw('2026-11-30T09:00:00Z', now)).toBe(false)
    expect(canWithdraw(null, now)).toBe(false)
    expect(canWithdraw(undefined, now)).toBe(false)
  })
})

describe('useWithdrawClock', () => {
  it('在最早的未到期截止时间刚过时重新渲染，之后不再计时', () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-11-30T10:00:00Z'))
    const deadlines = ['2026-11-30T10:00:30Z', '2026-11-30T10:05:00Z', null, 'bad']
    const { result } = renderHook(() => useWithdrawClock(deadlines))
    const start = result.current
    act(() => { vi.advanceTimersByTime(29_000) })
    expect(result.current).toBe(start)
    act(() => { vi.advanceTimersByTime(2_000) })
    expect(result.current).toBeGreaterThan(Date.parse('2026-11-30T10:00:30Z'))
  })

  it('没有未到期的截止时间时不设定时器', () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-11-30T10:00:00Z'))
    renderHook(() => useWithdrawClock(['2026-11-30T09:00:00Z', undefined]))
    expect(vi.getTimerCount()).toBe(0)
  })
})

describe('useMediaQuery', () => {
  it('不支持 matchMedia 时按不匹配处理', () => {
    vi.stubGlobal('matchMedia', undefined)
    expect(renderHook(() => useMediaQuery('(max-width: 767px)')).result.current).toBe(false)
  })

  it('跟随媒体查询的变化', () => {
    let matches = false
    const listeners = new Set<() => void>()
    vi.stubGlobal('matchMedia', () => ({
      get matches() { return matches },
      addEventListener: (_: string, fn: () => void) => listeners.add(fn),
      removeEventListener: (_: string, fn: () => void) => listeners.delete(fn),
    }))
    const { result, unmount } = renderHook(() => useMediaQuery('(max-width: 767px)'))
    expect(result.current).toBe(false)
    act(() => { matches = true; listeners.forEach((fn) => fn()) })
    expect(result.current).toBe(true)
    unmount()
    expect(listeners.size).toBe(0)
  })
})

describe('newClientUuid', () => {
  const V4 = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/

  it('优先使用 crypto.randomUUID', () => {
    vi.stubGlobal('crypto', { randomUUID: () => 'fixed-id' })
    expect(newClientUuid()).toBe('fixed-id')
  })

  it('没有 randomUUID（本地 HTTP）时用 getRandomValues 生成合法的 v4', () => {
    vi.stubGlobal('crypto', {
      getRandomValues: (bytes: Uint8Array) => { bytes.fill(0xff); return bytes },
    })
    const id = newClientUuid()
    expect(id).toMatch(V4)
    expect(id).toBe('ffffffff-ffff-4fff-bfff-ffffffffffff')
  })
})

describe('mailReasonText', () => {
  it('已知代码显示中文说明，未知代码原样显示，非字符串为空', () => {
    expect(mailReasonText('SMTP_UNAVAILABLE')).toBe(MAIL_REASON_LABELS.SMTP_UNAVAILABLE)
    expect(mailReasonText('  PENDING_EXPIRED ')).toBe(MAIL_REASON_LABELS.PENDING_EXPIRED)
    expect(mailReasonText('SOMETHING_NEW')).toBe('SOMETHING_NEW')
    expect(mailReasonText(null)).toBe('')
    expect(mailReasonText(42)).toBe('')
  })
})
