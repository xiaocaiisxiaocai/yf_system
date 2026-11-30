import { useCallback } from 'react'
import { useSearchParams } from 'react-router-dom'

/**
 * 页签同步到网址的 `?tab=`：刷新、从详情返回或复制链接后仍停在同一个页签。
 * 网址里的值不在 `keys` 中（含没有）时回到第一项；切换用 replace，不往历史里堆页签记录。
 */
export function useUrlTab<T extends string>(keys: readonly T[], param = 'tab'): [T, (next: T) => void] {
  const [params, setParams] = useSearchParams()
  const raw = params.get(param)
  const active = (keys as readonly string[]).includes(raw ?? '') ? (raw as T) : keys[0]
  const setActive = useCallback((next: T) => {
    setParams((current) => {
      const copy = new URLSearchParams(current)
      if (next === keys[0]) copy.delete(param)
      else copy.set(param, next)
      return copy
    }, { replace: true })
  }, [keys, param, setParams])
  return [active, setActive]
}
