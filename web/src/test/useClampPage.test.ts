import { renderHook } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { lastPageOf, useClampPage } from '../hooks/useClampPage'

describe('useClampPage', () => {
  it('lastPageOf 至少 1 页', () => {
    expect(lastPageOf(0, 10)).toBe(1)
    expect(lastPageOf(21, 10)).toBe(3)
  })

  it('页码超出总页数时退回最后一页', () => {
    const setPage = vi.fn()
    renderHook(() => useClampPage(5, 10, setPage, { total: 21, pageSize: 10 }))
    expect(setPage).toHaveBeenCalledWith(3)
  })

  it('页码有效、或还没有数据时不改页码', () => {
    const setPage = vi.fn()
    renderHook(() => useClampPage(3, 10, setPage, { total: 21, pageSize: 10 }))
    renderHook(() => useClampPage(9, 10, setPage, undefined))
    expect(setPage).not.toHaveBeenCalled()
  })

  it('服务端未回传 pageSize 时用本地 pageSize', () => {
    const setPage = vi.fn()
    renderHook(() => useClampPage(4, 20, setPage, { total: 30 }))
    expect(setPage).toHaveBeenCalledWith(2)
  })
})
