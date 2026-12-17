import { type ReactNode } from 'react'
import { Select, Spin, Tag, Typography } from '@arco-design/web-react'
import { useAuth } from '../../../store/auth'
import type { OverrideValues, UserAccess } from './permissionOverrides'
import HelpTip from '../../../components/HelpTip'
import { SCOPE_DOMAINS } from '../../../components/dataScope'
import PermissionPages from '../../../components/permissions/PermissionPages'
import { missingRequirements, missingCondition, permissionTitle, type ScopeDomain } from '../../../components/permissions/permissionCatalog'

/**
 * 一个账号每项权限的来源与结果：角色给什么、个人怎么调整、最终能不能做。
 * 按页面分栏，数据范围放在所属页面里；个人调整与范围随账号资料一起提交。
 */
export default function PermissionOverridesPanel({ userId, previewRoleId, access, failed, value, onChange, disabled, renderScope }: {
  userId: number
  previewRoleId?: number
  access?: UserAccess
  failed: boolean
  value: OverrideValues
  onChange: (next: OverrideValues) => void
  disabled?: boolean
  renderScope: (domain: ScopeDomain) => ReactNode
}) {
  const self = useAuth(s => s.user?.id === userId)
  const owned = useAuth(s => s.permissions)
  const administrator = useAuth(s => s.user?.isSystemAdmin)
  const scopes = SCOPE_DOMAINS.map(({ domain }) => <div key={domain} style={{ marginTop: 12 }}>{renderScope(domain)}</div>)
  if (failed) return <>{scopes}</>
  if (!access) return <Spin loading style={{ display: 'block', minHeight: 80 }} />
  if (access.isSystemAdmin) return (
    <>
      <Typography.Paragraph>{previewRoleId ? '所选角色为系统管理员（尚未保存）' : '该账号是系统管理员'}，无法单独调整权限。</Typography.Paragraph>
      {scopes}
    </>
  )

  const actions = access.permissions.filter((item) => item.type !== 'MENU')
  const effective = (item: (typeof actions)[number]) => value[item.id] ? value[item.id] === 'GRANT' : item.fromRole
  const selected = new Set(actions.filter(effective).map((item) => item.code))
  const missing = missingRequirements(selected)

  return (
    <div className="user-access">
      <Typography.Text type="secondary">{`角色：${access.roleNames.join('、') || '无'}${previewRoleId === undefined ? '' : '（尚未保存）'}`}</Typography.Text>
      {previewRoleId !== undefined && <div role="status">更换角色仍保留个人范围、额外授予和扣减。
        {actions.filter(item => value[item.id] === 'GRANT' && !item.fromRole).map(item => permissionTitle(item.code, item.name)).join('、')}
      </div>}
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
          const incomplete = effective(permission) && missingCondition(permission.code, selected)
          const allowed = effective(permission) && !incomplete
          const lockReason = self ? '不能调整自己的个人权限'
            : !administrator && !owned.includes(permission.code) ? '只能调整自己拥有的权限' : ''
          return (
            <>
              <span className="perm-item-name">{label}</span>
              {(tip || lockReason) && <HelpTip label={label} content={[tip, lockReason].filter(Boolean).join(' ')} />}
              <Select
                className="perm-item-select"
                aria-label={`${permission.name}的个人调整`}
                size="small"
                disabled={disabled || Boolean(lockReason)}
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
              <Tag className="perm-item-result" color={allowed ? 'green' : effect === 'DENY' ? 'red' : 'gray'}>{incomplete ? '缺前提' : allowed ? '可以' : '不可'}</Tag>
            </>
          )
        }}
      />
    </div>
  )
}
