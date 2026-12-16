import { createContext, useContext, useEffect } from 'react'

/** Report a renderer outcome only when a caller is collecting one. Byte delivery alone is insufficient. */
export const PreviewOutcomeContext = createContext<((result: 'success' | 'failure') => void) | null>(null)

export function usePreviewOutcome(state: 'loading' | 'ready' | 'error') {
  const report = useContext(PreviewOutcomeContext)
  useEffect(() => {
    if (state !== 'loading') report?.(state === 'ready' ? 'success' : 'failure')
  }, [report, state])
}
