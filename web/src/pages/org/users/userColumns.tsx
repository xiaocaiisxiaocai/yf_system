import { Button, Popconfirm, Tag, Tooltip } from '@arco-design/web-react'
import type { TableColumnProps } from '@arco-design/web-react'
import { actionSlots } from '../../../components/ActionSlots'
import DangerPopconfirm from '../../../components/DangerPopconfirm'
import StatusTag from '../../../components/StatusTag'
import { fmtTime } from '../../../api/types'
import { NETWORK_SCOPE_LABELS, type NetworkScope, type UserRow } from './shared'

type Options = {
  canManage: boolean
  canResetPassword: boolean
  canStatus: boolean
  canDelete: boolean
  currentUserId?: number
  /** 内置管理员只有系统管理员能维护，其他人看到的操作保留但不可用。 */
  viewerIsAdministrator?: boolean
  compact?: boolean
  onAccess?: (user: UserRow) => void
  onVendorScope?: (user: UserRow) => void
  onEdit: (user: UserRow) => void
  onResetPassword: (user: UserRow) => void
  onToggleStatus: (user: UserRow) => Promise<void>
  onRemove: (user: UserRow) => Promise<void>
}

/** 用户表格的列；内置管理员和当前登录账号的停用/删除按钮保留但不可用，各行操作上下对齐。 */
export function buildUserColumns({ canManage, canResetPassword, canStatus, canDelete, currentUserId, viewerIsAdministrator = false, compact, onAccess, onVendorScope, onEdit, onResetPassword, onToggleStatus, onRemove }: Options): TableColumnProps<UserRow>[] {
  const columns: TableColumnProps<UserRow>[] = [
    { title: '账号', dataIndex: 'employeeNo', width: 110, ellipsis: true },
    { title: '姓名', dataIndex: 'realName', width: 110, align: 'left' as const, ellipsis: true },
    {
      title: '组织',
      dataIndex: 'departmentName',
      width: 140,
      align: 'left' as const,
      render: (v?: string) => <span className="table-cell-wrap">{v || '-'}</span>,
    },
    {
      title: '角色',
      dataIndex: 'roleName',
      width: 150,
      render: (v?: string) => (v ? <Tag size="small" className="table-cell-wrap">{v}</Tag> : '-'),
    },
    { title: '邮箱', dataIndex: 'email', width: 220, align: 'left' as const, ellipsis: true, render: (v?: string) => v || '-' },
    {
      title: '登录网络', dataIndex: 'networkScope', width: 112,
      render: (value: NetworkScope) => <Tag size="small" color={value === 'INTERNAL_ONLY' ? 'orange' : undefined}>
        {NETWORK_SCOPE_LABELS[value ?? 'ANY']}
      </Tag>,
    },
    {
      title: '状态',
      dataIndex: 'status',
      width: 72,
      align: 'center' as const,
      render: (v: string) => <StatusTag status={v} />,
    },
    { title: '最近登录', dataIndex: 'lastLoginAt', width: 160, render: fmtTime },
    {
      title: '操作',
      width: (onVendorScope ? 280 : 200) + (onAccess ? 84 : 0),
      fixed: 'right' as const,
      render: (_: unknown, r: UserRow) => {
        const protectedAccount = r.employeeNo === 'admin' || r.id === currentUserId
        const adminLocked = r.employeeNo === 'admin' && !viewerIsAdministrator
        const lockedTip = '内置管理员只能由系统管理员维护'
        return actionSlots([
          canManage && (adminLocked
            ? <Tooltip key="edit" content={lockedTip}><Button size="mini" type="text" disabled>编辑</Button></Tooltip>
            : <Button key="edit" size="mini" type="text" onClick={() => onEdit(r)}>编辑</Button>),
          onAccess && <Button key="access" type="text" size="mini" onClick={() => onAccess(r)}>查看权限</Button>,
          onVendorScope && !protectedAccount && (
            <Button key="vendors" size="mini" type="text" onClick={() => onVendorScope(r)}>厂商范围</Button>
          ),
          canResetPassword && (adminLocked
            ? <Tooltip key="reset-password" content={lockedTip}><Button size="mini" type="text" disabled>重置密码</Button></Tooltip>
            : <Button key="reset-password" disabled={r.id === currentUserId} size="mini" type="text" onClick={() => onResetPassword(r)}>重置密码</Button>),
          canStatus && (protectedAccount ? (
            <Tooltip key="status" content={r.employeeNo === 'admin' ? '内置管理员不可停用' : '当前登录账号不可停用'}>
              <Button size="mini" type="text" status={r.status === 'ACTIVE' ? 'danger' : 'success'} disabled>
                {r.status === 'ACTIVE' ? '停用' : '启用'}
              </Button>
            </Tooltip>
          ) : r.status === 'ACTIVE' ? (
            <DangerPopconfirm key="status" title="停用后立即无法登录，确认？" onOk={() => onToggleStatus(r)}>
              <Button size="mini" type="text" status="danger">停用</Button>
            </DangerPopconfirm>
          ) : (
            <Popconfirm key="status" title="确认启用？" onOk={() => onToggleStatus(r)}>
              <Button size="mini" type="text" status="success">启用</Button>
            </Popconfirm>
          )),
          canDelete && (protectedAccount ? (
            <Tooltip key="delete" content={r.employeeNo === 'admin' ? '内置管理员不可删除' : '当前登录账号不可删除'}>
              <Button size="mini" type="text" status="danger" disabled>删除</Button>
            </Tooltip>
          ) : (
            <DangerPopconfirm key="delete" title="删除后不可恢复；存在历史业务记录时请改为停用。确认删除该用户？" onOk={() => onRemove(r)}>
              <Button size="mini" type="text" status="danger">删除</Button>
            </DangerPopconfirm>
          )),
        ], 'user')
      },
    },
  ]
  return compact ? columns.filter(column => !column.dataIndex || ['employeeNo', 'realName', 'status'].includes(String(column.dataIndex))) : columns
}
