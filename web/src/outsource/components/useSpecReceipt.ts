import { useCallback, useLayoutEffect, useRef } from 'react'

export type LoadBlob = (fileId: number, signal: AbortSignal, onProgress?: (loaded: number) => void) => Promise<{ data: Blob; headers: Record<string, unknown> }>
export type ReportEvent = (fileId: number, event: { action: 'preview' | 'download'; result: 'success' | 'failure'; ticket: string }) => Promise<unknown>

export function useSpecReceipt(loadBlob: LoadBlob, reportEvent: ReportEvent) {
  const pending = useRef<{ fileId: number; ticket: string } | null>(null)
  // Table refreshes recreate the per-row callbacks. Keep the open renderer and its receipt intact.
  const actions = useRef({ loadBlob, reportEvent })
  useLayoutEffect(() => { actions.current = { loadBlob, reportEvent } }, [loadBlob, reportEvent])
  const previewBlob = useCallback(async (fileId: number, signal: AbortSignal, onProgress?: (loaded: number) => void) => {
    pending.current = null
    const { data, headers } = await actions.current.loadBlob(fileId, signal, onProgress)
    const ticket = headers?.['x-spec-ticket']
    if (!signal.aborted && typeof ticket === 'string' && ticket) pending.current = { fileId, ticket }
    return data
  }, [])
  const report = useCallback((result: 'success' | 'failure') => {
    const attempt = pending.current
    if (!attempt) return
    pending.current = null
    // One receipt per delivered file, including retries. Reporting must not interrupt the preview.
    void actions.current.reportEvent(attempt.fileId, { action: 'preview', result, ticket: attempt.ticket }).catch(() => {})
  }, [])

  return { previewBlob, report }
}
