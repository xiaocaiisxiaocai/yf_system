import { DEFAULT_PAGE_SIZE } from '../../../components/tablePagination'
import { useCallback, useEffect, useState } from 'react'
import { useClampPage } from '../../../hooks/useClampPage'
import http from '../../../api/client'
import { useUrlNumber, useUrlOptional, useUrlString } from '../../../hooks/useUrlStates'
import { type PageResp } from '../../../api/types'
import type { ApiResponses } from '../../../api/types'
import type { Supplier } from '../components/supplierTypes'

export function useSupplierListState() {
  const [data, setData] = useState<PageResp<Supplier>>({ list: [], total: 0, page: 1, pageSize: DEFAULT_PAGE_SIZE })
  const [loading, setLoading] = useState(true)
  const [reloadKey, setReloadKey] = useState(0)
  // 筛选和页码放在网址里：刷新或从别的页面回来后保持原样。
  const [keyword, setKeyword] = useUrlString('q')
  const [status, setStatus] = useUrlOptional('status')
  const [page, setPage] = useUrlNumber('page', 1)
  const [pageSize, setPageSize] = useUrlNumber('pageSize', DEFAULT_PAGE_SIZE)
  const [loadError, setLoadError] = useState(false)

  const fetchSuppliers = useCallback(async () => {
    const response = await http.get<ApiResponses['GET /admin/suppliers']>('/admin/suppliers', {
      params: { page, pageSize, keyword: keyword || undefined, status },
    })
    return response.data as PageResp<Supplier>
  }, [page, pageSize, keyword, status])

  const load = useCallback(() => {
    setLoading(true)
    setLoadError(false)
    setReloadKey((value) => value + 1)
  }, [])

  // 条件变了由网址驱动重新请求；条件相同（重复搜索同一关键字）才手动重新加载，避免一次操作发两次请求。
  const search = useCallback((value: string) => {
    setLoading(true)
    setLoadError(false)
    if (page === 1 && keyword === value) setReloadKey((current) => current + 1)
    setPage(1)
    setKeyword(value)
  }, [keyword, page, setKeyword, setPage])

  const clearSearch = useCallback(() => {
    search('')
  }, [search])

  const changeStatus = useCallback((value: string | undefined) => {
    setLoading(true)
    setLoadError(false)
    if (page === 1 && status === value) setReloadKey((current) => current + 1)
    setPage(1)
    setStatus(value)
  }, [page, status, setStatus, setPage])

  const changePage = useCallback((nextPage: number, nextPageSize: number) => {
    const targetPage = nextPageSize === pageSize ? nextPage : 1
    setLoading(true)
    setLoadError(false)
    if (targetPage === page && nextPageSize === pageSize) setReloadKey((current) => current + 1)
    setPage(targetPage)
    setPageSize(nextPageSize)
  }, [page, pageSize, setPage, setPageSize])

  useEffect(() => {
    let active = true
    fetchSuppliers()
      .then((next) => {
        if (active) {
          setData(next)
          setLoadError(false)
        }
      })
      .catch(() => {
        if (active) setLoadError(true)
      })
      .finally(() => {
        if (active) setLoading(false)
      })
    return () => {
      active = false
    }
  }, [fetchSuppliers, reloadKey])

  // 刷新后页码超出总页数时退回最后一页；还没加载成功前不动页码。
  useClampPage(page, pageSize, setPage, loading || loadError ? undefined : data)

  return {
    data,
    loading,
    keyword,
    status,
    page,
    pageSize,
    loadError,
    load,
    search,
    clearSearch,
    changeStatus,
    changePage,
  }
}
