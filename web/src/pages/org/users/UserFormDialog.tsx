import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Button, Form, Input, Message, Modal, Radio, Select, Tabs, TreeSelect } from '@arco-design/web-react'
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
import { confirmDiscard } from '../../../hooks/useDiscardGuard'
import LoadError from '../../../components/LoadError'
import { isVersionConflict } from '../../../api/versionConflict'
import PasswordInput from '../../../components/PasswordInput'
import { ACCOUNT_NAME_MESSAGE, ACCOUNT_NAME_PATTERN, ACCOUNT_NAME_PLACEHOLDER } from '../../../utils/accountName'
import { passwordRule } from '../../../utils/password'
import PermissionOverridesPanel from './PermissionOverridesPanel'
import { overridePayload, overridesOf, sameOverrides, useAccessPreview, useScopePreview, type OverrideValues, type UserAccess } from './permissionOverrides'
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

function confirmRelease(items: string[]) {
  return new Promise<boolean>(resolve => {
    Modal.confirm({
      title: '确认移除最后一名负责人？',
      content: <>{items.join('、')} 将开放给所有具有相应操作权限的账号。</>,
      okText: '确认移除', cancelText: '继续编辑', okButtonProps: { status: 'danger' },
      onOk: () => { resolve(true) }, onCancel: () => { resolve(false) },
    })
  })
}

/** 新增 / 编辑账号；编辑时一并读取并提交该账号的数据范围覆盖值。 */
export default function UserFormDialog({ editing, roles, departments, optionsLoading, optionsError, canManage, onClose, onSaved }: Props) {
  const [form] = Form.useForm()
  const [saving, setSaving] = useState(false)
  const [conflict, setConflict] = useState(false)
  const [scopeError, setScopeError] = useState(false)
  const [scopeAttempt, retryScopes] = useState(0)
  const [outsourceError, setOutsourceError] = useState(false)
  const [outsourceAttempt, retryOutsource] = useState(0)
  const saveInFlight = useRef(false)
  const [scopeValues, setScopeValues] = useState<Record<string, ScopeDraft>>({})
  const [scopeOriginal, setScopeOriginal] = useState<Record<string, ScopeDraft>>({})
  const [scopeRows, setScopeRows] = useState<DataScopeResponse[]>([])
  const [scopesLoading, setScopesLoading] = useState(Boolean(editing))
  const [scopeLoadedFor, setScopeLoadedFor] = useState<number | null>(null)
  // 负责的外发类型：导入与发送各一份，按账号设定；没人负责的类型，有功能权限的人都能做。
  const canAssignOutsource = useAuth((s) => s.hasPerm(OUTSOURCE_PERMISSIONS.typeOwnerManage))
  const [outsourceTypes, setOutsourceTypes] = useState<OutsourceTypes | null>(null)
  const [importTypeIds, setImportTypeIds] = useState<number[]>([])
  const [sendTypeIds, setSendTypeIds] = useState<number[]>([])
  // 个人权限调整需要 user:grant；没加载成功时不提交，避免把已有设定清空。
  const canGrant = useAuth((s) => s.hasPerm('user:grant'))
  const canSeeAccess = useAuth((s) => s.hasPerm('user:access_view')) || canGrant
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

  // 加载失败时保留“未知”，不可当成空值写回。
  const editingId = editing?.id
  useEffect(() => {
    if (editingId === undefined || !canSeeAccess) return
    let active = true
    http.get<ApiResponses['GET /admin/users/{id}/data-scopes']>(`/admin/users/${editingId}/data-scopes`, { quietNetworkError: true } as QuietRequestConfig)
      .then((response) => {
        if (!active) return
        const rows = response.data as DataScopeResponse[]
        const values = draftsOf(rows)
        setScopeValues(values)
        setScopeOriginal(values)
        setScopeRows(rows)
        setScopeLoadedFor(editingId)
      })
      .catch(() => { if (active) setScopeError(true) })
      .finally(() => { if (active) setScopesLoading(false) })
    return () => { active = false }
  }, [editingId, scopeAttempt, canSeeAccess])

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
      .catch(() => { if (active) setOutsourceError(true) })
    return () => { active = false }
  }, [editingId, canAssignOutsource, outsourceAttempt])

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

  const accessPreview = useAccessPreview(canGrant ? editingId : undefined, previewRoleId, onAccessLoaded)
  const department = Form.useWatch('departmentId', form) as string | undefined
  const departmentId = Number(department ?? editing?.departmentId)
  const roleId = Number(selectedRole ?? editingRoleId)
  const departmentChanged = Boolean(editing && departmentId !== editing.departmentId)
  const changedScopes = SCOPE_DOMAINS.filter(({ domain }) => !sameScope(scopeValues[domain], scopeOriginal[domain]))
  const invalidScope = changedScopes.find(({ domain }) => scopeValues[domain]?.scope === 'ORGS' && !scopeValues[domain].orgIds.length)
  const overridesChanged = Boolean(overridesSaved && !sameOverrides(overrides, overridesSaved))
  const importChanged = Boolean(outsourceTypes && !sameIds(importTypeIds, outsourceTypes.importTypeIds))
  const sendChanged = Boolean(outsourceTypes && !sameIds(sendTypeIds, outsourceTypes.sendTypeIds))
  const authChanged = Boolean(previewRoleId || departmentChanged || changedScopes.length || overridesChanged)
  const draftScopes = changedScopes.map(({ domain }) => scopePayload(domain, scopeValues[domain]))
  const extraChanges = {
    ...(draftScopes.length ? { scopes: draftScopes } : {}),
    ...(overridesChanged ? { permissionOverrides: overridePayload(overrides) } : {}),
  }
  const scopesReady = !editing || scopeLoadedFor === editing.id
  const needsPreview = editing ? canSeeAccess && (authChanged || scopeRows.some(row => row.effectiveScope === 'ORG')) : canGrant
  const scopeBody = needsPreview && scopesReady && !invalidScope && roleId && departmentId
    ? JSON.stringify({ userId: editingId, roleId, departmentId, ...extraChanges }) : null
  const preview = useScopePreview(scopeBody)
  const admin = accessPreview.access?.isSystemAdmin ?? (preview.rows ?? (previewRoleId ? [] : scopeRows))
    .some(row => row.domain === 'oem_transfer' && row.source === '系统管理员')
  const adminConflict = admin && (overridesChanged || changedScopes.some(({ domain }) => domain === 'oem_transfer'))
  const denied = (!canGrant && (overridesChanged || changedScopes.length > 0 || previewRoleId))
    || (!canAssignOutsource && (importChanged || sendChanged))
  const accessBlocked = Boolean((previewRoleId || overridesChanged) && !accessPreview.access)
  const previewBlocked = authChanged && canSeeAccess && (!scopesReady || !preview.rows || !scopeBody)
  const dirty = authChanged || sendChanged || importChanged
  const pendingPreview = (previewBlocked && !preview.failed && !scopeError && !invalidScope)
    || (accessBlocked && !accessPreview.failed)
  const lastImport = (outsourceTypes?.lastImportTypeIds ?? []).filter(id => !importTypeIds.includes(id))
  const lastSend = (outsourceTypes?.lastSendTypeIds ?? []).filter(id => !sendTypeIds.includes(id))
  const releases = [
    ...lastImport.map(id => `导入 · ${outsourceTypes?.options.find(type => type.id === id)?.code ?? id}`),
    ...lastSend.map(id => `发送 · ${outsourceTypes?.options.find(type => type.id === id)?.code ?? id}`),
  ]

  const submit = async () => {
    if (saveInFlight.current || conflict) return
    if (invalidScope) return Message.warning(`请为「${invalidScope.label}」选择组织`)
    if (denied || adminConflict || accessBlocked || previewBlocked) {
      Message.warning(pendingPreview ? '正在计算权限与范围，请稍候' : '请先核对权限与范围，再保存用户')
      return
    }
    saveInFlight.current = true
    setSaving(true)
    try {
      const v = await form.validate().catch(() => null)
      if (!v) return
      const selectedDepartmentId = Number(v.departmentId)
      const selectedRoleId = Number(v.roleId)
      const keepsUnavailableRole = editing?.status === 'DISABLED' && editingRoleUnavailable && selectedRoleId === editingRoleId
      if (optionsLoading || optionsError || (!roles.some((role) => role.id === selectedRoleId) && !keepsUnavailableRole)) {
        Message.error('组织和角色选项尚未就绪，请重试加载')
        return
      }
      if (roleId !== selectedRoleId || departmentId !== selectedDepartmentId) {
        Message.warning('组织或角色已变化，请重新核对')
        return
      }
      const email = v.email?.trim() ?? ''
      if (editing) {
        const patch = {
          ...(v.realName !== editing.realName ? { realName: v.realName } : {}),
          ...(email !== editing.email ? { email } : {}),
          ...(departmentChanged ? { departmentId } : {}),
          ...(previewRoleId ? { roleId } : {}),
          ...(v.networkScope !== (editing.networkScope ?? 'ANY') ? { networkScope: v.networkScope } : {}),
          ...extraChanges,
          ...(importChanged ? { outsourceImportTypeIds: importTypeIds } : {}),
          ...(sendChanged ? { outsourceSendTypeIds: sendTypeIds } : {}),
        }
        if (!Object.keys(patch).length) {
          Message.info('没有需要保存的修改')
          return
        }
        if (releases.length && !await confirmRelease(releases)) return
        await saveMutation.mutateAsync({
          id: editing.id,
          payload: {
            ...patch,
            expectedAuthorizationVersion: editing.authorizationVersion,
            ...(preview.rows?.[0]?.scopeVersion ? { expectedScopeVersion: preview.rows[0].scopeVersion } : {}),
            ...(lastImport.length ? { confirmedLastImportTypeIds: lastImport } : {}),
            ...(lastSend.length ? { confirmedLastSendTypeIds: lastSend } : {}),
          },
        })
        Message.success('用户已更新')
      } else {
        await saveMutation.mutateAsync({ payload: { ...v, email, departmentId, roleId, ...extraChanges, ...(preview.rows?.[0]?.scopeVersion ? { expectedScopeVersion: preview.rows[0].scopeVersion } : {}) } })
        Message.success('用户已创建（首次登录需改密）')
      }
      onClose()
    } catch (error) {
      // 请求层已显示具体错误，保留草稿供核对。版本冲突时不能基于旧授权再次保存；
      // 同时让列表重读，关闭后重新打开拿到的才是新版本。
      if (isVersionConflict(error)) {
        setConflict(true)
        onSaved()
      }
    } finally {
      saveInFlight.current = false
      setSaving(false)
    }
  }

  // 控件被禁用时说明缺哪项权限：新建账号可以选角色，但数据范围仍要授权权限。
  const grantHint = !canGrant && <HelpTip label="缺少授权权限" content="需要「分配角色、个人权限与数据范围」权限" />
  const roleLocked = editing !== null && !canGrant
  // 把“仅内网”放开成任意网络是授权操作，和后端一致。
  const widenLocked = !canGrant && editing?.networkScope === 'INTERNAL_ONLY'
  // 能调整个人权限时，数据范围随权限一起放在所属页面里；否则留在基本资料里。
  const scopeInPanel = Boolean(editing && canGrant)
  const scopeSelect = (domain: ScopeDomain) => {
    const label = SCOPE_DOMAINS.find((item) => item.domain === domain)!.label
    const before = scopeRows.find(row => row.domain === domain)
    const after = preview.rows?.find(row => row.domain === domain)
    const fixed = domain === 'oem_transfer' && admin
    const effective = after ?? (!authChanged ? before : undefined)
    const orgs = after?.organizationNames ?? []
    const summary = effective ? [effective.effectiveScopeLabel, effective.source].filter(Boolean).join(' · ') : ''
    return (
      <>
        {fixed ? <span>全部 · 系统管理员固定</span> : (
          <ScopeSelect
            label={label}
            orgs={formDeptTreeData}
            value={scopeValues[domain]}
            loading={scopesLoading}
            disabled={saving || !canGrant || !scopesReady || (domain === 'oem_transfer' && Boolean(previewRoleId && !accessPreview.access))}
            defaultLabel={scopeError ? '范围未知' : '跟随角色默认'}
            onChange={(next) => setScopeValues((prev) => ({ ...prev, [domain]: next }))}
          />
        )}
        {!fixed && summary && (
          <div className="perm-note" role="status">
            {authChanged || !editing ? '保存后' : '当前'} · {summary}
            {orgs.length > 0 && <div>{orgs.slice(0, 3).join('、')}{orgs.length > 3 && (
              <>等 {orgs.length} 个组织<HelpTip label={`${label}覆盖组织`} content={orgs.join('、')} /></>
            )}</div>}
            {after?.effectiveScope === 'ORG' && !orgs.length && <div>没有匹配的有效组织</div>}
          </div>
        )}
      </>
    )
  }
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
  <Form disabled={saving} onSubmit={() => void submit()} form={form} layout="vertical" initialValues={initialValues}>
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
          disabled={optionsError || saving}
          filterTreeNode={filterTreeNodeByTitle}
        />
      </Form.Item>
      <Form.Item label={<>角色{roleLocked && grantHint}</>} field="roleId" rules={[{ required: true, message: '请选择角色' }]}>
        <Select showSearch placeholder="选择角色" loading={optionsLoading} disabled={optionsError || roleLocked || saving}>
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
      <Form.Item className="form-grid-full" label={<>登录网络{widenLocked && grantHint}</>} field="networkScope">
        <Radio.Group aria-label="登录网络">
          <Radio value="INTERNAL_ONLY">{NETWORK_SCOPE_LABELS.INTERNAL_ONLY}</Radio>
          <Radio value="ANY" disabled={widenLocked}>{NETWORK_SCOPE_LABELS.ANY}</Radio>
        </Radio.Group>
      </Form.Item>
      {canManage && canSeeAccess && !scopeInPanel && SCOPE_DOMAINS.map(({ domain, label }) => (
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
              disabled={saving}
              placeholder="未指定"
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
      <div className="dialog-note">有分工时，仅负责人和系统管理员能执行。无人负责时，所有有相应权限的账号都能执行。</div>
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
      okButtonProps={{ disabled: Boolean(conflict || adminConflict || denied || invalidScope || previewBlocked || accessBlocked) }}
      onCancel={() => { if (!saveInFlight.current) confirmDiscard(dirty || form.getTouchedFields().length > 0, onClose) }}
    >
      {departmentChanged && !canSeeAccess && <div role="alert">更换所属组织可能改变可见范围，当前账号无权读取范围详情。</div>}
      {conflict && <div role="alert">账号授权已变更，请核对草稿后关闭并重新打开。</div>}
      {scopeError && <LoadError message="数据范围加载失败，无法核对范围" onRetry={() => { setScopeError(false); setScopesLoading(true); retryScopes(n => n + 1) }} />}
      {outsourceError && <LoadError message="外发分工加载失败，本次保存不会修改分工" onRetry={() => { setOutsourceError(false); retryOutsource(n => n + 1) }} />}
      {accessPreview.failed && (
        <LoadError message={accessBlocked ? '权限预览失败，修改已保留，重试成功后才能保存' : '个人权限加载失败，本次保存不会修改个人权限'}
          onRetry={accessPreview.retry} />
      )}
      {preview.failed && <LoadError message="数据范围预览失败，请重试" onRetry={preview.retry} />}
      {pendingPreview && !denied && <div role="status">正在计算权限与范围…</div>}
      {invalidScope && <div role="alert">请为「{invalidScope.label}」选择组织</div>}
      {denied && <div role="alert">当前账号已失去本次修改需要的权限，请重新打开。</div>}
      {adminConflict && (
        <div role="alert">
          系统管理员无法单独调整权限或传递单范围。
          <Button size="small" disabled={saving} onClick={() => {
            setOverrides(overridesSaved ?? {})
            setScopeValues(prev => ({ ...prev, oem_transfer: scopeOriginal.oem_transfer }))
          }}>撤销这两项修改</Button>
        </div>
      )}
      {editing && canGrant ? (
        <Tabs defaultActiveTab="profile">
          <Tabs.TabPane key="profile" title="基本资料">{profileForm}</Tabs.TabPane>
          <Tabs.TabPane key="access" title="权限">
            <PermissionOverridesPanel userId={editing.id} previewRoleId={previewRoleId} value={overrides} onChange={setOverrides} access={accessPreview.access} failed={accessPreview.failed} disabled={saving} renderScope={panelScope} />
          </Tabs.TabPane>
        </Tabs>
      ) : profileForm}
    </Modal>
  )
}
