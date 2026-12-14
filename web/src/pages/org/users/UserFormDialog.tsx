import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Form, Input, Message, Modal, Radio, Select, Tabs, TreeSelect } from '@arco-design/web-react'
import { useMutation } from '@tanstack/react-query'
import http, { type QuietRequestConfig } from '../../../api/client'
import { queryClient } from '../../../api/queryClient'
import { useAuth } from '../../../store/auth'
import { OUTSOURCE_PERMISSIONS } from '../../../outsource/outsourceNavigation'
import type { ApiResponses } from '../../../api/types'
import type { DataScopeResponse } from '../../../api/generated/api-types'
import EnterSubmit from '../../../components/EnterSubmit'
import ScopeSelect from '../../../components/ScopeSelect'
import { draftsOf, sameScope, scopeHelp, scopePayload, SCOPE_DOMAINS, type ScopeDraft } from '../../../components/dataScope'
import HelpTip from '../../../components/HelpTip'
import type { ScopeDomain } from '../../../components/permissions/permissionCatalog'
import { useDiscardGuard } from '../../../hooks/useDiscardGuard'
import PasswordInput from '../../../components/PasswordInput'
import { ACCOUNT_NAME_MESSAGE, ACCOUNT_NAME_PATTERN, ACCOUNT_NAME_PLACEHOLDER } from '../../../utils/accountName'
import { passwordRule } from '../../../utils/password'
import PermissionOverridesPanel from './PermissionOverridesPanel'
import { overridesOf, sameOverrides, type OverrideValues, type UserAccess } from './permissionOverrides'
import { optionalTextLengthRule, textLengthRule } from '../../../utils/textRules'
import {
  filterTreeNodeByTitle, NETWORK_SCOPE_LABELS, toTreeData,
  type DeptNode, type RoleOpt, type UserRow,
} from './shared'

type Props = {
  /** 编辑的账号；为空表示新增。 */
  editing: UserRow | null
  roles: RoleOpt[]
  departments: DeptNode[] | undefined
  optionsLoading: boolean
  optionsError: boolean
  canManage: boolean
  onClose: () => void
  onSaved: () => void
}

type OutsourceTypes = ApiResponses['GET /admin/users/{id}/outsource-types']
const sameIds = (a: number[], b: number[]) => a.length === b.length && a.every((id) => b.includes(id))

/** 新增 / 编辑账号；编辑时一并读取并提交该账号的数据范围覆盖值。 */
export default function UserFormDialog({ editing, roles, departments, optionsLoading, optionsError, canManage, onClose, onSaved }: Props) {
  const [form] = Form.useForm()
  const confirmDiscard = useDiscardGuard(form)
  const saveInFlight = useRef(false)
  const [scopeValues, setScopeValues] = useState<Record<string, ScopeDraft>>({})
  const [scopeOriginal, setScopeOriginal] = useState<Record<string, ScopeDraft>>({})
  const [scopeEffective, setScopeEffective] = useState<Record<string, string>>({})
  const [scopesLoading, setScopesLoading] = useState(Boolean(editing))
  const [scopeLoadedFor, setScopeLoadedFor] = useState<number | null>(null)
  // 负责的外发类型：导入与发送各一份，按账号设定；没人负责的类型，有功能权限的人都能做。
  const canAssignOutsource = useAuth((s) => s.hasPerm(OUTSOURCE_PERMISSIONS.typeOwnerManage))
  const [outsourceTypes, setOutsourceTypes] = useState<OutsourceTypes | null>(null)
  const [importTypeIds, setImportTypeIds] = useState<number[]>([])
  const [sendTypeIds, setSendTypeIds] = useState<number[]>([])
  // 个人权限调整需要 user:grant；没加载成功时不提交，避免把已有设定清空。
  const canGrant = useAuth((s) => s.hasPerm('user:grant'))
  const [overrides, setOverrides] = useState<OverrideValues>({})
  const [overridesSaved, setOverridesSaved] = useState<OverrideValues | null>(null)
  // 换角色预览会再读一次权限；个人调整只取第一次，之后不覆盖已经改到一半的内容。
  const overridesRead = useRef(false)
  const onAccessLoaded = useCallback((access: UserAccess) => {
    if (overridesRead.current) return
    overridesRead.current = true
    setOverrides(overridesOf(access))
    setOverridesSaved(overridesOf(access))
  }, [])
  const saveMutation = useMutation({
    mutationFn: async ({ id, payload }: { id?: number; payload: Record<string, unknown> }) => id
      ? http.put<ApiResponses['PUT /admin/users/{id}']>(`/admin/users/${id}`, payload)
      : http.post<ApiResponses['POST /admin/users']>('/admin/users', payload),
    onSuccess: onSaved,
  }, queryClient)
  const saving = saveMutation.isPending

  // 打开编辑时读取该账号的显式覆盖值；加载失败就保持“跟随角色默认”，避免误清空已有设置。
  const editingId = editing?.id
  useEffect(() => {
    if (editingId === undefined) return
    let active = true
    http.get<ApiResponses['GET /admin/users/{id}/data-scopes']>(`/admin/users/${editingId}/data-scopes`, { quietNetworkError: true } as QuietRequestConfig)
      .then((response) => {
        if (!active) return
        const rows = response.data as DataScopeResponse[]
        const values = draftsOf(rows)
        setScopeValues(values)
        setScopeOriginal(values)
        setScopeEffective(Object.fromEntries(rows.map((row) => [row.domain,
          row.source ? `${row.effectiveScopeLabel}，来自${row.source}` : row.effectiveScopeLabel])))
        setScopeLoadedFor(editingId)
      })
      .catch(() => { if (active) Message.error('数据范围加载失败，本次保存不会修改数据范围') })
      .finally(() => { if (active) setScopesLoading(false) })
    return () => { active = false }
  }, [editingId])

  useEffect(() => {
    if (editingId === undefined || !canAssignOutsource) return
    let active = true
    http.get<ApiResponses['GET /admin/users/{id}/outsource-types']>(`/admin/users/${editingId}/outsource-types`, { quietNetworkError: true } as QuietRequestConfig)
      .then((response) => {
        if (!active) return
        setOutsourceTypes(response.data)
        setImportTypeIds(response.data.importTypeIds)
        setSendTypeIds(response.data.sendTypeIds)
      })
      .catch(() => { if (active) Message.error('外发类型加载失败，本次保存不会修改外发类型') })
    return () => { active = false }
  }, [editingId, canAssignOutsource])

  const editingRoleId = editing?.roleId ?? editing?.roleIds?.[0]
  const editingRoleUnavailable = editingRoleId != null
    && !optionsLoading
    && !optionsError
    && !roles.some((role) => role.id === editingRoleId)
  const selectedRole = Form.useWatch('roleId', form) as number | undefined
  const previewRoleId = editing && selectedRole != null && Number(selectedRole) !== editingRoleId
    ? Number(selectedRole) : undefined
  const formDeptTreeData = useMemo(
    () => toTreeData(departments ?? [], { disableInactive: true, allowedInactiveId: editing?.departmentId ?? null }),
    [editing?.departmentId, departments],
  )
  const initialValues = editing ? {
    realName: editing.realName,
    email: editing.email,
    departmentId: editing.departmentId ? String(editing.departmentId) : undefined,
    roleId: editing.roleId ?? editing.roleIds?.[0],
    networkScope: editing.networkScope ?? 'ANY',
  } : { networkScope: 'ANY' }

  const submit = async () => {
    if (saveInFlight.current) return
    saveInFlight.current = true
    try {
      const v = await form.validate().catch(() => null)
      if (!v) return
      const selectedDepartmentId = v.departmentId ? Number(v.departmentId) : 0
      if (!selectedDepartmentId) {
        Message.error('请选择所属组织')
        return
      }
      const selectedRoleId = Number(v.roleId)
      const keepsUnavailableRole = editing?.status === 'DISABLED'
        && editingRoleUnavailable
        && selectedRoleId === editingRoleId
      if (optionsLoading || optionsError || (!roles.some((role) => role.id === selectedRoleId) && !keepsUnavailableRole)) {
        Message.error('组织和角色选项尚未就绪，请重试加载')
        return
      }
      const { roleId, networkScope, ...values } = v
      const payload = {
        ...values,
        // 邮箱可选；留空时提交空字符串（清空已有邮箱），该账号不再收到邮件通知。
        email: typeof values.email === 'string' ? values.email.trim() : '',
        departmentId: selectedDepartmentId,
        roleId: Number(roleId),
      }
      if (editing) {
        // 只提交真正改过的业务域：另一域可能已被他人调整，整份写回会把它恢复成旧值。
        // 范围草稿只在确实加载完成（属于当前编辑对象）时参与比较。
        const changedScopes = scopeLoadedFor === editing.id
          ? SCOPE_DOMAINS
            .filter(({ domain }) => !sameScope(scopeValues[domain], scopeOriginal[domain]))
          : []
        if (changedScopes.length > 0) {
          // 范围可能在打开弹窗后被另一位管理员收窄：写入前重读，避免旧表单把更宽的范围写回去。
          const latest = await http.get<ApiResponses['GET /admin/users/{id}/data-scopes']>(
            `/admin/users/${editing.id}/data-scopes`, { quietNetworkError: true } as QuietRequestConfig)
          const remote = draftsOf(latest.data as DataScopeResponse[])
          const conflict = changedScopes.some(({ domain }) => !sameScope(remote[domain], scopeOriginal[domain]))
          if (conflict) {
            Message.error('数据范围已被他人修改，请关闭编辑框后重新打开再保存')
            return
          }
        }
        // 资料与范围同一接口、同一事务提交：任何一步被拒绝都不会留下半状态。
        await saveMutation.mutateAsync({
          id: editing.id,
          payload: {
            realName: payload.realName,
            email: payload.email,
            departmentId: payload.departmentId,
            roleId: payload.roleId,
            ...(networkScope !== (editing.networkScope ?? 'ANY') ? { networkScope } : {}),
            ...(changedScopes.length > 0
              ? { scopes: changedScopes.map(({ domain }) => scopePayload(domain, scopeValues[domain])) }
              : {}),
            ...(overridesSaved && !sameOverrides(overrides, overridesSaved)
              ? { permissionOverrides: Object.entries(overrides).map(([id, effect]) => ({ permissionId: Number(id), effect })) }
              : {}),
            // 只提交改过的一份；没加载成功时不提交，避免把已有设定清空。
            ...(outsourceTypes && !sameIds(importTypeIds, outsourceTypes.importTypeIds) ? { outsourceImportTypeIds: importTypeIds } : {}),
            ...(outsourceTypes && !sameIds(sendTypeIds, outsourceTypes.sendTypeIds) ? { outsourceSendTypeIds: sendTypeIds } : {}),
          },
        })
        Message.success('用户已更新')
      } else {
        // 创建时给出的范围直接写在同一个事务里；留空表示跟随角色默认。
        const newScopes = SCOPE_DOMAINS
          .filter(({ domain }) => scopeValues[domain]?.scope)
          .map(({ domain }) => scopePayload(domain, scopeValues[domain]))
        await saveMutation.mutateAsync({
          payload: { ...payload, networkScope, ...(newScopes.length > 0 ? { scopes: newScopes } : {}) },
        })
        Message.success('用户已创建（首次登录需改密）')
      }
      onClose()
    } finally {
      saveInFlight.current = false
    }
  }

  // 控件被禁用时说明缺哪项权限：新建账号可以选角色，但数据范围仍要授权权限。
  const grantHint = !canGrant && <HelpTip label="缺少授权权限" content="需要「分配角色、个人权限与数据范围」权限" />
  const roleLocked = editing !== null && !canGrant
  // 能调整个人权限时，数据范围随权限一起放在所属页面里；否则留在基本资料里。
  const scopeInPanel = Boolean(editing && canGrant)
  const scopeSelect = (domain: ScopeDomain) => (
    <ScopeSelect
      label={SCOPE_DOMAINS.find((item) => item.domain === domain)!.label}
      orgs={formDeptTreeData}
      value={scopeValues[domain]}
      loading={scopesLoading}
      disabled={!canGrant || scopesLoading || (editing !== null && scopeLoadedFor !== editing.id)}
      defaultLabel={previewRoleId !== undefined ? '跟随角色默认（保存后按新角色计算）'
        : `跟随角色默认${scopeEffective[domain] ? `（当前：${scopeEffective[domain]}）` : ''}`}
      onChange={(next) => setScopeValues((prev) => ({ ...prev, [domain]: next }))}
    />
  )
  const panelScope = (domain: ScopeDomain) => {
    const { label } = SCOPE_DOMAINS.find((item) => item.domain === domain)!
    return (
      <div className="perm-scope">
        <span className="perm-scope-label">{label}<HelpTip label={label} content={scopeHelp(domain, false)} /></span>
        <div className="perm-scope-control">{scopeSelect(domain)}</div>
      </div>
    )
  }

  const profileForm = (
  <Form onSubmit={() => void submit()} form={form} layout="vertical" initialValues={initialValues}>
    <div className="form-grid">
      {!editing && (
        <>
          <Form.Item label="账号" field="employeeNo" rules={[{ required: true, message: '请输入账号' }, { match: ACCOUNT_NAME_PATTERN, message: ACCOUNT_NAME_MESSAGE }]}>
            <Input autoFocus placeholder={ACCOUNT_NAME_PLACEHOLDER} />
          </Form.Item>
          <Form.Item label="初始密码" field="password" rules={[{ required: true, message: '请输入初始密码' }, passwordRule]}>
            <PasswordInput placeholder="5-20 位" />
          </Form.Item>
        </>
      )}
      <Form.Item label="姓名" field="realName" rules={[{ required: true, message: '请输入姓名' }, textLengthRule('姓名', 32)]}>
        <Input placeholder="姓名" />
      </Form.Item>
      <Form.Item label="邮箱" field="email" rules={[{ type: 'email', message: '邮箱格式不正确' }, optionalTextLengthRule('邮箱', 128)]}>
        <Input placeholder="name@example.com" />
      </Form.Item>
      <Form.Item label="所属组织" field="departmentId" rules={[{ required: true, message: '请选择所属组织' }]}>
        <TreeSelect
          showSearch
          placeholder="选择组织"
          treeData={formDeptTreeData}
          loading={optionsLoading}
          disabled={optionsError}
          filterTreeNode={filterTreeNodeByTitle}
        />
      </Form.Item>
      <Form.Item label={<>角色{roleLocked && grantHint}</>} field="roleId" rules={[{ required: true, message: '请选择角色' }]}>
        <Select showSearch placeholder="选择角色" loading={optionsLoading} disabled={optionsError || roleLocked}>
          {editingRoleUnavailable && (
            <Select.Option key={editingRoleId} value={editingRoleId} disabled>
              {editing?.roleName || `角色 #${editingRoleId}`}（已停用）
            </Select.Option>
          )}
          {roles.map((r) => (
            <Select.Option key={r.id} value={r.id}>{r.name}</Select.Option>
          ))}
        </Select>
      </Form.Item>
      <Form.Item className="form-grid-full" label="登录网络" field="networkScope">
        <Radio.Group aria-label="登录网络">
          <Radio value="INTERNAL_ONLY">{NETWORK_SCOPE_LABELS.INTERNAL_ONLY}</Radio>
          <Radio value="ANY">{NETWORK_SCOPE_LABELS.ANY}</Radio>
        </Radio.Group>
      </Form.Item>
      {canManage && !scopeInPanel && SCOPE_DOMAINS.map(({ domain, label }) => (
        <Form.Item key={domain} label={<>{label}{grantHint || <HelpTip label={label} content={scopeHelp(domain, false)} />}</>}>
          {scopeSelect(domain)}
        </Form.Item>
      ))}
    </div>
    {editing && canAssignOutsource && outsourceTypes && (
      <div className="form-grid">
        {([
          ['导入分工', importTypeIds, setImportTypeIds, '指定该账号负责导入的外发类型；仍需有导入的功能权限。'],
          ['发送分工', sendTypeIds, setSendTypeIds, '指定该账号负责发送邮件的外发类型；仍需有发送的功能权限。'],
        ] as const).map(([label, value, setValue, help]) => (
          <Form.Item key={label} label={<>{label}<HelpTip label={label} content={help} /></>}>
            <Select
              aria-label={label}
              mode="multiple"
              allowClear
              placeholder="不限"
              value={value}
              onChange={(ids: number[]) => setValue(ids)}
              options={outsourceTypes.options.map((type) => ({
                label: `${type.code}【${type.name}】${type.status === 'ACTIVE' ? '' : '（已停用）'}`, value: type.id,
              }))}
            />
          </Form.Item>
        ))}
      </div>
    )}
    {editing && canAssignOutsource && outsourceTypes && (
      <div className="dialog-note">外发类型一旦有人负责，该动作就只有负责的人和系统管理员能做。</div>
    )}
    {!editing && <div className="dialog-note">新用户首次登录时需要修改初始密码。</div>}
    <EnterSubmit />
  </Form>
  )

  return (
    <Modal
      className="form-dialog"
      style={scopeInPanel ? { width: 'min(920px, calc(100vw - 32px))' } : undefined}
      title={editing ? '编辑用户' : '新增用户'}
      visible
      unmountOnExit
      confirmLoading={saving}
      closable={!saving}
      maskClosable={!saving}
      escToExit={!saving}
      cancelButtonProps={{ disabled: saving }}
      okText={editing ? '保存用户' : '创建用户'}
      onOk={submit}
      onCancel={() => { if (!saving) confirmDiscard(onClose) }}
    >
      {editing && canGrant ? (
        <Tabs defaultActiveTab="profile">
          <Tabs.TabPane key="profile" title="基本资料">{profileForm}</Tabs.TabPane>
          <Tabs.TabPane key="access" title="权限">
            <PermissionOverridesPanel userId={editing.id} previewRoleId={previewRoleId} value={overrides} onChange={setOverrides} onLoaded={onAccessLoaded} disabled={saving} renderScope={panelScope} />
          </Tabs.TabPane>
        </Tabs>
      ) : profileForm}
    </Modal>
  )
}
