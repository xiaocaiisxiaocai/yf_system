import { useEffect, useState, type ReactNode } from 'react'
import { Select, Spin, Tag, Typography } from '@arco-design/web-react'
import http, { type QuietRequestConfig } from '../../../api/client'
import type { OverrideValues, UserAccess } from './permissionOverrides'
import LoadError from '../../../components/LoadError'
import HelpTip from '../../../components/HelpTip'
import { SCOPE_DOMAINS } from '../../../components/dataScope'
import PermissionPages from '../../../components/permissions/PermissionPages'
import { missingRequirements, permissionTitle, type ScopeDomain } from '../../../components/permissions/permissionCatalog'

/**
 * 一个账号每项权限的来源与结果：角色给什么、个人怎么调整、最终能不能做。
 * 按页面分栏，数据范围放在所属页面里；个人调整与范围随账号资料一起提交。
 */
export default function PermissionOverridesPanel({ userId, previewRoleId, value, onChange, onLoaded, disabled, renderScope }: {
  userId: number
  /** 编辑框里选了但还没保存的角色；权限来源按它预览。 */
  previewRoleId?: number
  value: OverrideValues
  onChange: (next: OverrideValues) => void
  onLoaded: (access: UserAccess) => void
  disabled?: boolean
  renderScope: (domain: ScopeDomain) => ReactNode
}) {
  // 结果连同它对应的角色一起保存，换角色后旧结果立即作废。
  const [loaded, setLoaded] = useState<{ roleId?: number; access: UserAccess } | null>(null)
  const [failedRole, setFailedRole] = useState<{ roleId?: number } | null>(null)
  const [attempt, setAttempt] = useState(0)

  useEffect(() => {
    let active = true
    http.get<UserAccess>(`/admin/users/${userId}/access`, {
      quietNetworkError: true, ...(previewRoleId === undefined ? {} : { params: { roleId: previewRoleId } }),
    } as QuietRequestConfig)
      .then((response) => {
        if (!active) return
        setFailedRole(null)
        setLoaded({ roleId: previewRoleId, access: response.data })
        onLoaded(response.data)
      })
      .catch(() => { if (active) setFailedRole({ roleId: previewRoleId }) })
    return () => { active = false }
  }, [userId, previewRoleId, attempt, onLoaded])

  // 权限读不到或账号不能单独调整时，数据范围仍要能改。
  const scopes = SCOPE_DOMAINS.map(({ domain }) => <div key={domain} style={{ marginTop: 12 }}>{renderScope(domain)}</div>)
  const access = loaded && loaded.roleId === previewRoleId ? loaded.access : null
  if (failedRole && failedRole.roleId === previewRoleId) return (
    <>
      <LoadError message={previewRoleId === undefined ? '权限加载失败，本次保存不会修改个人权限' : '所选角色的权限预览加载失败'}
        onRetry={() => { setFailedRole(null); setAttempt((n) => n + 1) }} />
      {scopes}
    </>
  )
  if (!access) return <Spin loading style={{ display: 'block', minHeight: 80 }} />
  if (access.isSystemAdmin) return (
    <>
      <Typography.Paragraph>该账号是系统管理员，拥有全部权限，不能单独调整。</Typography.Paragraph>
      {scopes}
    </>
  )

  const actions = access.permissions.filter((item) => item.type !== 'MENU')
  const effective = (item: (typeof actions)[number]) => value[item.id] ? value[item.id] === 'GRANT' : item.fromRole
  const missing = missingRequirements(new Set(actions.filter(effective).map((item) => item.code)))

  return (
    <div className="user-access">
      <Typography.Text type="secondary">{`角色：${access.roleNames.join('、') || '无'}${previewRoleId === undefined ? '' : '（尚未保存）'}`}</Typography.Text>
      {missing.length > 0 && (
        <div className="dialog-note" role="status">还需要：{missing.map((code) => permissionTitle(code)).join('、')}</div>
      )}
      <PermissionPages
        stacked
        permissions={actions}
        isOn={effective}
        renderScope={renderScope}
        renderItem={({ permission, label, tip }) => {
          const effect = value[permission.id]
          const allowed = effective(permission)
          return (
            <>
              <span className="perm-item-name">{label}</span>
              {tip && <HelpTip label={label} content={tip} />}
              <Select
                className="perm-item-select"
                aria-label={`${permission.name}的个人调整`}
                size="small"
                disabled={disabled}
                value={effect ?? ''}
                onChange={(next: '' | 'GRANT' | 'DENY') => {
                  const copy = { ...value }
                  if (next) copy[permission.id] = next
                  else delete copy[permission.id]
                  onChange(copy)
                }}
              >
                <Select.Option value="">跟随角色（{permission.fromRole ? '有' : '无'}）</Select.Option>
                <Select.Option value="GRANT">额外授予</Select.Option>
                <Select.Option value="DENY">扣减</Select.Option>
              </Select>
              <Tag className="perm-item-result" color={allowed ? 'green' : effect === 'DENY' ? 'red' : 'gray'}>{allowed ? '可以' : '不可'}</Tag>
            </>
          )
        }}
      />
    </div>
  )
}
