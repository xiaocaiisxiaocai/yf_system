import { useCallback } from 'react'
import { useNavigate } from 'react-router-dom'

/**
 * 详情页的「返回」：站内有上一页就原路退回（保留列表的筛选和页码），
 * 直接打开地址或刷新后没有上一页，才去指定的兜底页面。
 */
export function useGoBack(fallback: string) {
  const navigate = useNavigate()
  return useCallback(() => {
    const state = window.history.state as { idx?: unknown } | null
    const hasPriorEntry = typeof state?.idx === 'number' ? state.idx > 0 : window.history.length > 1
    if (hasPriorEntry) navigate(-1)
    else navigate(fallback, { replace: true })
  }, [navigate, fallback])
}
