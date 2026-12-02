import { Fragment, useCallback, useMemo, useRef, useState } from 'react'
import {
  Alert, Button, Card, Checkbox, Empty, Form, Input, Message, Modal, Select, Space, Spin, Switch, Tag, Tooltip, TreeSelect, Typography,
} from '@arco-design/web-react'
import { IconArrowDown, IconArrowUp, IconDelete, IconPlus } from '@arco-design/web-react/icon'
import { isVersionConflict } from '../../../api/versionConflict'
import { oemRequestError } from '../../api/requestError'
import type { DepartmentNode, FlowNode, FlowNodeInput, FlowTemplate, RoutingPreview } from '../../api/types'
import { useOem } from '../../OemContext'
import { useHubSwitcher } from '../hubSwitcherContext'
import { useLatestRequest, useLoadEffect } from '../../useLoadEffect'
import StatusTag from '../../../components/StatusTag'
import EnterSubmit from '../../../components/EnterSubmit'
import { confirmDiscard } from '../../../hooks/useDiscardGuard'

const SOURCES = [
  { value: 'DIRECT_LEADER', label: '上级主管' },
  { value: 'SPECIFIED_USERS', label: '指定人员' },
]
const SELF_POLICIES = [
  { value: 'DESIGNATED', label: '改由备用审批人审批' },
  { value: 'SKIP', label: '本节点免审' },
  { value: 'BLOCK', label: '禁止发送' },
]

interface Person { id: number; employeeNo: string | null; realName: string | null }

function PeoplePicker({ value, onChange }: { value: Person[]; onChange: (next: Person[]) => void }) {
  const { api } = useOem()
  const beginSearch = useLatestRequest()
  const [options, setOptions] = useState<Person[]>([])
  const search = useCallback(async (keyword: string) => {
    const isLatest = beginSearch()
    try {
      const next = await api.approverOptions(keyword)
      if (isLatest()) setOptions(next)
    } catch {
      // The HTTP layer already reported the failure. Keep the options already shown.
    }
  }, [api, beginSearch])
  const loadInitial = useCallback(() => search(''), [search])
  useLoadEffect(loadInitial)
  const known = [...value, ...options.filter((option) => !value.some((item) => item.id === option.id))]
  return (
    <Select mode="multiple" showSearch filterOption={false} placeholder="搜索具有 ODM/OEMA 审批权限的员工" value={value.map((item) => item.id)}
      onSearch={(keyword) => void search(keyword)}
      onChange={(ids: number[]) => onChange(ids.map((id) => known.find((item) => item.id === id)!).filter(Boolean))}
      options={known.map((item) => ({ value: item.id, label: `${item.realName ?? ''}（${item.employeeNo ?? ''}）` }))} />
  )
}

interface EditableNode extends Omit<FlowNode, 'sortNo' | 'approvers' | 'fallbacks'> { key: number; approvers: Person[]; fallbacks: Person[] }

let nodeKey = 0
const blankNode = (): EditableNode => ({
  key: ++nodeKey, name: '上级主管审批', approverSource: 'DIRECT_LEADER', approvalMode: 'SINGLE', selfPolicy: 'SKIP', enabled: true, approvers: [], fallbacks: [],
})
// A template has at most one superior-leader node; further nodes name their approvers.
const blankSpecifiedNode = (): EditableNode => ({
  ...blankNode(), name: '审批节点', approverSource: 'SPECIFIED_USERS', approvalMode: 'ANY',
})

function toTree(
  nodes: DepartmentNode[],
  keep: ReadonlySet<string>,
  parentActive = true,
): { key: string; value: string; title: string; disabled: boolean; children: ReturnType<typeof toTree> }[] {
  return nodes.map((node) => {
    const active = parentActive && node.status !== 'DISABLED'
    return {
      key: String(node.id),
      value: String(node.id),
      title: active ? node.name : `${node.name}（已停用）`,
      // 已停用的组织不能再被新勾选（新建模板用不到），但已保存的范围必须仍可显示和取消。
      disabled: !active && !keep.has(String(node.id)),
      children: toTree(node.children, keep, active),
    }
  })
}

function TemplateEditor({ template, onClose, onSaved }: { template: FlowTemplate | 'new'; onClose: () => void; onSaved: () => void }) {
  const { api } = useOem()
  const existing = template === 'new' ? null : template
  const [name, setName] = useState(existing?.name ?? '')
  const [isDefault, setIsDefault] = useState(existing?.isDefault ?? false)
  const [active, setActive] = useState((existing?.status ?? 'ACTIVE') === 'ACTIVE')
  const [nodes, setNodes] = useState<EditableNode[]>(existing ? existing.nodes.map((node) => ({ ...node, key: ++nodeKey })) : [blankNode()])
  const [scopes, setScopes] = useState<string[]>(existing?.scopes.map((scope) => String(scope.id)) ?? [])
  const [version, setVersion] = useState(existing?.version ?? 0)
  const [departments, setDepartments] = useState<DepartmentNode[]>([])
  const [saving, setSaving] = useState(false)
  const savingRef = useRef(false)
  const [formError, setFormError] = useState('')
  const [departmentsFailed, setDepartmentsFailed] = useState(false)
  // 打开时的内容；和现在不同就算有未保存的修改。
  const snapshot = (): string => JSON.stringify([name, isDefault, active, scopes, nodes.map(({ key: _key, ...node }) => node)])
  const [initial] = useState(snapshot)
  const closeEditor = () => confirmDiscard(snapshot() !== initial, onClose)

  const loadDepartments = useCallback(() => {
    setDepartmentsFailed(false)
    void api.departments().then(setDepartments).catch(() => setDepartmentsFailed(true))
  }, [api])
  useLoadEffect(loadDepartments)
  const tree = useMemo(() => toTree(departments, new Set(scopes)), [departments, scopes])

  const move = (index: number, offset: -1 | 1) => setNodes((list) => {
    const target = index + offset
    if (target < 0 || target >= list.length) return list
    const next = [...list]
    ;[next[index], next[target]] = [next[target], next[index]]
    return next
  })
  const patch = (key: number, value: Partial<EditableNode>) => setNodes((list) => list.map((node) => (node.key === key ? { ...node, ...value } : node)))
  const inputs = (): FlowNodeInput[] => nodes.map((node) => {
    const specified = node.approverSource === 'SPECIFIED_USERS'
    // A supervisor sending skips the superior node, so only specified-user nodes carry a self policy.
    const selfPolicy = specified ? node.selfPolicy : 'SKIP'
    return {
      name: node.name, approverSource: node.approverSource,
      approvalMode: specified ? node.approvalMode : 'SINGLE',
      selfPolicy, enabled: node.enabled,
      approverUserIds: specified ? node.approvers.map((item) => item.id) : [],
      fallbackUserIds: selfPolicy === 'DESIGNATED' ? node.fallbacks.map((item) => item.id) : [],
    }
  })

  /** 提交前先拦住名称留空；审批人、备用审批人是否齐全由服务端按业务规则校验并给出具体提示。 */
  const validate = (): string => {
    if (!name.trim()) return '请填写模板名称'
    for (const [index, node] of nodes.entries()) {
      if (!node.name.trim()) return `节点 ${index + 1} 请填写节点名称`
    }
    return ''
  }

  const save = async () => {
    if (savingRef.current) return
    const problem = validate()
    setFormError(problem)
    if (problem) return
    savingRef.current = true
    setSaving(true)
    try {
      const departmentIds = scopes.map(Number)
      if (!existing) {
        await api.createFlowTemplate({ name, isDefault, nodes: inputs(), departmentIds })
      } else {
        await api.updateFlowTemplateDefinition(existing.id, {
          name, status: active ? 'ACTIVE' : 'DISABLED', isDefault, nodes: inputs(), departmentIds, version,
        })
      }
      Message.success('审批模板已保存，仅影响之后发送的传递单')
      onSaved()
    } catch (error) {
      // 40901 只保留编辑器。40903 改用最新版本号，名称、节点和组织选择不动。
      if (existing && isVersionConflict(error)) {
        const list = await api.flowTemplates().catch(() => null)
        const fresh = list?.find((item) => item.id === existing.id)
        if (fresh) setVersion(fresh.version)
      }
    } finally {
      savingRef.current = false
      setSaving(false)
    }
  }

  return (
    <Modal title={existing ? `编辑审批模板：${existing.name}` : '新建审批模板'} visible style={{ width: 860 }}
      confirmLoading={saving} closable={!saving} maskClosable={!saving} escToExit={!saving} unmountOnExit
      cancelButtonProps={{ disabled: saving }} onCancel={() => { if (!saving) closeEditor() }} onOk={save}>
      <Space direction="vertical" style={{ width: '100%' }} size={12}>
        {formError && <div role="alert"><Alert type="error" content={formError} /></div>}
        {departmentsFailed && <Alert type="error" content="组织列表加载失败，无法选择适用组织。"
          action={<Button size="small" onClick={loadDepartments}>重试</Button>} />}
        <Space wrap>
          <Input style={{ width: 280 }} aria-label="模板名称" placeholder="模板名称" value={name} onChange={setName} onPressEnter={() => void save()} maxLength={64} />
          <Checkbox checked={isDefault} onChange={setIsDefault} disabled={existing?.isDefault}>默认模板</Checkbox>
          {existing && <Space><span>启用</span><Switch checked={active} onChange={setActive} disabled={existing.isDefault} /></Space>}
        </Space>
        <div>
          <Typography.Text bold>适用组织</Typography.Text>
          <TreeSelect
            treeData={tree}
            multiple
            allowClear
            showSearch
            filterTreeNode={(input, node) => String(node.props?.title ?? '').toLowerCase().includes(input.trim().toLowerCase())}
            value={scopes}
            onChange={setScopes}
            placeholder="不选择时仅作为默认模板使用"
            style={{ width: '100%', marginTop: 4 }}
          />
          <Typography.Text type="secondary">发送人所在组织及其上级组织依次匹配，最先匹配到的模板生效；都未匹配时使用默认模板。</Typography.Text>
        </div>
        {nodes.map((node, index) => (
          <Card key={node.key} size="small" title={`节点 ${index + 1}`} extra={
            <Space>
              <Switch checked={node.enabled} checkedText="启用" uncheckedText="跳过" aria-label={`节点 ${index + 1} 启用`}
                onChange={(enabled) => patch(node.key, { enabled })} />
              <Tooltip content="上移"><Button size="mini" type="text" icon={<IconArrowUp />} aria-label={`节点 ${index + 1} 上移`} disabled={index === 0} onClick={() => move(index, -1)} /></Tooltip>
              <Tooltip content="下移"><Button size="mini" type="text" icon={<IconArrowDown />} aria-label={`节点 ${index + 1} 下移`} disabled={index === nodes.length - 1} onClick={() => move(index, 1)} /></Tooltip>
              <Tooltip content="删除节点"><Button size="mini" type="text" status="danger" icon={<IconDelete />} aria-label={`删除节点 ${index + 1}`} disabled={nodes.length === 1} onClick={() => setNodes((list) => list.filter((item) => item.key !== node.key))} /></Tooltip>
            </Space>
          }>
            <Form layout="vertical" onSubmit={() => void save()}>
              <Space wrap align="start">
                <Form.Item label="节点名称"><Input style={{ width: 180 }} value={node.name} onChange={(name) => patch(node.key, { name })} /></Form.Item>
                <Form.Item label="审批人来源">
                  <Select style={{ width: 150 }} value={node.approverSource}
                    options={SOURCES.map((source) => ({
                      ...source,
                      disabled: source.value === 'DIRECT_LEADER' && nodes.some((item) => item.key !== node.key && item.approverSource === 'DIRECT_LEADER'),
                    }))}
                    onChange={(approverSource) => patch(node.key, { approverSource, approvalMode: approverSource === 'SPECIFIED_USERS' ? 'ANY' : 'SINGLE' })} />
                </Form.Item>
                {node.approverSource === 'SPECIFIED_USERS' && (
                  <Form.Item label="审批方式">
                    <Select style={{ width: 150 }} value={node.approvalMode} onChange={(approvalMode) => patch(node.key, { approvalMode })}
                      options={[{ value: 'ANY', label: '或签（任一人通过）' }, { value: 'ALL', label: '会签（全部通过）' }]} />
                  </Form.Item>
                )}
                {node.approverSource === 'SPECIFIED_USERS' && (
                  <Form.Item label="发送人本人是审批人时">
                    <Select style={{ width: 190 }} value={node.selfPolicy} options={SELF_POLICIES} onChange={(selfPolicy) => patch(node.key, { selfPolicy })} />
                  </Form.Item>
                )}
              </Space>
              {node.approverSource === 'SPECIFIED_USERS' && (
                <Form.Item label="指定审批人"><PeoplePicker value={node.approvers} onChange={(approvers) => patch(node.key, { approvers })} /></Form.Item>
              )}
              {node.approverSource === 'SPECIFIED_USERS' && node.selfPolicy === 'DESIGNATED' && (
                <Form.Item label="备用审批人"><PeoplePicker value={node.fallbacks} onChange={(fallbacks) => patch(node.key, { fallbacks })} /></Form.Item>
              )}
              <EnterSubmit />
            </Form>
          </Card>
        ))}
        <Button icon={<IconPlus />} disabled={nodes.length >= 10} onClick={() => setNodes((list) => [...list, list.some((item) => item.approverSource === 'DIRECT_LEADER') ? blankSpecifiedNode() : { ...blankNode(), name: '审批节点' }])}>添加节点</Button>
      </Space>
    </Modal>
  )
}

function RoutingPreviewCard() {
  const { api } = useOem()
  const beginSearch = useLatestRequest()
  const beginPreview = useLatestRequest()
  const [users, setUsers] = useState<{ id: number; employeeNo: string; realName: string; departmentName: string | null }[]>([])
  const [result, setResult] = useState<RoutingPreview | null>(null)
  const search = async (keyword: string) => {
    const isLatest = beginSearch()
    try {
      const next = await api.internalUsers(keyword)
      if (isLatest()) setUsers(next)
    } catch {
      // Keep the previous options. The HTTP layer already reported the failure.
    }
  }
  const preview = async (userId: number) => {
    const isLatest = beginPreview()
    try {
      const next = await api.previewRouting(userId)
      if (isLatest()) setResult(next)
    } catch {
      // Keep the previous preview. The HTTP layer already reported the failure.
    }
  }
  return (
    <Card title="审批路径预览" style={{ marginTop: 16 }}>
      <Select showSearch filterOption={false} style={{ width: 360, maxWidth: '100%' }} placeholder="选择一名员工，查看其发送时的审批路径"
        onSearch={(keyword) => void search(keyword)} onFocus={() => void search('')}
        onChange={(userId: number) => void preview(userId)}
        options={users.map((user) => ({ value: user.id, label: `${user.realName}（${user.employeeNo}）${user.departmentName ? ' · ' + user.departmentName : ''}` }))} />
      {result && (result.ok ? (
        <div style={{ marginTop: 12 }}>
          <Typography.Paragraph>
            使用模板：<b>{result.template?.name}</b>{result.matchedScope ? `（匹配组织：${result.matchedScope.name}）` : '（默认模板）'}
            {!result.requiresApproval && <Tag color="purple" style={{ marginLeft: 8 }}>无需人工审批</Tag>}
          </Typography.Paragraph>
          {result.nodes?.map((node) => (
            <div key={node.sortNo}>
              {node.sortNo}. {node.name}：{node.skipped ? '免审' : node.approvers.map((item) => item?.realName).join('、')}
              {node.usedFallback && <Tag size="small" color="orange" style={{ marginLeft: 4 }}>备用审批人</Tag>}
            </div>
          ))}
        </div>
      ) : <Alert type="warning" style={{ marginTop: 12 }} content={`该员工当前无法发送：${result.reason}`} />)}
    </Card>
  )
}

export default function FlowTemplatesPage() {
  const { api } = useOem()
  const switcher = useHubSwitcher()
  const [templates, setTemplates] = useState<FlowTemplate[]>([])
  const [editing, setEditing] = useState<FlowTemplate | 'new' | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const load = useCallback(async () => {
    setLoading(true)
    setError('')
    try {
      setTemplates(await api.flowTemplates())
    } catch (cause) {
      setError(oemRequestError(cause, '审批模板加载失败，请重试'))
    } finally {
      setLoading(false)
    }
  }, [api])
  useLoadEffect(load)

  return (
    <div>
      <Card className="page-card page-card--table" title={<h1 className="visually-hidden">审批模板</h1>}>
        <div className="page-toolbar responsive-toolbar">
          <Space wrap>{switcher}</Space>
          <Button type="primary" icon={<IconPlus />} onClick={() => setEditing('new')}>新建模板</Button>
        </div>
        <div className="oem-settings-scroll">
        {error && (
          <Alert type="error" style={{ marginBottom: 12 }} content={error}
            action={<Button size="small" loading={loading} onClick={() => void load()}>重试</Button>} />
        )}
        <Spin loading={loading} style={{ display: 'block' }}>
        {!loading && !error && templates.length === 0 && <Empty description="暂无审批模板" />}
        <Space direction="vertical" style={{ width: '100%' }}>
          {templates.map((template) => (
            <Card
              key={template.id}
              size="small"
              hoverable
              style={{ cursor: 'pointer' }}
              onClick={() => setEditing(template)}
              title={
                <Space wrap>{template.name}{template.isDefault && <Tag color="arcoblue">默认</Tag>}
                  <StatusTag status={template.status} /></Space>
              }
              extra={
                <Button size="mini" type="text" aria-label={`编辑模板 ${template.name}`} onClick={(event) => { event.stopPropagation(); setEditing(template) }}>编辑</Button>
              }
            >
              <div className="oem-flow-nodes">
                <span>节点：</span>
                {template.nodes.map((node, index) => (
                  <Fragment key={node.sortNo}>
                    {index > 0 && <span className="oem-flow-arrow">→</span>}
                    {node.enabled
                      ? <Tag color="arcoblue">{node.name}</Tag>
                      : <Tag className="oem-flow-node--skipped">{node.name} · 跳过</Tag>}
                  </Fragment>
                ))}
              </div>
              <div>适用组织：{template.scopes.length ? template.scopes.map((scope) => scope.name).join('、') : '-'}</div>
              {template.nodes.some((node) => [...node.approvers, ...node.fallbacks].some((person) => !person.eligible)) && (
                <Alert type="warning" style={{ marginTop: 8 }} content="有审批人已停用或失去 ODM/OEMA 审批权限，相关发送会失败，请调整。" />
              )}
            </Card>
          ))}
        </Space>
        </Spin>
        <RoutingPreviewCard />
        </div>
      </Card>
      {editing && <TemplateEditor template={editing} onClose={() => setEditing(null)} onSaved={() => { setEditing(null); void load() }} />}
    </div>
  )
}
