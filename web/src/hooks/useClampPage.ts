import { useEffect } from 'react'

/** 总数和每页条数能分成的页数，至少 1 页。 */
export const lastPageOf = (total: number, pageSize: number) => Math.max(1, Math.ceil(total / pageSize))

/**
 * 服务端分页列表：删除或筛选后总页数可能变少，当前页码超出时退回最后一页，避免停在一页空白上。
 * result 为已加载的一页（含 total 与服务端实际采用的 pageSize）；还没有数据时不动页码。
 */
export function useClampPage(
  page: number,
  pageSize: number,
  setPage: (page: number) => void,
  result: { total: number; pageSize?: number } | null | undefined,
) {
  const total = result?.total
  const effectiveSize = result?.pageSize || pageSize
  useEffect(() => {
    if (total === undefined) return
    const lastPage = lastPageOf(total, effectiveSize)
    if (page > lastPage) setPage(lastPage)
  }, [page, effectiveSize, total, setPage])
}
