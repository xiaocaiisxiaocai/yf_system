import { Button, Modal, Popconfirm, Radio, Select, Space, TreeSelect, Typography } from '@arco-design/web-react'
import DangerPopconfirm from '../../../components/DangerPopconfirm'
import type { BatchEdit } from './useBatchEdit'
import {
  BATCH_EDIT_LABELS, filterTreeNodeByTitle, MAX_BATCH_USERS, NETWORK_SCOPE_LABELS,
  type DeptTreeData, type RoleOpt,
} from './shared'

/** 选中账号后出现的批量操作条。 */
export function BatchToolbar({ batch, selectedCount, onClear, rolesReady, organizationsReady, onVendorScope }: {
  batch: BatchEdit
  selectedCount: number
  onClear: () => void
  rolesReady: boolean
  organizationsReady: boolean
  onVendorScope?: () => void
}) {
  const { canManage, canGrant, canStatus, pending, disabled, open, submit } = batch
  return (
    <div className="page-toolbar responsive-toolbar">
      <Space wrap>
        <Typography.Text>已选 {selectedCount} 项</Typography.Text>
        <Button type="text" size="small" disabled={pending} onClick={onClear}>取消选择</Button>
        {selectedCount > MAX_BATCH_USERS && <Typography.Text type="error">每次最多操作 100 项</Typography.Text>}
        {canGrant && (
          <Button size="small" disabled={disabled || !rolesReady} onClick={() => open('roleId')}>
            {BATCH_EDIT_LABELS.roleId}
          </Button>
        )}
        {onVendorScope && <Button size="small" disabled={disabled} onClick={onVendorScope}>批量设置厂商范围</Button>}
        {canManage && <>
          <Button size="small" disabled={disabled} onClick={() => open('networkScope')}>
            {BATCH_EDIT_LABELS.networkScope}
          </Button>
          <Button size="small" disabled={disabled || !organizationsReady} onClick={() => open('departmentId')}>
            {BATCH_EDIT_LABELS.departmentId}
          </Button>
        </>}
        {canStatus && <>
          <Popconfirm title={`启用所选 ${selectedCount} 个账号？`} okText="确认启用" onOk={() => submit({ status: 'ACTIVE' })}>
            <Button size="small" disabled={disabled}>启用</Button>
          </Popconfirm>
          <DangerPopconfirm title={`停用所选 ${selectedCount} 个账号？`} okText="确认停用" onOk={() => submit({ status: 'DISABLED' })}>
            <Button size="small" status="danger" disabled={disabled}>停用</Button>
          </DangerPopconfirm>
        </>}
      </Space>
    </div>
  )
}

/** 批量改角色 / 登录网络 / 组织的弹窗，以及部分失败时的明细弹窗。 */
export function BatchEditDialogs({ batch, roles, deptTreeData }: {
  batch: BatchEdit
  roles: RoleOpt[]
  deptTreeData: DeptTreeData[]
}) {
  const { field, changes, setChanges, failures, clearFailures, inFlight, pending, disabled, close, submit } = batch
  return (
    <>
      <Modal
        title={field ? BATCH_EDIT_LABELS[field] : ''}
        visible={field !== null && (field === 'roleId' ? batch.canGrant : batch.canManage)}
        style={{ width: 360, maxWidth: 'calc(100vw - 32px)' }}
        unmountOnExit
        confirmLoading={pending}
        closable={!pending}
        maskClosable={!pending}
        escToExit={!pending}
        okButtonProps={{ disabled: !field || changes[field] == null || disabled }}
        cancelButtonProps={{ disabled: pending }}
        onOk={() => submit(changes)}
        onCancel={() => { if (!inFlight.current) close() }}
      >
        {field === 'roleId' && (
          <Select showSearch placeholder="选择角色" value={changes.roleId ?? undefined} onChange={(roleId) => setChanges({ roleId })}>
            {roles.map((role) => <Select.Option key={role.id} value={role.id}>{role.name}</Select.Option>)}
          </Select>
        )}
        {field === 'networkScope' && (
          <Radio.Group aria-label="登录网络" value={changes.networkScope} onChange={(networkScope) => setChanges({ networkScope })}>
            <Radio value="INTERNAL_ONLY">{NETWORK_SCOPE_LABELS.INTERNAL_ONLY}</Radio>
            <Radio value="ANY">{NETWORK_SCOPE_LABELS.ANY}</Radio>
          </Radio.Group>
        )}
        {field === 'departmentId' && (
          <TreeSelect
            showSearch
            placeholder="选择组织"
            treeData={deptTreeData}
            value={changes.departmentId?.toString()}
            onChange={(id) => setChanges({ departmentId: Number(id) })}
            filterTreeNode={filterTreeNodeByTitle}
          />
        )}
      </Modal>
      <Modal
        className="form-dialog"
        title={`操作失败（${failures.length} 项）`}
        visible={failures.length > 0}
        unmountOnExit
        footer={<Button type="primary" onClick={clearFailures}>关闭</Button>}
        onCancel={clearFailures}
      >
        <ul style={{ maxHeight: 'min(50dvh, 360px)', overflowY: 'auto', paddingInlineStart: 20, margin: 0 }}>
          {failures.map(({ id, employeeNo, message }) => (
            <li key={id}><strong>{employeeNo ?? `#${id}`}</strong>：{message}</li>
          ))}
        </ul>
      </Modal>
    </>
  )
}
