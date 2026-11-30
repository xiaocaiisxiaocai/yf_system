import { useCallback } from 'react'
import { useSearchParams, type SetURLSearchParams } from 'react-router-dom'

/**
 * 把列表的筛选、页码等状态放进网址查询参数：刷新、从详情返回或复制链接后仍保持原样。
 * 与默认值相同的值不写进网址，保持地址简短。同一事件里连续的多次修改合并成一次 replace，
 * 不往浏览器历史里堆记录，也不会互相覆盖（React Router 的函数式更新读的是本次渲染的参数）。
 * 值和网址里已有的相同时不发起导航，避免无意义的整页重渲染。
 */
const pending = new Map<string, string | undefined>()
let scheduled = false

function enqueue(setParams: SetURLSearchParams, current: URLSearchParams, key: string, value: string | undefined) {
  const wanted = value === '' ? undefined : value
  // 同一轮里还有这个键的待写入值时必须覆盖它，哪怕和网址里现有的相同（A→B→A）。
  if (!pending.has(key) && (current.get(key) ?? undefined) === wanted) return
  pending.set(key, wanted)
  if (scheduled) return
  scheduled = true
  queueMicrotask(() => {
    scheduled = false
    const changes = [...pending]
    pending.clear()
    setParams((latest) => {
      const next = new URLSearchParams(latest)
      for (const [name, text] of changes) {
        if (text === undefined) next.delete(name)
        else next.set(name, text)
      }
      return next
    }, { replace: true })
  })
}

export function useUrlString(key: string, fallback = ''): [string, (value: string) => void] {
  const [params, setParams] = useSearchParams()
  const set = useCallback((value: string) => enqueue(setParams, params, key, value === fallback ? undefined : value), [setParams, params, key, fallback])
  return [params.get(key) ?? fallback, set]
}

export function useUrlOptional(key: string): [string | undefined, (value: string | undefined) => void] {
  const [params, setParams] = useSearchParams()
  const set = useCallback((value: string | undefined) => enqueue(setParams, params, key, value || undefined), [setParams, params, key])
  return [params.get(key) || undefined, set]
}

export function useUrlFlag(key: string): [boolean, (value: boolean) => void] {
  const [params, setParams] = useSearchParams()
  const set = useCallback((value: boolean) => enqueue(setParams, params, key, value ? '1' : undefined), [setParams, params, key])
  return [params.get(key) === '1', set]
}

export function useUrlNumber(key: string, fallback: number): [number, (value: number) => void] {
  const [params, setParams] = useSearchParams()
  const set = useCallback((value: number) => enqueue(setParams, params, key, value === fallback ? undefined : String(value)), [setParams, params, key, fallback])
  const parsed = Number(params.get(key))
  return [Number.isSafeInteger(parsed) && parsed > 0 ? parsed : fallback, set]
}

export function useUrlOneOf<T extends string>(key: string, allowed: readonly T[]): [T, (value: T) => void] {
  const [params, setParams] = useSearchParams()
  const first = allowed[0]
  const set = useCallback((value: T) => enqueue(setParams, params, key, value === first ? undefined : value), [setParams, params, key, first])
  const raw = params.get(key)
  return [(allowed as readonly string[]).includes(raw ?? '') ? (raw as T) : first, set]
}
