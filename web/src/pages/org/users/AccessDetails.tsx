import { useEffect, useState } from 'react'
import { Modal, Spin } from '@arco-design/web-react'
import http from '../../../api/client'
import type { DataScopeResponse } from '../../../api/generated/api-types'
import LoadError from '../../../components/LoadError'
import { missingCondition, permissionTitle } from '../../../components/permissions/permissionCatalog'
import type { UserAccess } from './permissionOverrides'
import type { UserRow } from './shared'

export default function AccessDetails({ user, onClose }: { user: UserRow; onClose: () => void }) {
  const [attempt, retry] = useState(0)
  const [failed, setFailed] = useState(false)
  const [result, setResult] = useState<{ access: UserAccess; scopes: DataScopeResponse[] }>()
  useEffect(() => {
    let active = true
    Promise.all([http.get<UserAccess>(`/admin/users/${user.id}/access`), http.get<DataScopeResponse[]>(`/admin/users/${user.id}/data-scopes`)])
      .then(([access, scopes]) => { if (active) setResult({ access: access.data, scopes: scopes.data }) })
      .catch(() => { if (active) setFailed(true) })
    return () => { active = false }
  }, [attempt, user.id])
  const actions = result?.access.permissions.filter(p => p.type !== 'MENU' && (p.effective || p.override)) ?? []
  const codes = new Set(actions.filter(p => p.effective).map(p => p.code))
  return <Modal visible title={`查看权限 · ${user.realName}`} onCancel={onClose} footer={null}>
    {failed ? <LoadError message="权限详情加载失败" onRetry={() => { setFailed(false); retry(n => n + 1) }} />
      : !result ? <Spin /> : <>
        <p>角色　{result.access.roleNames.join('、') || '无'}</p>
        {result.scopes.map(row => <p key={row.domain}>{row.domainLabel}　{row.effectiveScopeLabel} · {row.source}</p>)}
        <ul style={{ maxHeight: '50vh', overflowY: 'auto' }}>{actions.map(p => <li key={p.id}>
          {permissionTitle(p.code, p.name)}　{result.access.isSystemAdmin ? '管理员固定' : p.override === 'DENY' ? '个人扣减' : p.override === 'GRANT' ? '个人授予' : '角色授予'}
          {p.effective && missingCondition(p.code, codes) && '（缺前提）'}
        </li>)}</ul>
        {!actions.length && <p>无已授予的操作权限</p>}
      </>}
  </Modal>
}
