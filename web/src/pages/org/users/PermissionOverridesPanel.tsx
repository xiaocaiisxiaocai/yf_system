import { useEffect, useState } from 'react'
import { Input, Select, Spin, Tag, Typography } from '@arco-design/web-react'
import http, { type QuietRequestConfig } from '../../../api/client'
import type { OverrideValues, UserAccess } from './permissionOverrides'
import LoadError from '../../../components/LoadError'
import './PermissionOverridesPanel.css'

// 分组标题用模块名：有的组以该模块的查看权限为根，直接用权限名会让标题读起来像单项权限。
const GROUP_TITLES: Record<string, string> = {
  'project:view': 'Robot 仿真协作', 'dept:view': '组织架构', oem: 'ODM/OEM 文件传递', outsource: '外发工令',
}

/**
 * 一个账号每项权限的来源与结果：角色给什么、个人怎么调整、最终能不能做。
 * 编辑时只改个人调整，随账号资料一起提交。
 */
export default function PermissionOverridesPanel({ userId, value, onChange, onLoaded, disabled }: {
  userId: number
  value: OverrideValues
  onChange: (next: OverrideValues) => void
  onLoaded: (access: UserAccess) => void
  disabled?: boolean
}) {
  const [access, setAccess] = useState<UserAccess | null>(null)
  const [failed, setFailed] = useState(false)
  const [attempt, setAttempt] = useState(0)
  const [keyword, setKeyword] = useState('')

  useEffect(() => {
    let active = true
    http.get<UserAccess>(`/admin/users/${userId}/access`, { quietNetworkError: true } as QuietRequestConfig)
      .then((response) => {
        if (!active) return
        setFailed(false)
        setAccess(response.data)
        onLoaded(response.data)
      })
      .catch(() => { if (active) setFailed(true) })
    return () => { active = false }
  }, [userId, attempt, onLoaded])

  if (failed) return <LoadError message="权限加载失败，本次保存不会修改个人权限" onRetry={() => { setFailed(false); setAttempt((n) => n + 1) }} />
  if (!access) return <Spin loading style={{ display: 'block', minHeight: 80 }} />
  if (access.isSystemAdmin) return <Typography.Paragraph>该账号是系统管理员，拥有全部权限，不能单独调整。</Typography.Paragraph>

  const term = keyword.trim().toLowerCase()
  const matches = (name: string, code: string) => !term || name.toLowerCase().includes(term) || code.toLowerCase().includes(term)
  // 根节点（模块标题或模块的查看权限）加它下面的权限为一组。
  const groups = access.permissions.filter((item) => !item.parentId).map((root) => ({
    root,
    rows: [root, ...access.permissions.filter((item) => item.parentId === root.id)]
      .filter((item) => item.type !== 'MENU'
        && (matches(item.name, item.code) || matches(GROUP_TITLES[root.code] ?? root.name, root.code))),
  })).filter((group) => group.rows.length > 0)

  return (
    <div className="user-access">
      <Input.Search aria-label="筛选权限" allowClear placeholder="筛选权限名称或标识" value={keyword} onChange={setKeyword} />
      <Typography.Text type="secondary">角色：{access.roleNames.join('、') || '无'}</Typography.Text>
      <div className="user-access-list">
        {groups.map(({ root, rows }) => (
          <section key={root.id} aria-label={GROUP_TITLES[root.code] ?? root.name}>
            <h3>{GROUP_TITLES[root.code] ?? root.name}</h3>
            {rows.map((item) => {
              const effect = value[item.id]
              const effective = effect ? effect === 'GRANT' : item.fromRole
              return (
                <div className="user-access-row" key={item.id}>
                  <span className="user-access-name">{item.name}</span>
                  <span className="user-access-source">{item.fromRole ? '角色已给' : '角色未给'}</span>
                  <Select
                    aria-label={`${item.name}的个人调整`}
                    size="small"
                    disabled={disabled}
                    value={effect ?? ''}
                    onChange={(next: '' | 'GRANT' | 'DENY') => {
                      const copy = { ...value }
                      if (next) copy[item.id] = next
                      else delete copy[item.id]
                      onChange(copy)
                    }}
                  >
                    <Select.Option value="">跟随角色</Select.Option>
                    <Select.Option value="GRANT">额外授予</Select.Option>
                    <Select.Option value="DENY">扣减</Select.Option>
                  </Select>
                  <Tag color={effective ? 'green' : effect === 'DENY' ? 'red' : 'gray'}>{effective ? '可以' : '不可'}</Tag>
                </div>
              )
            })}
          </section>
        ))}
      </div>
    </div>
  )
}
