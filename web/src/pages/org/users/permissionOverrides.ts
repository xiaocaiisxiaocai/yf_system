import { useEffect, useState } from 'react'
import http, { type QuietRequestConfig } from '../../../api/client'
import { SCOPE_DOMAINS } from '../../../components/dataScope'
import type { ApiResponses } from '../../../api/types'

export type UserAccess = ApiResponses['GET /admin/users/{id}/access']
export type OverrideValues = Record<number, 'GRANT' | 'DENY'>

export const overridesOf = (access: UserAccess): OverrideValues => Object.fromEntries(
  access.permissions.filter((item) => item.override).map((item) => [item.id, item.override as 'GRANT' | 'DENY']))

export const sameOverrides = (a: OverrideValues, b: OverrideValues) => {
  const keys = new Set([...Object.keys(a), ...Object.keys(b)].map(Number))
  return [...keys].every((key) => a[key] === b[key])
}

export const overridePayload = (overrides: OverrideValues) =>
  Object.entries(overrides).map(([id, effect]) => ({ permissionId: Number(id), effect }))

type PreviewRow = ApiResponses['POST /admin/users/scope-preview'][number]
const quiet = { quietNetworkError: true } as QuietRequestConfig

/** 只展示属于当前草稿的结果。切换角色或重试时即使旧请求后到也不覆盖新预览。 */
export function useAccessPreview(userId: number | undefined, roleId: number | undefined, onLoaded: (access: UserAccess) => void) {
  const [result, setResult] = useState<{ roleId?: number; access?: UserAccess }>()
  const [attempt, retry] = useState(0)
  useEffect(() => {
    if (!userId) return
    let active = true
    http.get<UserAccess>(`/admin/users/${userId}/access`, {
      ...quiet, ...(roleId === undefined ? {} : { params: { roleId } }),
    }).then(({ data }) => {
      if (!active) return
      if (!Array.isArray(data?.permissions)) throw new Error('权限数据不完整')
      onLoaded(data)
      setResult({ roleId, access: data })
    }).catch(() => { if (active) setResult({ roleId }) })
    return () => { active = false }
  }, [userId, roleId, attempt, onLoaded])
  const current = result?.roleId === roleId ? result : undefined
  return {
    access: current?.access, failed: Boolean(current && !current.access),
    retry: () => { setResult(undefined); retry(n => n + 1) },
  }
}

/** 请求体仅包含影响范围的字段。账号、密码等资料不进入预览。 */
export function useScopePreview(body: string | null) {
  const [result, setResult] = useState<{ key: string; rows?: PreviewRow[] }>()
  const [attempt, retry] = useState(0)
  useEffect(() => {
    if (!body) return
    let active = true
    const timer = window.setTimeout(() => {
      http.post<PreviewRow[]>('/admin/users/scope-preview', JSON.parse(body), quiet)
        .then(({ data }) => {
          if (!active) return
          if (!Array.isArray(data) || SCOPE_DOMAINS.some(({ domain }) => !data.some(row => row.domain === domain)))
            throw new Error('范围预览不完整')
          setResult({ key: body, rows: data })
        })
        .catch(() => { if (active) setResult({ key: body }) })
    }, 100)
    return () => { active = false; window.clearTimeout(timer) }
  }, [body, attempt])
  const current = result?.key === body ? result : undefined
  return {
    rows: current?.rows, failed: Boolean(current && !current.rows),
    retry: () => { setResult(undefined); retry(n => n + 1) },
  }
}
