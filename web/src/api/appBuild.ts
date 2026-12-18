import { documentNavigation } from '../components/documentNavigation'
import { hasUnsavedChanges } from '../components/unsavedChanges'
import { hasActiveUpload } from '../components/uploadActivity'

/**
 * 发布新版本后，一直开着的标签页仍在运行旧代码，继续调用新版接口就会出现「加载失败」。
 * 构建时 index.html 带上 `<meta name="yf-build">`（`web/build-stamp.ts`），服务端在每个 /api 响应里
 * 回传已部署的版本（`X-Yf-Build`，`AppBuildStamp`）。两者不一致说明本页已过期：先提示，
 * 再在下一次切换页面这个安全时机自动刷新；有未保存的修改或正在上传时不自动刷新，只保留提示。
 * 开发服务器和没有部署前端的环境都没有版本号，永远不会触发。
 */
export const BUILD_HEADER = 'x-yf-build'
const BUILD_META = 'meta[name="yf-build"]'
const RELOAD_KEY = 'yf:stale-build-reload'

type Listener = () => void

let running: string | null | undefined
let newer: string | null = null
const listeners = new Set<Listener>()

function runningBuild(): string | null {
  if (running === undefined) running = document.querySelector(BUILD_META)?.getAttribute('content')?.trim() || null
  return running
}

function headerValue(headers: unknown): string | null {
  if (!headers || typeof headers !== 'object') return null
  const value = (headers as Record<string, unknown>)[BUILD_HEADER]
  return typeof value === 'string' && value.trim() ? value.trim() : null
}

/** 请求层在每个响应（成功或失败）上调用；只在服务端版本与本页不同时记下并通知。 */
export function noteServerBuild(headers: unknown) {
  const server = headerValue(headers)
  const own = runningBuild()
  if (!own || !server || server === own || server === newer) return
  newer = server
  for (const listener of listeners) listener()
}

/** 服务端已经是更新的版本时返回它的版本号，否则 null。 */
export function newerServerBuild(): string | null {
  return newer
}

export function subscribeNewerBuild(listener: Listener): () => void {
  listeners.add(listener)
  return () => { listeners.delete(listener) }
}

/**
 * 在安全时机（切换页面后）换成新版本。有未保存的修改、正在上传，或刚为同一个新版本刷新过仍未生效
 * （例如中间代理缓存了旧页面）时不刷新，返回 false，避免丢数据或反复刷新。
 */
export function reloadIntoNewerBuild(): boolean {
  if (!newer || hasUnsavedChanges() || hasActiveUpload()) return false
  try {
    if (sessionStorage.getItem(RELOAD_KEY) === newer) return false
    sessionStorage.setItem(RELOAD_KEY, newer)
  } catch {
    return false
  }
  documentNavigation.reload()
  return true
}

/** Resets the module state between Vitest runs. */
export function resetAppBuildForTests() {
  running = undefined
  newer = null
  listeners.clear()
}
