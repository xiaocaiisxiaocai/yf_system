import { createContext, useContext, useEffect, type ReactNode } from 'react'

/** Section switch of a merged page (see OemHubs); null when the page stands alone. */
export const HubSwitcherContext = createContext<ReactNode>(null)

/** Placed first in a page toolbar so merged pages keep the same single-card layout. */
export function useHubSwitcher(): ReactNode {
  return useContext(HubSwitcherContext)
}

/** 合并页签里的页面登记「有没有未保存的修改」，切换页签前由 TabHub 据此确认。 */
export const HubDirtyContext = createContext<((dirty: boolean) => void) | null>(null)

export function useHubDirty(dirty: boolean) {
  const report = useContext(HubDirtyContext)
  useEffect(() => {
    if (!report) return undefined
    report(dirty)
    return () => report(false)
  }, [report, dirty])
}
