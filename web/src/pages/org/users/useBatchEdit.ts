import { useRef, useState } from 'react'
import { Message } from '@arco-design/web-react'
import { useMutation } from '@tanstack/react-query'
import http from '../../../api/client'
import { queryClient } from '../../../api/queryClient'
import type { ApiResponses } from '../../../api/types'
import type { UserBatchFailure, UserBatchUpdate } from '../../../api/generated/api-types'
import { MAX_BATCH_USERS, type BatchChanges, type BatchEditField } from './shared'

/** 批量修改所选账号：字段草稿、提交与失败明细。 */
export function useBatchEdit({ canManage, canGrant, canStatus, selectedIds, setSelectedIds, onDone }: {
  canManage: boolean
  canGrant: boolean
  canStatus: boolean
  selectedIds: number[]
  setSelectedIds: (update: (ids: number[]) => number[]) => void
  onDone: () => void
}) {
  const [field, setField] = useState<BatchEditField | null>(null)
  const [changes, setChanges] = useState<BatchChanges>({})
  const [failures, setFailures] = useState<UserBatchFailure[]>([])
  const inFlight = useRef(false)
  const mutation = useMutation({
    mutationFn: (request: UserBatchUpdate) => http.put<ApiResponses['PUT /admin/users/batch']>('/admin/users/batch', request),
  }, queryClient)
  const pending = mutation.isPending
  const disabled = pending || selectedIds.length > MAX_BATCH_USERS

  const open = (next: BatchEditField) => {
    setChanges({})
    setField(next)
  }

  const submit = async (payload: BatchChanges) => {
    if (inFlight.current || disabled || !selectedIds.length) return
    if (payload.status && !canStatus) return
    if (payload.roleId != null && !canGrant) return
    if ((payload.networkScope || payload.departmentId != null) && !canManage) return
    inFlight.current = true
    try {
      const { data: result } = await mutation.mutateAsync({ userIds: selectedIds, ...payload })
      const succeeded = new Set(result.succeeded)
      setSelectedIds((ids) => ids.filter((id) => !succeeded.has(id)))
      setField(null)
      if (result.failed.length) setFailures(result.failed)
      else Message.success(`已更新 ${result.succeeded.length} 项`)
      onDone()
    } catch {
      // 全局请求拦截器已显示错误，保留选择与输入以便重试。
    } finally {
      inFlight.current = false
    }
  }

  return { canManage, canGrant, canStatus, field, changes, setChanges, failures, clearFailures: () => setFailures([]), inFlight, pending, disabled, open, close: () => setField(null), submit }
}

export type BatchEdit = ReturnType<typeof useBatchEdit>
