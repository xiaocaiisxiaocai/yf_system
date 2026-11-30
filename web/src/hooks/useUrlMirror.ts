import { useEffect } from 'react'
import { useSearchParams } from 'react-router-dom'

/**
 * 把页面自己持有的状态（序列化成字符串）镜像到网址查询参数：状态变了就 replace 网址，刷新后由页面从网址恢复。
 * 空串表示“没有这一项”，会从网址里去掉；与网址里已有值相同时不导航。
 */
export function useUrlMirror(values: Record<string, string>) {
  const [params, setParams] = useSearchParams()
  const signature = JSON.stringify(values)
  const current = JSON.stringify(Object.keys(values).map((key) => params.get(key) ?? ''))
  useEffect(() => {
    const wanted = JSON.parse(signature) as Record<string, string>
    if (JSON.stringify(Object.keys(wanted).map((key) => wanted[key])) === current) return
    setParams((latest) => {
      const next = new URLSearchParams(latest)
      for (const [key, value] of Object.entries(wanted)) {
        if (value) next.set(key, value)
        else next.delete(key)
      }
      return next
    }, { replace: true })
  }, [signature, current, setParams])
}
