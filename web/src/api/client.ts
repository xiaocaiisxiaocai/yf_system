import axios from 'axios'
import type { AxiosError, AxiosRequestConfig } from 'axios'
import { Message } from '@arco-design/web-react'
import { useAuth, type AuthLoginResponse, type AuthProfileResponse } from '../store/auth'
import type { ApiErrorResponse } from './generated/api-types'
import { isQuietRequestError } from './quietRequest'
import { noteServerBuild } from './appBuild'

export const http = axios.create({ baseURL: '/api/v1', timeout: 60000 })

export class SessionChangedError extends Error {
  constructor(message = '登录状态已变化，请重新操作') {
    super(message)
    this.name = 'SessionChangedError'
  }
}

let refreshing: Promise<RefreshOutcome> | null = null
let refreshingGeneration: number | undefined
let retryingBoot: Promise<void> | null = null
const PROFILE_REFRESH_COOLDOWN_MS = 5_000
type ProfileRefresh = { generation: number; token: string; promise: Promise<void> }
let refreshingProfile: ProfileRefresh | null = null
let lastProfileRefresh: { key: string; at: number; forbidden: boolean } | null = null
export type QuietRequestConfig = AxiosRequestConfig & {
  /** 仅抑制可重试的网络、超时、限流和服务端错误提示；鉴权与权限错误仍正常处理。 */
  quietNetworkError?: boolean
  /** 调用方自行汇总展示业务拒绝（400/403/404/413/422）时抑制逐条提示；鉴权、会话冲突仍正常处理。 */
  quietClientError?: boolean
  /** 调用方自行处理 409/40903（载入最新内容后保留用户修改）时抑制提示；其他 409 仍正常提示。 */
  quietVersionConflict?: boolean
  /** 调用方自行重试或汇总展示任何 409 时抑制逐次提示。 */
  quietConflict?: boolean
  /** 发出请求时期望的登录代际。缺省时拦截器写入当前代际；与当前代际不一致则拒绝发送。 */
  authGeneration?: number
}
type SessionConfig = QuietRequestConfig & { _retried?: boolean }
const isCurrentSession = (config?: SessionConfig) => !config || config.authGeneration === useAuth.getState().generation

const NON_REFRESHABLE_AUTH_PATHS = ['/auth/login', '/auth/refresh', '/auth/logout', '/auth/password']
function isNonRefreshableAuthRequest(url?: string): boolean {
  if (!url) return false
  const path = url.split('?')[0].replace(/\/+$/, '')
  return NON_REFRESHABLE_AUTH_PATHS.some((excluded) => path === excluded || path.endsWith(excluded))
}

export function extractBearerToken(headers: unknown): string | null {
  if (!headers || typeof headers !== 'object') return null
  const headerObj = headers as { get?: (name: string) => unknown; Authorization?: unknown; authorization?: unknown }
  const raw = typeof headerObj.get === 'function'
    ? headerObj.get('Authorization')
    : (headerObj.Authorization ?? headerObj.authorization)
  if (typeof raw !== 'string') return null
  const match = /^Bearer\s+(.+)$/i.exec(raw.trim())
  return match ? match[1] : null
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value)
const isNonEmptyString = (value: unknown): value is string => typeof value === 'string' && value.trim().length > 0
const isStringArray = (value: unknown): value is string[] =>
  Array.isArray(value) && value.every((item) => typeof item === 'string')
const hasTokenEnvelope = (value: Record<string, unknown>): boolean =>
  isNonEmptyString(value.accessToken) && typeof value.expiresAt === 'number'
  && Number.isSafeInteger(value.expiresAt) && value.expiresAt > 0

function isAuthProfileResponse(value: unknown): value is AuthProfileResponse {
  if (!isRecord(value) || !isRecord(value.user)) return false
  const user = value.user
  return typeof user.id === 'number' && Number.isFinite(user.id) && user.id > 0
    && isNonEmptyString(user.employeeNo) && isNonEmptyString(user.realName)
    && typeof user.email === 'string' && (user.userType === 'INTERNAL' || user.userType === 'SUPPLIER')
    && (user.supplierId === null
      || (typeof user.supplierId === 'number' && Number.isFinite(user.supplierId) && user.supplierId > 0))
    && typeof user.isSystemAdmin === 'boolean'
    && typeof value.mustChangePassword === 'boolean'
    && isStringArray(value.permissions)
}

export function isAuthLoginResponse(value: unknown): value is AuthLoginResponse {
  if (!isRecord(value)) return false
  return isAuthProfileResponse(value) && hasTokenEnvelope(value)
}

/**
 * 同源标签共享 refresh cookie，必须在拿到浏览器锁后才发送旋转请求：两个标签同时用同一个旧 cookie 刷新，
 * 后到的一次会被服务端判为令牌重放并吊销整个会话。优先使用 Web Locks；它只在安全上下文（HTTPS/localhost）
 * 可用，内网 HTTP 部署时退回基于 localStorage 的租约锁。
 */
export function withAuthLock<T>(operation: () => Promise<T>, names: AuthLockNames = COLLABORATION_AUTH_LOCK): Promise<T> {
  if (typeof navigator !== 'undefined' && navigator.locks) {
    return navigator.locks.request(names.lock, operation)
  }
  return withStorageLease(operation, names.leaseKey)
}

/** 每个身份域轮换各自的 refresh cookie，使用独立的锁名，避免一个域的刷新卡住另一个域。 */
export interface AuthLockNames { lock: string; leaseKey: string }
export const COLLABORATION_AUTH_LOCK: AuthLockNames = { lock: 'yf-auth-session', leaseKey: 'yf:auth-refresh-lock' }
/** 刷新必须在租约内结束；持有期间持续续租，以覆盖后台标签计时器被节流的情况。 */
export const REFRESH_TIMEOUT_MS = 45_000
export const STORAGE_LEASE_MS = 90_000
const STORAGE_LEASE_RENEW_MS = 20_000
const STORAGE_LOCK_WAIT_MS = 95_000
const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms))

function readLease(key: string): { owner: string; expires: number } | null {
  const raw = window.localStorage.getItem(key)
  if (!raw) return null
  try {
    const value = JSON.parse(raw) as { owner?: unknown; expires?: unknown }
    return typeof value.owner === 'string' && typeof value.expires === 'number'
      ? { owner: value.owner, expires: value.expires }
      : null
  } catch {
    return null
  }
}

/**
 * localStorage 没有原子比较交换：写入后稍等再读回，只有读回仍是自己时才算拿到锁，
 * 足以把并发刷新串行化。存储不可用或等待超时时安全失败，绝不绕过锁执行旋转请求。
 */
export async function withStorageLease<T>(operation: () => Promise<T>, key = COLLABORATION_AUTH_LOCK.leaseKey): Promise<T> {
  if (typeof window === 'undefined') return operation()
  const owner = `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`
  const giveUpAt = Date.now() + STORAGE_LOCK_WAIT_MS
  for (;;) {
    let acquired = false
    try {
      const held = readLease(key)
      if (!held || held.expires <= Date.now()) {
        window.localStorage.setItem(key, JSON.stringify({ owner, expires: Date.now() + STORAGE_LEASE_MS }))
        await sleep(40)
        acquired = readLease(key)?.owner === owner
      }
    } catch {
      throw new Error('无法安全协调登录状态，请检查浏览器存储设置后重试')
    }
    if (acquired) {
      const renew = window.setInterval(() => {
        try {
          if (readLease(key)?.owner !== owner) return
          window.localStorage.setItem(key, JSON.stringify({ owner, expires: Date.now() + STORAGE_LEASE_MS }))
        } catch {
          // 当前租约仍覆盖刷新请求超时；后续等待方到期后会安全失败，不会无锁执行。
        }
      }, STORAGE_LEASE_RENEW_MS)
      try {
        return await operation()
      } finally {
        window.clearInterval(renew)
        try {
          if (readLease(key)?.owner === owner) window.localStorage.removeItem(key)
        } catch {
          // 租约到期后自然失效。
        }
      }
    }
    if (Date.now() >= giveUpAt) throw new Error('登录状态协调超时，请稍后重试')
    await sleep(60 + Math.random() * 120)
  }
}

function tokenExpiresSoon(token: string, minimumValiditySeconds = 60): boolean {
  try {
    const payload = token.split('.')[1]
    if (!payload) return false
    const normalized = payload.replace(/-/g, '+').replace(/_/g, '/')
    const decoded = JSON.parse(atob(normalized.padEnd(Math.ceil(normalized.length / 4) * 4, '='))) as { exp?: unknown }
    return typeof decoded.exp === 'number' && decoded.exp <= Math.floor(Date.now() / 1000) + minimumValiditySeconds
  } catch {
    return false
  }
}

/** 切回页面及收到权限拒绝时刷新资料，同一会话合并并发请求。 */
export async function refreshSessionPermissions(forbidden = false): Promise<void> {
  const { token, generation } = useAuth.getState()
  if (!token) return
  const key = `${generation}:${token}`
  const pending = refreshingProfile
  let promise: Promise<void>
  if (pending && pending.generation === generation && pending.token === token) {
    promise = pending.promise
  } else {
    // A recent background poll may predate a revocation. Only throttle a 403 against another 403.
    if (lastProfileRefresh?.key === key && (!forbidden || lastProfileRefresh.forbidden)
      && Date.now() - lastProfileRefresh.at < PROFILE_REFRESH_COOLDOWN_MS) {
      return
    }
    promise = axios
      .get<unknown>('/api/v1/auth/profile', { headers: { Authorization: `Bearer ${token}` }, timeout: 60000 })
      .then((response) => {
        if (useAuth.getState().generation === generation && useAuth.getState().token === token
          && isAuthProfileResponse(response.data)) {
          const current = useAuth.getState()
          const profile = response.data
          if (current.mustChangePassword === profile.mustChangePassword &&
              current.permissions.length === profile.permissions.length &&
              current.permissions.every((code, index) => code === profile.permissions[index]) &&
              JSON.stringify(current.user) === JSON.stringify(profile.user)) return
          current.setLogin({ ...profile, accessToken: token }, false)
        }
      })
      .catch(() => undefined)
      .finally(() => {
        if (useAuth.getState().generation === generation && useAuth.getState().token === token) {
          lastProfileRefresh = { key, at: Date.now(), forbidden }
        }
        setTimeout(() => {
          if (refreshingProfile?.promise === promise) refreshingProfile = null
        }, 0)
      })
    refreshingProfile = { generation, token, promise }
  }
  await promise
}

/**
 * ok: 已换到新令牌。rejected: 服务端明确拒绝（refresh cookie 失效、响应不符合契约），会话已结束。
 * unavailable: 网络、超时、429、5xx 或本地锁协调失败（也包括会话已被替换而放弃本次刷新）；
 * 40305: 当前网络被拒绝，携带服务端错误说明。两者都保留本地登录态，换网后可重试。
 */
type TemporaryRefreshFailure = 'unavailable' | { error: AxiosError<ApiErrorResponse>; message: string }
type RefreshOutcome = 'ok' | 'rejected' | TemporaryRefreshFailure

const NETWORK_SCOPE_ERROR_CODE = 40305
const REFRESH_UNAVAILABLE_MESSAGE = '网络错误，暂时无法恢复登录状态，请稍后重试'

function refreshFailureMessage(outcome: TemporaryRefreshFailure): string {
  return outcome === 'unavailable' ? REFRESH_UNAVAILABLE_MESSAGE : outcome.message
}

function classifyRefreshFailure(error: unknown): RefreshOutcome {
  if (!axios.isAxiosError<ApiErrorResponse>(error)) return 'unavailable'
  const status = error.response?.status
  if (status === 403 && error.response?.data?.code === NETWORK_SCOPE_ERROR_CODE) {
    const message = error.response.data.message
    return { error, message: isNonEmptyString(message) ? message : '该账号仅限内网访问' }
  }
  if (status === undefined || status === 408 || status === 425 || status === 429 || status >= 500) return 'unavailable'
  return 'rejected'
}

/** 单飞刷新：并发 401 共享同一次请求 */
async function tryRefresh(generation = useAuth.getState().generation): Promise<RefreshOutcome> {
  if (useAuth.getState().generation !== generation) return 'unavailable'
  if (!refreshing || refreshingGeneration !== generation) {
    refreshingGeneration = generation
    // 以发起刷新时的账号为准。同一次会话里资料接口可能先写回另一份用户快照，
    // 不能把那次写回误判成换号。
    const userIdAtStart = useAuth.getState().user?.id
    const pending = withAuthLock(async (): Promise<RefreshOutcome> => {
      if (useAuth.getState().generation !== generation) return 'unavailable'
      return axios
      .post<unknown>('/api/v1/auth/refresh', null, { withCredentials: true, timeout: REFRESH_TIMEOUT_MS })
      .then((r): RefreshOutcome => {
        if (useAuth.getState().generation !== generation) return 'unavailable'
        if (!isAuthLoginResponse(r.data)) return 'rejected'
        if (typeof userIdAtStart === 'number' && userIdAtStart !== r.data.user.id) {
          // 刷新结果换成了另一个账号：按新登录处理，不重放原来的请求。
          useAuth.getState().setLogin(r.data, true)
          return 'unavailable'
        }
        useAuth.getState().setLogin(r.data, false)
        return 'ok'
      })
    })
      .catch(classifyRefreshFailure)
      .finally(() => {
        setTimeout(() => { if (refreshing === pending) refreshing = null }, 0)
      })
    refreshing = pending
  }
  return refreshing
}

/** SignalR 可频繁索取 token；常态直接读内存，仅在 JWT 临近过期时进入单飞刷新。 */
export async function getRealtimeAccessToken(forceRefresh = false): Promise<string> {
  const before = useAuth.getState()
  if (!before.token) return ''
  if (forceRefresh || tokenExpiresSoon(before.token)) {
    const refreshed = await tryRefresh(before.generation)
    // 服务端明确拒绝即会话已结束：与普通请求一致地退出，而不是让实时通道无限重试。
    if (refreshed === 'rejected' && useAuth.getState().generation === before.generation) useAuth.getState().logout()
    if (refreshed !== 'ok') throw new Error(typeof refreshed === 'string' ? '实时协作登录状态刷新失败' : refreshed.message)
  }
  const after = useAuth.getState()
  if (after.generation !== before.generation || !after.token) throw new Error('实时协作会话已变化')
  return after.token
}

export function getApiErrorCode(error: unknown): number | undefined {
  if (!axios.isAxiosError<ApiErrorResponse>(error)) return undefined
  const code = error.response?.data?.code
  return typeof code === 'number' ? code : undefined
}

export { isVersionConflict } from './versionConflict'

export function isSafeLoginReturnPath(value: unknown): value is string {
  return typeof value === 'string' && value.startsWith('/') && !value.startsWith('//')
    && !value.includes('\\') && ![...value].some((character) => character.charCodeAt(0) <= 32)
}

/** The OEM portal owns a separate account, refresh cookie and cross-tab session. */
export function isOemPortalPath(pathname: string): boolean {
  return pathname === '/oem-portal' || pathname.startsWith('/oem-portal/')
}

export function buildLoginRedirectHref(pathname: string, search = '', hash = ''): string {
  const candidate = `${pathname}${search}${hash}`
  const from = isSafeLoginReturnPath(candidate) ? candidate : '/'
  return `/login?from=${encodeURIComponent(from)}`
}

/** 启动引导：有持久化用户但内存无 token 时，用 refresh cookie 静默换新 */
export async function bootAuth(): Promise<void> {
  const s = useAuth.getState()
  const generation = s.generation
  if (s.booted) return
  if (s.user && !s.token) {
    const outcome = await tryRefresh(generation)
    if (useAuth.getState().generation === generation) {
      // 只有服务端明确拒绝才清空持久化用户态；网络或服务暂时不可用时保留，允许手动重试恢复。
      if (outcome === 'rejected') useAuth.getState().logout()
      else if (outcome !== 'ok') {
        useAuth.getState().setBootUnavailable(true)
        Message.error(refreshFailureMessage(outcome))
      }
    }
  }
  useAuth.getState().setBooted(true)
}

/** 启动恢复暂时不可用时的手动重试入口，带单飞防重入保护。 */
export async function retryBootAuth(): Promise<void> {
  if (retryingBoot) return retryingBoot
  const task = (async () => {
    const state = useAuth.getState()
    if (state.token) {
      if (state.bootUnavailable) state.setBootUnavailable(false)
      return
    }
    if (!state.user) {
      state.setBootUnavailable(false)
      return
    }
    const generation = state.generation
    const outcome = await tryRefresh(generation)
    if (useAuth.getState().generation !== generation) return
    if (outcome === 'ok') {
      useAuth.getState().setBootUnavailable(false)
    } else if (outcome === 'rejected') {
      useAuth.getState().logout()
    } else {
      useAuth.getState().setBootUnavailable(true)
      Message.error(refreshFailureMessage(outcome))
    }
  })().finally(() => {
    if (retryingBoot === task) retryingBoot = null
  })
  retryingBoot = task
  return task
}

http.interceptors.request.use((config) => {
  const sessionConfig = config as typeof config & SessionConfig
  sessionConfig.authGeneration ??= useAuth.getState().generation
  if (!isCurrentSession(sessionConfig)) throw new SessionChangedError()
  const token = useAuth.getState().token
  if (token) config.headers.Authorization = `Bearer ${token}`
  return config
})

http.interceptors.response.use(
  (resp) => {
    noteServerBuild(resp.headers)
    if (!isCurrentSession(resp.config)) throw new SessionChangedError()
    return resp
  },
  async (error: SessionChangedError | AxiosError<{ code?: number; message?: string; requestId?: string }>) => {
    if (error instanceof SessionChangedError) return Promise.reject(error)
    noteServerBuild(error.response?.headers)
    if (error.code === 'ERR_CANCELED') return Promise.reject(error)
    const cfg = error.config as SessionConfig
    if (!isCurrentSession(cfg)) return Promise.reject(error)
    const status = error.response?.status
    const biz = error.response?.data?.code
    // A late collaboration request must not refresh, clear or redirect the independent OEM realm.
    // Re-read the pathname after every await because the user may enter the portal while refresh is pending.
    if (status === 401 && !isOemPortalPath(location.pathname) && cfg && !cfg._retried && !isNonRefreshableAuthRequest(cfg.url)) {
      cfg._retried = true
      const sentToken = extractBearerToken(cfg.headers)
      const currentToken = useAuth.getState().token
      if (sentToken !== null && currentToken && currentToken !== sentToken) {
        return http(cfg)
      }
      const outcome = await tryRefresh(cfg.authGeneration)
      if (!isCurrentSession(cfg)) return Promise.reject(error)
      if (isOemPortalPath(location.pathname)) return Promise.reject(error)
      if (outcome === 'ok') return http(cfg)
      if (outcome !== 'rejected') {
        Message.error(refreshFailureMessage(outcome))
        return Promise.reject(outcome === 'unavailable' ? error : outcome.error)
      }
    }
    if (status === 401 && !isOemPortalPath(location.pathname)) {
      useAuth.getState().logout()
      if (location.pathname !== '/login') {
        location.href = buildLoginRedirectHref(location.pathname, location.search, location.hash)
        return Promise.reject(error)
      }
    }
    // 40303 需先改密：写入状态由 Guard 跳转至强制改密页，避免整页刷新丢失内存令牌
    if (biz === 40303 && !isOemPortalPath(location.pathname) && location.pathname !== '/change-password') {
      useAuth.setState({ mustChangePassword: true })
    }
    if (status === 403 && biz !== 40303 && biz !== NETWORK_SCOPE_ERROR_CODE && !cfg?.url?.includes('/auth/profile')) {
      // 资料刷新放到后台（内部已去重并吞掉失败）：调用方立即拿到原始 403，不被最长 60 秒的资料请求拖住。
      void refreshSessionPermissions(true)
    }
    const connectionMessage = error.code === 'ERR_NETWORK'
      ? '网络连接失败，请稍后重试'
      : error.code === 'ECONNABORTED' ? '请求超时，请稍后重试' : undefined
    // 没有服务端文案时（例如代理返回的 HTML 错误页）不展示 axios 的英文状态句。
    const statusMessage = status === 403 ? '当前账号无此操作权限'
      : typeof status === 'number' ? `请求失败（${status}），请稍后重试` : undefined
    const baseMsg = error.response?.data?.message || connectionMessage || statusMessage || '网络错误'
    // 服务端 500 附带请求编号，便于用户反馈时对照服务器日志与操作日志。
    const requestId = status === 500 ? error.response?.data?.requestId : undefined
    const msg = requestId ? `${baseMsg}（请求编号：${requestId}）` : baseMsg
    // 40303 由跳转承载
    if (biz !== 40303 && !isQuietRequestError(error)) Message.error(msg)
    return Promise.reject(error)
  }
)

export default http
