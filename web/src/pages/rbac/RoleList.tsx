import { DEFAULT_PAGE_SIZE } from '../../components/tablePagination'
import { textLengthRule } from '../../utils/textRules'
import { useUrlNumber } from '../../hooks/useUrlStates'
import { useClampPage } from '../../hooks/useClampPage'
import { useDiscardGuard } from '../../hooks/useDiscardGuard'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  Button, Card, Drawer, Empty, Form, Input, Message, Modal, Popconfirm, Space, Spin, Tag, Tooltip, Tree, Typography,
} from '@arco-design/web-react'
import ResizableTable from '../../components/ResizableTable'
import { IconPlus } from '@arco-design/web-react/icon'
import http, { type QuietRequestConfig } from '../../api/client'
import { createSessionQueryScope } from '../../api/queryClient'
import { isVersionConflict } from '../../api/versionConflict'
import { actionSlots } from '../../components/ActionSlots'
import DangerPopconfirm from '../../components/DangerPopconfirm'
import { useAuth } from '../../store/auth'
import { OUTSOURCE_PERMISSIONS } from '../../outsource/outsourceNavigation'
import { type PageResp } from '../../api/types'
import type { ApiResponses } from '../../api/types'
import type { DataScopeResponse, PermissionResponse } from '../../api/generated/api-types'
import ScopeSelect from '../../components/ScopeSelect'
import { draftsOf, sameScope, scopePayload, SCOPE_DOMAINS, type ScopeDraft } from '../../components/dataScope'
import { toTreeData, type DeptNode } from '../org/users/shared'
import LoadError from '../../components/LoadError'
import EnterSubmit from '../../components/EnterSubmit'
import StatusTag from '../../components/StatusTag'

interface Role {
  id: number
  name: string
  description?: string
  isBuiltIn: boolean
  status: 'ACTIVE' | 'DISABLED'
  permissionIds: number[]
  assignedUserCount: number
  canManage: boolean
  supplierRestricted?: boolean
  /** 系统管理员：权限固定为全部，只能查看。 */
  permissionsFixed?: boolean
}

// Permission points from the API, with type narrowed to the two kinds the tree distinguishes.
type Perm = Omit<PermissionResponse, 'type'> & { type: 'MENU' | 'ACTION' }

const WORK_ORDER_PERMISSION_NAMES: Record<string, string> = {
  oem: 'ODM/OEM工令协作',
  outsource: '外发工令',
  'outsource:fill': '编辑外发工令',
  'outsource:settings': '外发工令设定',
  'outsource:send': '发送外发工令邮件',
}

export default function RoleList() {
  const canManageRoles = useAuth((state) => state.hasPerm('role:manage'))
  const authorization = useAuth((state) => JSON.stringify(createSessionQueryScope(state)))
  // 切换账号或授权时丢弃旧草稿，重新读取按当前委派范围计算的角色和权限点。
  return <RoleTable key={authorization} canManageRoles={canManageRoles} />
}

function RoleTable({ canManageRoles }: { canManageRoles: boolean }) {
  const canDelete = useAuth((state) => state.hasPerm('role:delete'))
  const [data, setData] = useState<PageResp<Role>>({ list: [], total: 0, page: 1, pageSize: DEFAULT_PAGE_SIZE })
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState(false)
  const [reloadKey, setReloadKey] = useState(0)
  const [page, setPage] = useUrlNumber('page', 1)
  const [pageSize, setPageSize] = useUrlNumber('pageSize', DEFAULT_PAGE_SIZE)
  const [perms, setPerms] = useState<Perm[]>([])
  const [permsLoading, setPermsLoading] = useState(true)
  const [permsError, setPermsError] = useState(false)
  const permsSeq = useRef(0)
  const saveInFlight = useRef(false)
  const permissionSaveInFlight = useRef(false)
  const [editOpen, setEditOpen] = useState(false)
  const [saving, setSaving] = useState(false)
  const [savingPerms, setSavingPerms] = useState(false)
  const [editing, setEditing] = useState<Role | null>(null)
  const [permTargetId, setPermTargetId] = useState<number | null>(null)
  const permTarget = data.list.find((role) => role.id === permTargetId)
  const canAssign = canManageRoles && permTarget?.canManage === true && !permTarget.permissionsFixed
  const [permKeyword, setPermKeyword] = useState('')
  const [roleScopes, setRoleScopes] = useState<Record<string, ScopeDraft>>({})
  const [roleScopesOriginal, setRoleScopesOriginal] = useState<Record<string, ScopeDraft>>({})
  const [departments, setDepartments] = useState<DeptNode[]>([])
  const [roleScopesLoading, setRoleScopesLoading] = useState(false)
  const [roleScopesLoadedFor, setRoleScopesLoadedFor] = useState<number | null>(null)
  // 保存实际权限；父节点的半选显示不改变已有的仅菜单授权。
  const [checked, setChecked] = useState<string[]>([])
  const [permOriginal, setPermOriginal] = useState<string[]>([])
  const [form] = Form.useForm()
  const confirmDiscard = useDiscardGuard(form)

  const fetchRoles = useCallback(async () => {
    const r = await http.get<ApiResponses['GET /admin/roles']>('/admin/roles', { params: { page, pageSize } })
    return r.data as PageResp<Role>
  }, [page, pageSize])

  const load = useCallback(() => {
    setLoading(true)
    setLoadError(false)
    setReloadKey((value) => value + 1)
  }, [])

  useEffect(() => {
    let active = true
    fetchRoles()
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
  }, [fetchRoles, reloadKey])
  useClampPage(page, pageSize, setPage, loading || loadError ? undefined : data)

  const retryPermissions = () => {
    setPermsLoading(true)
    setPermsError(false)
    const seq = ++permsSeq.current
    http.get<ApiResponses['GET /permissions']>('/permissions', { quietNetworkError: true } as QuietRequestConfig)
      .then((r) => {
        if (seq === permsSeq.current) setPerms(r.data as Perm[])
      })
      .catch(() => {
        if (seq === permsSeq.current) setPermsError(true)
      })
      .finally(() => {
        if (seq === permsSeq.current) setPermsLoading(false)
      })
  }

  useEffect(() => {
    const seq = ++permsSeq.current
    http.get<ApiResponses['GET /permissions']>('/permissions', { quietNetworkError: true } as QuietRequestConfig)
      .then((r) => {
        if (seq === permsSeq.current) setPerms(r.data as Perm[])
      })
      .catch(() => {
        if (seq === permsSeq.current) setPermsError(true)
      })
      .finally(() => {
        if (seq === permsSeq.current) setPermsLoading(false)
      })
    return () => {
      permsSeq.current += 1
      saveInFlight.current = false
    }
  }, [])

  const mutablePermissionIds = useMemo(() => {
    if (!canAssign) return new Set<string>()
    const result = new Set(perms
      .filter((permission) => permission.grantable !== false
        && (!permTarget.supplierRestricted || permission.supplierAssignable !== false))
      .map((permission) => String(permission.id)))
    // 模块标题（MENU）只用于分组、不会被授予；有任一子项可改时，标题可用来整组勾选。
    const headings = new Set(perms.filter((p) => p.type === 'MENU').map((p) => String(p.id)))
    headings.forEach((id) => result.delete(id))
    for (const permission of perms) {
      const parent = String(permission.parentId ?? '')
      if (permission.parentId && !headings.has(parent) && !result.has(parent)) result.delete(String(permission.id))
    }
    for (const permission of perms) {
      if (permission.parentId && headings.has(String(permission.parentId)) && result.has(String(permission.id))) result.add(String(permission.parentId))
    }
    return result
  }, [canAssign, permTarget, perms])

  const removablePermissionIds = useMemo(() => new Set(
    !canAssign ? [] : permTarget.permissionIds
      .map(String)
      .filter((id) => checked.includes(id) && !mutablePermissionIds.has(id)),
  ), [canAssign, checked, mutablePermissionIds, permTarget])

  const permTree = useMemo(() => {
    // 没有任何子项的模块标题（如旧的“工作台”菜单行）什么也授予不了，不显示。
    const roots = perms.filter((p) => !p.parentId && (p.type !== 'MENU' || perms.some((child) => child.parentId === p.id)))
    const title = (permission: Perm) => {
      const name = WORK_ORDER_PERMISSION_NAMES[permission.code] ?? permission.name
      return removablePermissionIds.has(String(permission.id)) ? `${name}（仅可移除）` : name
    }
    return roots.map((m) => ({
      key: String(m.id),
      title: title(m),
      disabled: !mutablePermissionIds.has(String(m.id)) && !removablePermissionIds.has(String(m.id)),
      children: perms
        .filter((p) => p.parentId === m.id)
        .map((p) => ({
          key: String(p.id),
          title: title(p),
          disabled: !mutablePermissionIds.has(String(p.id)) && !removablePermissionIds.has(String(p.id)),
        })),
    }))
  }, [mutablePermissionIds, perms, removablePermissionIds])

  const normalizedPermKeyword = permKeyword.trim().toLowerCase()
  const displayedPermTree = useMemo(() => {
    const matched = !normalizedPermKeyword
      ? permTree
      : permTree.flatMap((group) => {
        const menuPerm = perms.find((p) => String(p.id) === group.key)
        const menuMatches = group.title.toLowerCase().includes(normalizedPermKeyword)
          || (menuPerm?.code ?? '').toLowerCase().includes(normalizedPermKeyword)
        if (menuMatches) return [group]
        const matchingChildren = group.children.filter((child) => {
          const childPerm = perms.find((p) => String(p.id) === child.key)
          return child.title.toLowerCase().includes(normalizedPermKeyword)
            || (childPerm?.code ?? '').toLowerCase().includes(normalizedPermKeyword)
        })
        return matchingChildren.length > 0 ? [{ ...group, children: matchingChildren }] : []
      })
    return savingPerms
      ? matched.map((group) => ({
        ...group,
        disabled: true,
        children: group.children.map((child) => ({ ...child, disabled: true })),
      }))
      : matched
  }, [normalizedPermKeyword, permTree, perms, savingPerms])

  const displayedChecks = canAssign ? checked : (permTarget?.permissionIds ?? []).map(String)
  // 只有模块标题（MENU）代表整组；带子项的权限（如查看项目）是独立的一项，勾选状态只看它自己。
  const headingGroups = permTree.filter((group) => perms.some((p) => String(p.id) === group.key && p.type === 'MENU'))
  // 模块标题不存库：子项全部勾选时显示为已勾选。
  const headingChecks = headingGroups
    .filter((group) => {
      const children = !canAssign ? group.children : group.children.filter((child) => !child.disabled)
      return children.length > 0 && children.every((child) => displayedChecks.includes(child.key))
    })
    .map((group) => group.key)
  const treeChecks = [...displayedChecks, ...headingChecks]
  const selectedCodes = new Set(perms.filter((p) => displayedChecks.includes(String(p.id))).map((p) => p.code))
  const needsOutsourceView = !selectedCodes.has(OUTSOURCE_PERMISSIONS.view) && [
    OUTSOURCE_PERMISSIONS.import, OUTSOURCE_PERMISSIONS.export, OUTSOURCE_PERMISSIONS.delete, OUTSOURCE_PERMISSIONS.dateImport,
  ].some((code) => selectedCodes.has(code))
  const halfChecked = headingGroups
    .filter((group) => {
      const relevantChildren = !canAssign
        ? group.children
        : group.children.filter((child) => !child.disabled)
      return relevantChildren.length > 0
        && (treeChecks.includes(group.key) || relevantChildren.some((child) => treeChecks.includes(child.key)))
        && (!treeChecks.includes(group.key) || !relevantChildren.every((child) => treeChecks.includes(child.key)))
    })
    .map((group) => group.key)

  const submit = async () => {
    if (saveInFlight.current || !canManageRoles || (editing && !editing.canManage)) return
    saveInFlight.current = true
    try {
      const v = await form.validate().catch(() => null)
      if (!v || !saveInFlight.current) return
      setSaving(true)
      if (editing) {
        await http.put<ApiResponses['PUT /admin/roles/{id}']>(`/admin/roles/${editing.id}`, v)
        Message.success('角色已更新')
      } else {
        await http.post<ApiResponses['POST /admin/roles']>('/admin/roles', v)
        Message.success('角色已创建')
      }
      setEditOpen(false)
      load()
    } catch (error) {
      if (isVersionConflict(error)) load()
      else throw error
    } finally {
      saveInFlight.current = false
      setSaving(false)
    }
  }

  // 打开抽屉时读取角色的默认数据范围；读取失败就不提交范围，避免把已有设置清空。
  const loadRoleScopes = async (roleId: number) => {
    setRoleScopesLoading(true)
    setRoleScopesLoadedFor(null)
    try {
      const response = await http.get<ApiResponses['GET /admin/roles/{id}/data-scopes']>(
        `/admin/roles/${roleId}/data-scopes`, { quietNetworkError: true } as QuietRequestConfig)
      const values = draftsOf(response.data as DataScopeResponse[])
      // 组织树只供“指定组织”挑选，加载失败不影响其他范围。
      void http.get<ApiResponses['GET /departments']>('/departments', { quietNetworkError: true } as QuietRequestConfig)
        .then((tree) => setDepartments((tree.data ?? []) as DeptNode[])).catch(() => setDepartments([]))
      setRoleScopes(values)
      setRoleScopesOriginal(values)
      setRoleScopesLoadedFor(roleId)
    } catch {
      Message.error('数据范围加载失败，本次保存不会修改数据范围')
    } finally {
      setRoleScopesLoading(false)
    }
  }

  const savePerms = async () => {
    if (permissionSaveInFlight.current || permsLoading || permsError || perms.length === 0 || !canAssign) return
    permissionSaveInFlight.current = true
    const headings = new Set(perms.filter((p) => p.type === 'MENU').map((p) => p.id))
    const ids = Array.from(new Set(checked)).map(Number).filter((id) => !headings.has(id))
    setSavingPerms(true)
    try {
      // 只提交改过的业务域：另一域可能已被他人调整，整份写回会把它恢复成旧值。
      const changedScopes = roleScopesLoadedFor === permTarget.id
        ? SCOPE_DOMAINS
          .filter(({ domain }) => !sameScope(roleScopes[domain], roleScopesOriginal[domain]))
        : []
      // 只改范围时不重写整组动作权限：否则旧页面可能把另一位管理员刚撤销的授权恢复回去。
      const permsChanged = ids.length !== permOriginal.length
        || ids.some((id) => !permOriginal.includes(String(id)))
      if (!permsChanged && changedScopes.length === 0) {
        Message.info('没有需要保存的修改')
        setPermTargetId(null)
        setPermKeyword('')
        return
      }
      // 一次请求、一个事务：动作权限与数据范围要么都生效，要么都不生效。
      await http.put<ApiResponses['PUT /admin/roles/{id}/authorization']>(
        `/admin/roles/${permTarget.id}/authorization`,
        {
          permissionIds: permsChanged ? ids : null,
          scopes: changedScopes.length > 0
            ? changedScopes.map(({ domain }) => scopePayload(domain, roleScopes[domain]))
            : null,
        })
      Message.success('权限已保存')
      setPermTargetId(null)
      setPermKeyword('')
      load()
    } catch (error) {
      // 请求层已展示错误；保留抽屉和当前选择，允许用户直接重试。
      if (isVersionConflict(error)) load()
    } finally {
      permissionSaveInFlight.current = false
      setSavingPerms(false)
    }
  }

  const toggle = async (r: Role) => {
    await http.put<ApiResponses['PUT /admin/roles/{id}/status']>(`/admin/roles/${r.id}/status`, { status: r.status === 'ACTIVE' ? 'DISABLED' : 'ACTIVE' })
    Message.success(r.status === 'ACTIVE' ? '角色已停用' : '角色已启用')
    load()
  }

  const remove = async (r: Role) => {
    await http.delete<ApiResponses['DELETE /admin/roles/{id}']>(`/admin/roles/${r.id}`)
    Message.success('角色已删除')
    load()
  }

  return (
    <Card className="page-card page-card--table">
      <h1 className="visually-hidden">角色与权限</h1>
      {canManageRoles && (
        <div className="page-toolbar responsive-toolbar">
          <span />
          <Button
            type="primary"
            icon={<IconPlus />}
            onClick={() => {
              setEditing(null)
              form.resetFields()
              setEditOpen(true)
            }}
          >
            新增角色
          </Button>
        </div>
      )}
      {loadError ? (
        <LoadError onRetry={load} />
      ) : (
        <ResizableTable tableId="roles" mobileCards
          className="page-table"
          noDataElement={loading ? <span /> : <Empty description="暂无角色" />}
          rowKey="id"
          loading={loading}
          data={data.list}
          scroll={{ x: 996, y: 'var(--page-table-scroll-y)' }}
          columns={[
          {
            title: '名称',
            dataIndex: 'name',
            width: 190,
            align: 'left' as const,
            render: (v: string) => <span className="table-cell-wrap">{v}</span>,
          },
          {
            title: '说明',
            dataIndex: 'description',
            width: 200,
            align: 'left' as const,
            render: (v?: string) => <span className="table-cell-wrap">{v || '-'}</span>,
          },
          { title: '权限点数', dataIndex: 'permissionIds', width: 96, align: 'center' as const, render: (v: number[]) => v.length },
          { title: '绑定用户', dataIndex: 'assignedUserCount', width: 96, align: 'center' as const },
          {
            title: '类型',
            dataIndex: 'isBuiltIn',
            width: 80,
            align: 'center' as const,
            render: (v: boolean) => (v ? <Tag>内置</Tag> : <Tag color="arcoblue">自定义</Tag>),
          },
          {
            title: '状态',
            dataIndex: 'status',
            width: 70,
            align: 'center' as const,
            render: (v: string) => <StatusTag status={v} />,
          },
          {
            title: '操作',
            width: 240,
            fixed: 'right' as const,
            render: (_: unknown, r: Role) => actionSlots([
              <Button
                key="permissions"
                size="mini"
                type="text"
                onClick={() => {
                  setPermTargetId(r.id)
                  setPermKeyword('')
                  setChecked(r.permissionIds.map(String))
                  setPermOriginal(r.permissionIds.map(String))
                  void loadRoleScopes(r.id)
                }}
              >
                {canManageRoles && r.canManage && !r.permissionsFixed ? '分配权限' : '查看权限'}
              </Button>,
              canManageRoles && <Button
                key="edit"
                size="mini"
                type="text"
                disabled={!r.canManage}
                onClick={() => {
                  setEditing(r)
                  form.resetFields()
                  form.setFieldsValue({ name: r.name, description: r.description })
                  setEditOpen(true)
                }}
              >
                编辑
              </Button>,
              canManageRoles && (r.canManage && r.status === 'ACTIVE' && r.assignedUserCount > 0 ? (
                <Tooltip key="status" content={`该角色绑定 ${r.assignedUserCount} 个用户；启用用户未更换角色前不能停用。`}>
                  <Button size="mini" type="text" status="danger" disabled>停用</Button>
                </Tooltip>
              ) : r.status === 'ACTIVE' ? (
                <DangerPopconfirm
                  key="status"
                  disabled={!r.canManage}
                  title="确认停用该角色？"
                  onOk={() => toggle(r)}
                >
                  <Button size="mini" type="text" status="danger" disabled={!r.canManage}>停用</Button>
                </DangerPopconfirm>
              ) : (
                <Popconfirm
                  key="status"
                  disabled={!r.canManage}
                  title="确认启用该角色？"
                  onOk={() => toggle(r)}
                >
                  <Button size="mini" type="text" status="success" disabled={!r.canManage}>启用</Button>
                </Popconfirm>
              )),
              canManageRoles && canDelete && (
                <DangerPopconfirm key="delete" disabled={!r.canManage || r.isBuiltIn}
                  title="删除后不可恢复，仍绑定用户时无法删除。确认？" onOk={() => remove(r)}>
                  <Button size="mini" type="text" status="danger" disabled={!r.canManage || r.isBuiltIn}>删除</Button>
                </DangerPopconfirm>
              ),
            ], 'role'),
          },
          ]}
          pagination={{
            total: data.total,
            current: page,
            pageSize,
            onChange: (nextPage, nextSize) => {
              setLoading(true)
              setLoadError(false)
              setPage(nextSize === pageSize ? nextPage : 1)
              setPageSize(nextSize)
            },
          }}
        />
      )}

      <Modal
        className="form-dialog"
        title={editing ? '编辑角色' : '新增角色'}
        visible={editOpen}
        unmountOnExit
        confirmLoading={saving}
        closable={!saving}
        maskClosable={!saving}
        escToExit={!saving}
        cancelButtonProps={{ disabled: saving }}
        okText={editing ? '保存角色' : '创建角色'}
        onOk={submit}
        onCancel={() => { if (!saving) confirmDiscard(() => setEditOpen(false)) }}
      >
        <Form onSubmit={() => void submit()} form={form} layout="vertical">
          <Form.Item label="角色名称" field="name" rules={[{ required: true, message: '请输入名称' }, textLengthRule('名称', 64)]}>
            <Input autoFocus={!editing?.isBuiltIn} placeholder="角色名称" disabled={editing?.isBuiltIn} />
          </Form.Item>
          <Form.Item label="角色说明" field="description">
            <Input.TextArea autoFocus={editing?.isBuiltIn} rows={3} maxLength={255} placeholder="选填" />
          </Form.Item>
        <EnterSubmit /></Form>
      </Modal>

      <Drawer
        width="min(440px, 100vw)"
        title={permTarget ? `${canAssign ? '分配权限' : '查看权限'} · ${permTarget.name}` : ''}
        visible={!!permTarget}
        onCancel={() => { if (!savingPerms) { setPermTargetId(null); setPermKeyword('') } }}
        closable={!savingPerms}
        maskClosable={!savingPerms}
        escToExit={!savingPerms}
        footer={
          <Space style={{ width: '100%', justifyContent: 'flex-end' }}>
            <Button disabled={savingPerms} onClick={() => { setPermTargetId(null); setPermKeyword('') }}>{canAssign ? '取消' : '关闭'}</Button>
            {canAssign && (
              <Button type="primary" loading={savingPerms} disabled={permsLoading || permsError || perms.length === 0} onClick={savePerms}>
                保存权限
              </Button>
            )}
          </Space>
        }
      >
        <div className="section-heading">权限范围</div>
        {permTarget?.permissionsFixed && <div className="dialog-note" role="status">系统管理员固定拥有全部权限</div>}
        {permTarget && (
          <div style={{ marginBottom: 12 }}>
            <Typography.Text type="secondary">
              当前绑定：<Tag color={permTarget.assignedUserCount > 0 ? 'orange' : 'gray'}>{permTarget.assignedUserCount} 位用户</Tag>
              {canAssign && permTarget.assignedUserCount > 0 && (
                <span style={{ marginLeft: 6, fontSize: 12, color: 'var(--color-text-3)' }}>修改后将即时影响已绑定的用户权限</span>
              )}
            </Typography.Text>
          </div>
        )}
        {permsError && (
          <div style={{ display: 'flex', alignItems: 'center', gap: 8, marginBottom: 12 }}>
            <Typography.Text type="error">权限点加载失败</Typography.Text>
            <Button size="small" onClick={retryPermissions}>重试加载权限点</Button>
          </div>
        )}
        {permsLoading && (
          <div style={{ padding: '24px 0', textAlign: 'center' }}>
            <Spin tip="权限点加载中…" />
          </div>
        )}
        {!permsLoading && !permsError && perms.length === 0 && <Typography.Text type="secondary">暂无权限点</Typography.Text>}
        {!permsLoading && !permsError && perms.length > 0 && (
          <>
            <Input
              allowClear
              placeholder="筛选权限名称或标识"
              value={permKeyword}
              onChange={setPermKeyword}
              style={{ marginBottom: 12 }}
            />
            {needsOutsourceView && <div className="dialog-note" role="status">办理这些操作还需要查看外发工令。</div>}
            {displayedPermTree.length === 0 ? (
              <Typography.Text type="secondary">未找到匹配的权限点</Typography.Text>
            ) : (
              <Tree
                checkable
                checkStrictly
                defaultExpandedKeys={permTree.map((g) => g.key)}
                treeData={displayedPermTree}
                checkedKeys={treeChecks.filter((key) => !halfChecked.includes(key))}
                halfCheckedKeys={halfChecked}
                onCheck={(_, extra) => {
                  if (!canAssign || savingPerms) return
                  const next = new Set(checked)
                  const key = String(extra.node.key)
                  const permission = perms.find((p) => String(p.id) === key)
                  // 过滤搜索时只对可见的子项做整组勾选/取消，避免连带改动被过滤隐藏的同级权限。
                  const group = displayedPermTree.find((item) => item.key === key)
                  if (!mutablePermissionIds.has(key)) {
                    if (!extra.checked && removablePermissionIds.has(key)) {
                      next.delete(key)
                      setChecked(Array.from(next))
                    }
                    return
                  }
                  // 模块标题整组勾选；带子项的权限勾选时只授予自己，取消时连同依赖它的子项一起取消。
                  const withChildren = !extra.checked || permission?.type === 'MENU'
                  const branch = [key, ...(withChildren ? group?.children.map((child) => child.key) || [] : [])]
                    .filter((id) => mutablePermissionIds.has(id))
                  if (extra.checked) {
                    branch.forEach((id) => next.add(id))
                    if (permission?.parentId && mutablePermissionIds.has(String(permission.parentId))) next.add(String(permission.parentId))
                  } else {
                    branch.forEach((id) => next.delete(id))
                  }
                  setChecked(Array.from(next))
                }}
              />
            )}
          </>
        )}
        {permTarget && (
          <>
            <div className="section-heading" style={{ marginTop: 20 }}>默认数据范围</div>
            <Typography.Text type="secondary" style={{ fontSize: 12 }}>
              角色成员的默认可见范围，可在用户上单独覆盖。“未设置”时主管按所辖组织扩大；选“仅与我相关”则主管也只看与本人相关的记录。
            </Typography.Text>
            <div style={{ marginTop: 12 }}>
              {SCOPE_DOMAINS.map(({ domain, label, mine }) => (
                <div key={domain} style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'flex-start', gap: 12, marginBottom: 12 }}>
                  <span style={{ flex: '0 1 150px' }}>{label}</span>
                  <div style={{ flex: '1 1 160px', maxWidth: '100%' }}>
                    <ScopeSelect
                      label={label}
                      mine={mine}
                      orgs={toTreeData(departments)}
                      value={(canAssign ? roleScopes : roleScopesOriginal)[domain]}
                      loading={roleScopesLoading}
                      disabled={!canAssign || roleScopesLoading || roleScopesLoadedFor !== permTarget.id}
                      defaultLabel={domain === 'announcement' ? '未设置（公告管理按所属部门）' : '未设置（主管看所辖组织）'}
                      onChange={(next) => setRoleScopes((prev) => ({ ...prev, [domain]: next }))}
                    />
                  </div>
                </div>
              ))}
            </div>
          </>
        )}
        {canManageRoles && permTarget && !permTarget.canManage && !permTarget.permissionsFixed && (
          <div className="dialog-note">该角色超出当前账号的委派范围，仅可查看。</div>
        )}
      </Drawer>
    </Card>
  )
}
