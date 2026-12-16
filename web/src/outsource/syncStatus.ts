import { useEffect, useRef } from 'react'
import { Message } from '@arco-design/web-react'
import type { ApiResponses } from '../api/types'

type SyncStatus = ApiResponses['GET /outsource/sync-status']

export function notifySyncResult(status: SyncStatus) {
  if (status.running) {
    Message.info('同步已提交，可继续操作')
    return
  }
  const report = status.lastReport
  if (report?.failed || status.lastMissing || report?.unprocessed) {
    const ok = report?.succeeded ?? Math.max(0, status.lastProcessed - status.lastMissing)
    Message.warning(`成功 ${ok}，失败 ${report?.failed ?? 0}，IPMS 查无 ${status.lastMissing}，未处理 ${report?.unprocessed ?? 0}`)
  } else if (status.lastError) {
    Message.error(status.lastError)
  } else {
    Message.success(`已同步 ${report?.succeeded ?? status.lastProcessed} 条，${status.lastChanged} 条有变更`)
  }
}

export function useSyncPolling(status: SyncStatus | null, refreshStatus: () => Promise<void>) {
  const previousRun = useRef<string | null>(null)
  useEffect(() => {
    if (!status) return
    if (status.running) {
      previousRun.current = status.runId
      return
    }
    if (previousRun.current && previousRun.current === status.runId) notifySyncResult(status)
    previousRun.current = null
  }, [status])

  const interval = status?.running ? 3000 : status?.workerEnabled && status.ipmsConfigured && status.pendingImports > 0 ? 15000 : 0
  useEffect(() => {
    if (!interval) return
    let active = true
    let polling = false
    let timer: ReturnType<typeof setTimeout> | undefined
    const isHidden = () => document.hidden || document.visibilityState === 'hidden'
    const clearTimer = () => {
      if (timer !== undefined) {
        clearTimeout(timer)
        timer = undefined
      }
    }
    const schedule = () => {
      clearTimer()
      if (!active || isHidden() || polling) return
      timer = setTimeout(() => {
        timer = undefined
        void tick()
      }, interval)
    }
    const tick = async () => {
      if (!active || isHidden() || polling) return
      polling = true
      try {
        await refreshStatus()
      } catch {
        // 后台轮询静默忽略单次失败，等待下一轮重试。
      } finally {
        polling = false
        if (active && !isHidden()) schedule()
      }
    }
    const onVisibility = () => {
      if (isHidden()) {
        clearTimer()
        return
      }
      if (!polling) {
        clearTimer()
        void tick()
      }
    }
    schedule()
    document.addEventListener('visibilitychange', onVisibility)
    return () => {
      active = false
      clearTimer()
      document.removeEventListener('visibilitychange', onVisibility)
    }
  }, [interval, refreshStatus])
}
