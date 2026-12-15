import { useEffect } from 'react'
import { create } from 'zustand'
import http from '../api/client'
import type { ApiResponses } from '../api/types'
import { useAuth } from '../store/auth'
import { OUTSOURCE_PERMISSIONS } from './outsourceNavigation'

const POLL_MS = 60_000

interface SendQueueState {
  /** Open outsourcing items that wait for a sender: never mailed, or changed since the last mail. */
  count: number
  /** Normalised codes of the outsourcing types someone else sends for this account (外发类型分管). */
  blockedTypeCodes: string[]
  refresh: () => Promise<void>
}

/** Mirrors the server's type-code key: the part before 【, upper-cased. */
export function normalizeTypeCode(code?: string | null) {
  const text = (code ?? '').trim()
  const bracket = text.indexOf('【')
  return (bracket > 0 ? text.slice(0, bracket).trim() : text).toUpperCase()
}

export function canViewSendQueue(permissions: readonly string[]) {
  return permissions.includes(OUTSOURCE_PERMISSIONS.view) && permissions.includes(OUTSOURCE_PERMISSIONS.send)
}

/** Shared by the business rail, the outsourcing menu and the list, so a send or "no notice" updates every badge at once. */
export const useSendQueue = create<SendQueueState>((set) => ({
  count: 0,
  blockedTypeCodes: [],
  refresh: async () => {
    if (!canViewSendQueue(useAuth.getState().permissions)) { set({ count: 0, blockedTypeCodes: [] }); return }
    const requestedFor = useAuth.getState().user?.id
    try {
      const response = await http.get<ApiResponses['GET /outsource/send-queue']>('/outsource/send-queue', { quietNetworkError: true } as never)
      // The account may have changed while the request was in flight; its answer belongs to someone else.
      if (useAuth.getState().user?.id !== requestedFor) return
      set({
        count: Number(response.data?.count) || 0,
        blockedTypeCodes: (response.data?.blockedTypeCodes ?? []).map(normalizeTypeCode),
      })
    } catch { /* Keep the last count; the next poll tries again. */ }
  },
}))

// A different (or no) signed-in account must never see the previous account's badge before its own first poll.
// (Unit tests that replace the auth store with a plain object have nothing to subscribe to.)
if (typeof useAuth.subscribe === 'function') {
  useAuth.subscribe((state, previous) => {
    if (state.user?.id !== previous.user?.id) useSendQueue.setState({ count: 0, blockedTypeCodes: [] })
  })
}

let subscribers = 0
let timer: ReturnType<typeof setInterval> | undefined
const refresh = () => { void useSendQueue.getState().refresh() }

/**
 * Keeps the count fresh while something shows it: once a minute and whenever the window regains focus. Several
 * components may use it at the same time; they share one timer.
 */
export function useSendQueuePolling(enabled: boolean) {
  useEffect(() => {
    if (!enabled) return
    subscribers += 1
    if (subscribers === 1) {
      refresh()
      timer = setInterval(refresh, POLL_MS)
      window.addEventListener('focus', refresh)
    }
    return () => {
      subscribers -= 1
      if (subscribers === 0) {
        clearInterval(timer)
        window.removeEventListener('focus', refresh)
      }
    }
  }, [enabled])
}

/** Resets module-level send-queue polling state between Vitest runs. */
export function resetSendQueueForTests() {
  subscribers = 0
  if (timer !== undefined) {
    clearInterval(timer)
    timer = undefined
  }
  if (typeof window !== 'undefined') window.removeEventListener('focus', refresh)
  useSendQueue.setState({ count: 0, blockedTypeCodes: [] })
}

/** The list filtered to what waits for a sender, opened from a badge. */
export const SEND_QUEUE_PATH = '/outsource/items?sendQueue=1'
