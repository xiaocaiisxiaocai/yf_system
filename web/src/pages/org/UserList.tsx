import { DEFAULT_PAGE_SIZE } from '../../components/tablePagination'
import { useCallback, useEffect, useMemo, useState } from 'react'
import { useUrlNumber, useUrlOptional, useUrlString } from '../../hooks/useUrlStates'
import { useClampPage } from '../../hooks/useClampPage'
import { useMutation, useQuery } from '@tanstack/react-query'
import { Button, Card, Empty, Input, Message, Result, Select, Space, TreeSelect, Typography } from '@arco-design/web-react'
import ResizableTable from '../../components/ResizableTable'
import { IconPlus } from '@arco-design/web-react/icon'
import http, { type QuietRequestConfig } from '../../api/client'
import { createSessionQueryScope, queryClient } from '../../api/queryClient'
import { useShallow } from 'zustand/react/shallow'
import { useAuth } from '../../store/auth'
import { type PageResp } from '../../api/types'
import type { ApiResponses } from '../../api/types'
import LoadError from '../../components/LoadError'
import ExcelImportDialog, { type ImportBatchOutcome } from '../../components/ExcelImportDialog'
import { BatchEditDialogs, BatchToolbar } from './users/BatchEditDialogs'
import AccessDetails from './users/AccessDetails'
import VendorScopeDialog from './users/VendorScopeDialog'
import BatchVendorScopeDialog from './users/BatchVendorScopeDialog'
import ResetPasswordDialog from './users/ResetPasswordDialog'
import UserFormDialog from './users/UserFormDialog'
import { buildUserColumns } from './users/userColumns'
import {
  buildUserWorkbookSheets, exportUsersWorkbook, prepareUserImport,
  USER_EXPORT_HEADERS, USER_IMPORT_HEADER_ALIASES, USER_IMPORT_HEADERS, type InternalUserImportPayload,
} from './users/userExcel'
import { useBatchEdit } from './users/useBatchEdit'
import {
  departmentSections, EMPTY_ROLE_OPTIONS, filterTreeNodeByTitle, isAuthorizationError, MAX_BATCH_USERS, toTreeData,
  type DeptNode, type RoleOpt, type UserRow,
} from './users/shared'

export default function UserList() {
  const auth = useAuth(useShallow((state) => ({
    user: state.user,
    generation: state.generation,
    permissions: state.permissions,
    mustChangePassword: state.mustChangePassword,
  })))
  const canManageUsers = auth.permissions.includes('user:manage')
  const canCreate = auth.permissions.includes('user:create')
  const canStatus = auth.permissions.includes('user:status')
  const canResetPassword = auth.permissions.includes('user:reset_password')
  const canExport = auth.permissions.includes('user:export')
  const canDelete = canManageUsers && auth.permissions.includes('user:delete')
  const canImport = canCreate && auth.permissions.includes('user:import')
  const canGrant = canManageUsers && auth.permissions.includes('user:grant')
  const fullList = canManageUsers || auth.permissions.includes('user:view')
  const canSeeAccess = fullList && (auth.permissions.includes('user:access_view') || auth.permissions.includes('user:grant'))
  const [accessTarget, setAccessTarget] = useState<UserRow | null>(null)
  const canBatch = canManageUsers || canStatus
  const needsOptions = canManageUsers || canCreate || canExport
  const [sessionUserId, sessionGeneration, sessionGrants] = createSessionQueryScope(auth)
  const sessionScope = useMemo(
    () => [sessionUserId, sessionGeneration, sessionGrants] as const,
    [sessionGeneration, sessionGrants, sessionUserId],
  )
  const me = auth.user
  // 筛选和页码放在网址里：刷新或从别的页面回来后保持原样。
  const [keyword, setKeyword] = useUrlString('q')
  const [searchText, setSearchText] = useState(keyword)
  const [departmentRaw, setDepartmentRaw] = useUrlOptional('dept')
  const departmentNumber = Number(departmentRaw)
  const departmentId = Number.isSafeInteger(departmentNumber) && departmentNumber > 0 ? departmentNumber : undefined
  const setDepartmentId = useCallback((value: number | undefined) => setDepartmentRaw(value ? String(value) : undefined), [setDepartmentRaw])
  const [status, setStatus] = useUrlOptional('status')
  const [page, setPage] = useUrlNumber('page', 1)
  const [pageSize, setPageSize] = useUrlNumber('pageSize', DEFAULT_PAGE_SIZE)
  const [selectedIds, setSelectedIds] = useState<number[]>([])
  const [importOpen, setImportOpen] = useState(false)
  const [exporting, setExporting] = useState(false)
  // 弹窗各自持有草稿，这里只记「打开了什么」。
  const [formTarget, setFormTarget] = useState<{ editing: UserRow | null } | null>(null)
  const canAssignVendors = canGrant && auth.permissions.includes('outsource:vendor_scope')
  const [vendorTarget, setVendorTarget] = useState<UserRow | null>(null)
  const [batchVendorIds, setBatchVendorIds] = useState<number[] | null>(null)
  if (batchVendorIds && !canAssignVendors) setBatchVendorIds(null)
  const [resetTarget, setResetTarget] = useState<UserRow | null>(null)
  const usersQueryKey = useMemo(() => ['admin-users', sessionScope] as const, [sessionScope])
  const optionsQueryKey = useMemo(() => ['admin-user-options', sessionScope] as const, [sessionScope])

  const effectiveDepartmentId = needsOptions ? departmentId : undefined
  const hasActiveFilters = Boolean(keyword || effectiveDepartmentId || status)
  const usersQuery = useQuery({
    queryKey: [...usersQueryKey, { page, pageSize, keyword, departmentId: effectiveDepartmentId, status }],
    queryFn: async ({ signal }) => {
      const response = await http.get<ApiResponses['GET /admin/users']>('/admin/users', {
        params: { page, pageSize, keyword: keyword || undefined, departmentId: effectiveDepartmentId, status }, signal,
      })
      return response.data as PageResp<UserRow>
    },
  }, queryClient)
  const optionsQuery = useQuery({
    queryKey: optionsQueryKey,
    // 新增、编辑及导出模板需要组织和角色选项，单独启停、重置密码或查看不请求。
    enabled: needsOptions,
    queryFn: async ({ signal }) => {
      const config: QuietRequestConfig = { signal, quietNetworkError: true }
      const [departmentsResponse, rolesResponse] = await Promise.all([
        http.get<ApiResponses['GET /departments']>('/departments', config),
        http.get<ApiResponses['GET /admin/user-role-options']>('/admin/user-role-options', config),
      ])
      return { depts: departmentsResponse.data as DeptNode[], roles: rolesResponse.data as RoleOpt[] }
    },
  }, queryClient)

  const authorizationError = isAuthorizationError(usersQuery.error)
  const data = !authorizationError && usersQuery.data ? usersQuery.data : { list: [], total: 0, page, pageSize }
  const loading = usersQuery.isFetching
  // 只有在还没有任何数据时才用错误视图替换表格；后台刷新失败保留上次加载的列表并在上方提示。
  const usersFailed = usersQuery.isError && !usersQuery.isFetching
  const loadError = usersFailed && (authorizationError || !usersQuery.data)
  const refreshError = usersFailed && !loadError
  const roles = authorizationError || optionsQuery.isError ? EMPTY_ROLE_OPTIONS : optionsQuery.data?.roles ?? EMPTY_ROLE_OPTIONS
  const optionsLoading = needsOptions && optionsQuery.isFetching
  const optionsError = needsOptions && optionsQuery.isError && !optionsQuery.isFetching
  const loadedDepts = authorizationError || optionsQuery.isError ? undefined : optionsQuery.data?.depts
  const deptTreeData = useMemo(() => toTreeData(loadedDepts ?? []), [loadedDepts])
  const batchDeptTreeData = useMemo(() => toTreeData(loadedDepts ?? [], { disableInactive: true }), [loadedDepts])
  // 账号可以挂在事业部、部门或课别任一层级（如部门主管只属于部门）。
  const activeOrganizations = useMemo(() => departmentSections(loadedDepts ?? [])
    .filter(item => item.active), [loadedDepts])
  const userWorkbookSheets = useMemo(() => buildUserWorkbookSheets(activeOrganizations, roles), [activeOrganizations, roles])

  useEffect(() => {
    if (!authorizationError) return
    void queryClient.cancelQueries({ queryKey: usersQueryKey })
    void queryClient.cancelQueries({ queryKey: optionsQueryKey })
    queryClient.removeQueries({ queryKey: usersQueryKey })
    queryClient.removeQueries({ queryKey: optionsQueryKey })
  }, [authorizationError, optionsQueryKey, usersQueryKey])

  useClampPage(page, pageSize, setPage, usersQuery.data)

  const invalidateUsers = () => queryClient.invalidateQueries({ queryKey: usersQueryKey })
  const batch = useBatchEdit({
    canManage: canManageUsers,
    canGrant,
    canStatus,
    selectedIds,
    setSelectedIds,
    onDone: () => void invalidateUsers(),
  })

  const prepareImport = async (sourceRows: Parameters<typeof prepareUserImport>[0]) => {
    if (optionsLoading || optionsError || roles.length === 0 || !loadedDepts)
      throw new Error('组织或角色选项暂不可用，请刷新后重试')
    return prepareUserImport(sourceRows, activeOrganizations, roles)
  }
  const importUsers = async (rows: InternalUserImportPayload[]) => {
    const response = await http.post<ApiResponses['POST /admin/users/import']>('/admin/users/import', { rows })
    return response.data as unknown as ImportBatchOutcome
  }

  const exportUsers = async () => {
    if (!canExport || exporting) return
    setExporting(true)
    try {
      if (optionsError || !loadedDepts) throw new Error('组织和角色资料暂不可用，请重试')
      const count = await exportUsersWorkbook({ keyword: keyword || undefined, departmentId, status }, loadedDepts, userWorkbookSheets)
      Message.success(`已导出 ${count} 个账号；导出文件不包含密码`)
    } catch (error) {
      Message.error(error instanceof Error ? error.message : '账号导出失败')
    } finally {
      setExporting(false)
    }
  }

  const statusMutation = useMutation({
    mutationFn: (u: UserRow) => http.put<ApiResponses['PUT /admin/users/{id}/status']>(
      `/admin/users/${u.id}/status`, { status: u.status === 'ACTIVE' ? 'DISABLED' : 'ACTIVE' },
    ),
    onSuccess: invalidateUsers,
  }, queryClient)
  const deleteMutation = useMutation({
    mutationFn: (u: UserRow) => http.delete<ApiResponses['DELETE /admin/users/{id}']>(`/admin/users/${u.id}`),
    onSuccess: invalidateUsers,
  }, queryClient)

  const toggle = async (u: UserRow) => {
    await statusMutation.mutateAsync(u)
    Message.success(u.status === 'ACTIVE' ? '用户已停用' : '用户已启用')
  }
  const remove = async (u: UserRow) => {
    await deleteMutation.mutateAsync(u)
    Message.success('用户已删除')
  }

  if (authorizationError) {
    return (
      <Result
        status="403"
        title="用户管理不可用"
        subTitle="当前会话无权读取用户管理数据，请重新登录或联系管理员确认权限。"
      />
    )
  }

  const optionsUnready = optionsLoading || optionsError
  return (
    <Card className="page-card page-card--table">
      <h1 className="visually-hidden">用户管理</h1>
      <div className="page-toolbar responsive-toolbar">
        <Space wrap>
          <Input.Search
            allowClear
            placeholder={fullList ? '账号 / 姓名 / 邮箱' : '账号 / 姓名'}
            style={{ width: 260 }}
            value={searchText}
            onChange={setSearchText}
            onSearch={(v) => {
              const sameQuery = page === 1 && keyword === v
              setPage(1)
              setKeyword(v)
              if (sameQuery) void usersQuery.refetch()
            }}
            onClear={() => {
              const sameQuery = page === 1 && keyword === ''
              setPage(1)
              setKeyword('')
              setSearchText('')
              if (sameQuery) void usersQuery.refetch()
            }}
          />
          {needsOptions && (
            <TreeSelect
              allowClear
              showSearch
              placeholder="全部组织"
              style={{ width: 180 }}
              treeData={deptTreeData}
              loading={optionsLoading}
              disabled={optionsError}
              filterTreeNode={filterTreeNodeByTitle}
              value={departmentId ? String(departmentId) : undefined}
              onChange={(v) => {
                const next = v ? Number(v) : undefined
                const sameQuery = page === 1 && departmentId === next
                setPage(1)
                setDepartmentId(next)
                if (sameQuery) void usersQuery.refetch()
              }}
            />
          )}
          <Select
            allowClear
            placeholder="全部状态"
            style={{ width: 110 }}
            value={status}
            onChange={(v) => {
              const next = v as string | undefined
              const sameQuery = page === 1 && status === next
              setPage(1)
              setStatus(next)
              if (sameQuery) void usersQuery.refetch()
            }}
          >
            <Select.Option value="ACTIVE">启用</Select.Option>
            <Select.Option value="DISABLED">停用</Select.Option>
          </Select>
          {hasActiveFilters && (
            <Button onClick={() => {
              setSearchText('')
              setKeyword('')
              setDepartmentId(undefined)
              setStatus(undefined)
              setPage(1)
            }}>
              重置筛选
            </Button>
          )}
        </Space>
        {needsOptions && (
          <Space>
            {optionsError && <Button size="small" onClick={() => { void optionsQuery.refetch() }}>重试加载组织和角色</Button>}
            {(canCreate || canGrant) && !optionsLoading && !optionsError && roles.length === 0 && <Typography.Text type="warning">暂无启用的角色</Typography.Text>}
            {canImport && (
              <Button disabled={optionsUnready || roles.length === 0} onClick={() => setImportOpen(true)}>
                导入 Excel
              </Button>
            )}
            {canExport && (
              <Button loading={exporting} disabled={optionsUnready} onClick={() => void exportUsers()}>
                导出 Excel
              </Button>
            )}
            {canCreate && (
              <Button type="primary" icon={<IconPlus />} disabled={optionsUnready || roles.length === 0} onClick={() => setFormTarget({ editing: null })}>
                新增用户
              </Button>
            )}
          </Space>
        )}
      </div>
      {canBatch && selectedIds.length > 0 && (
        <BatchToolbar
          batch={batch}
          selectedCount={selectedIds.length}
          onClear={() => setSelectedIds([])}
          rolesReady={!optionsUnready && roles.length > 0}
          organizationsReady={!optionsUnready && activeOrganizations.length > 0}
          onVendorScope={canAssignVendors ? () => {
            if (!batch.inFlight.current && selectedIds.length > 0 && selectedIds.length <= MAX_BATCH_USERS) setBatchVendorIds([...selectedIds])
          } : undefined}
        />
      )}
      {refreshError && (
        <div role="status" style={{ display: 'flex', alignItems: 'center', gap: 8, paddingBottom: 8 }}>
          <Typography.Text type="error">加载失败</Typography.Text>
          <Typography.Text type="secondary">当前显示上次加载的数据</Typography.Text>
          <Button size="small" onClick={() => { void usersQuery.refetch() }}>重试</Button>
        </div>
      )}
      {loadError ? (
        <LoadError onRetry={() => { void usersQuery.refetch() }} />
      ) : (
        <ResizableTable tableId="users"
          className="page-table"
          noDataElement={loading ? <span /> : <Empty description={hasActiveFilters ? '没有符合条件的用户，请调整筛选条件' : '暂无用户'} />}
          rowKey="id"
          rowSelection={canBatch ? {
            type: 'checkbox',
            selectedRowKeys: selectedIds,
            checkCrossPage: true,
            preserveSelectedRowKeys: true,
            onChange: (keys) => { if (!batch.inFlight.current) setSelectedIds(keys.map(Number)) },
            checkboxProps: (row) => ({ disabled: batch.pending, 'aria-label': `选择 ${row.employeeNo}` }),
          } : undefined}
          loading={loading}
          data={data.list}
          scroll={{ x: 1060, y: 'var(--page-table-scroll-y)' }}
          columns={buildUserColumns({
            canManage: canManageUsers,
            canResetPassword,
            canStatus,
            canDelete,
            currentUserId: me?.id,
            viewerIsAdministrator: me?.isSystemAdmin === true,
            compact: !fullList,
            onAccess: canSeeAccess && !canGrant ? setAccessTarget : undefined,
            onVendorScope: canAssignVendors ? setVendorTarget : undefined,
            onEdit: (user) => setFormTarget({ editing: user }),
            onResetPassword: setResetTarget,
            onToggleStatus: toggle,
            onRemove: remove,
          })}
          pagination={{
            total: data.total,
            current: page,
            pageSize,
            onChange: (p, ps) => {
              const sameQuery = page === p && pageSize === ps
              setPage(ps === pageSize ? p : 1)
              setPageSize(ps)
              if (sameQuery) void usersQuery.refetch()
            },
          }}
        />
      )}

      {canBatch && <BatchEditDialogs batch={batch} roles={roles} deptTreeData={batchDeptTreeData} />}

      <ExcelImportDialog<InternalUserImportPayload>
        visible={canImport && importOpen}
        title="导入公司内部账号"
        templateName="公司内部账号导入模板.xlsx"
        requiredHeaders={USER_IMPORT_HEADERS}
        optionalHeaders={USER_EXPORT_HEADERS}
        headerAliases={USER_IMPORT_HEADER_ALIASES}
        templateSheets={userWorkbookSheets}
        maxRows={100}
        prepare={prepareImport}
        commit={importUsers}
        onImported={() => void invalidateUsers()}
        onClose={() => setImportOpen(false)}
      />

      {formTarget && (formTarget.editing ? canManageUsers : canCreate) && (
        <UserFormDialog
          editing={formTarget.editing}
          roles={roles}
          departments={loadedDepts}
          optionsLoading={optionsLoading}
          optionsError={optionsError}
          canManage={formTarget.editing ? canManageUsers : canCreate}
          onClose={() => setFormTarget(null)}
          onSaved={() => void invalidateUsers()}
        />
      )}
      {canSeeAccess && accessTarget && <AccessDetails key={accessTarget.id} user={accessTarget} onClose={() => setAccessTarget(null)} />}
      {canAssignVendors && vendorTarget && (
        <VendorScopeDialog key={vendorTarget.id} user={vendorTarget} onClose={() => setVendorTarget(null)} />
      )}
      {canAssignVendors && batchVendorIds && (
        <BatchVendorScopeDialog userIds={batchVendorIds} onClose={() => setBatchVendorIds(null)}
          onSaved={() => {
            setSelectedIds(ids => ids.filter(id => !batchVendorIds.includes(id)))
            setBatchVendorIds(null)
            void invalidateUsers()
          }} />
      )}
      {canResetPassword && resetTarget && (
        <ResetPasswordDialog user={resetTarget} onClose={() => setResetTarget(null)} onDone={() => void invalidateUsers()} />
      )}
    </Card>
  )
}
