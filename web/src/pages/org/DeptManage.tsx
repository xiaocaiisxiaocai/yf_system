import { useCallback, useEffect, useRef, useState } from 'react'
import { Button, Card, Dropdown, Form, Input, InputNumber, Menu, Message, Modal, Spin, Tag, Tree, Typography } from '@arco-design/web-react'
import { IconDown, IconPlus, IconRight, IconSearch } from '@arco-design/web-react/icon'
import http from '../../api/client'
import { isReportedByInterceptor } from '../../api/requestError'
import { isVersionConflict } from '../../api/versionConflict'
import { useAuth } from '../../store/auth'
import './DeptManage.css'
import type { ApiResponses } from '../../api/types'
import LoadError from '../../components/LoadError'
import EnterSubmit from '../../components/EnterSubmit'
import StatusTag from '../../components/StatusTag'
import { textLengthRule } from '../../utils/textRules'

type OrgKind = 'DIVISION' | 'DEPARTMENT' | 'SECTION'

const ORG_KIND: Record<OrgKind, { label: string; childKind: OrgKind | null; childLabel: string | null; color: string }> = {
  DIVISION: { label: '事业部', childKind: 'DEPARTMENT', childLabel: '部门', color: 'arcoblue' },
  DEPARTMENT: { label: '部门', childKind: 'SECTION', childLabel: '课别', color: 'green' },
  SECTION: { label: '课别', childKind: null, childLabel: null, color: 'cyan' },
}

interface DeptNode {
  id: number
  name: string
  kind?: OrgKind
  parentId?: number | null
  sortNo: number
  status: 'ACTIVE' | 'DISABLED'
  organizationVersion?: string
  leader?: DepartmentLeader | null
  children?: DeptNode[]
}

interface DepartmentLeader {
  id: number
  employeeNo: string
  realName: string
  active: boolean
}

interface DepartmentLeaderOption {
  id: number
  employeeNo: string
  realName: string
  departmentName: string | null
}

interface DepartmentLeaderUpdate {
  id: number
  name: string
  kind: OrgKind
  organizationVersion?: string
  leader: DepartmentLeader | null
}

interface DeptTreeData { key: string; title: React.ReactNode; children?: DeptTreeData[] }

function nodeKind(node: DeptNode): OrgKind {
  return node.kind && ORG_KIND[node.kind] ? node.kind : 'DIVISION'
}

function allKeys(nodes: DeptNode[]): string[] {
  return nodes.flatMap((n) => [String(n.id), ...(n.children ? allKeys(n.children) : [])])
}

function filterTree(nodes: DeptNode[], keyword: string, onlyMissingLeader = false): DeptNode[] {
  const query = keyword.trim().toLocaleLowerCase()
  if (!query && !onlyMissingLeader) return nodes
  return nodes.flatMap((node) => {
    const children = filterTree(node.children || [], keyword, onlyMissingLeader)
    const matchesQuery = !query || node.name.toLocaleLowerCase().includes(query)
    if (onlyMissingLeader) {
      const isMissingLeader = node.status === 'ACTIVE' && !node.leader
      if ((matchesQuery && isMissingLeader) || children.length > 0) return [{ ...node, children }]
      return []
    }
    if (matchesQuery) return [node]
    return children.length ? [{ ...node, children }] : []
  })
}

function treeStats(nodes: DeptNode[]) {
  return nodes.reduce((acc, node) => {
    const kind = nodeKind(node)
    if (kind === 'DIVISION') acc.division += 1
    else if (kind === 'DEPARTMENT') acc.department += 1
    else acc.section += 1
    if (node.status === 'ACTIVE' && !node.leader) acc.missingLeader += 1
    const child = treeStats(node.children || [])
    acc.division += child.division
    acc.department += child.department
    acc.section += child.section
    acc.missingLeader += child.missingLeader
    return acc
  }, { division: 0, department: 0, section: 0, missingLeader: 0 })
}

function findPath(nodes: DeptNode[], id: number, parents: DeptNode[] = []): DeptNode[] {
  for (const node of nodes) {
    const next = [...parents, node]
    if (node.id === id) return next
    const child = node.children && findPath(node.children, id, next)
    if (child && child.length) return child
  }
  return []
}

/** Leader-based approval and routing need a leader, so managers see which active nodes still have none. */
function toTreeData(nodes: DeptNode[], flagMissingLeader: boolean): DeptTreeData[] {
  return nodes.map((n) => {
    const kind = nodeKind(n)
    return {
      key: String(n.id),
      title: (
        <span className="org-view-tree-node">
          <span className="org-view-tree-name" title={n.name}>{n.name}</span>
          <span className="org-view-tree-kind">{ORG_KIND[kind].label}</span>
          {n.status === 'DISABLED' && <StatusTag status="DISABLED" size="small" />}
          {flagMissingLeader && n.status === 'ACTIVE' && !n.leader && <Tag bordered className="org-view-missing-leader" size="small">待设主管</Tag>}
        </span>
      ),
      children: n.children && n.children.length ? toTreeData(n.children, flagMissingLeader) : undefined,
    }
  })
}

function findNode(nodes: DeptNode[], id: number): DeptNode | null {
  for (const node of nodes) {
    if (node.id === id) return node
    const child = node.children && findNode(node.children, id)
    if (child) return child
  }
  return null
}

function LeaderImpact({ target, next }: { target: DeptNode; next?: string }) {
  const collect = (node: DeptNode): string[] => node.status === 'ACTIVE' ? [node.name, ...(node.children ?? []).flatMap(collect)] : []
  const names = collect(target)
  return <div className="dialog-note" role="status">
    <div>主管　{target.leader?.realName ?? '未设置'} → {next ?? '未设置'}</div>
    <div>项目与传递单按主管默认范围时，原主管回到「仅本人相关」，新主管增加所辖组织。个人或角色另有指定时按实际范围计算。已发起的审批不会自动改派。</div>
    <details><summary>涉及 {names.length} 个启用组织</summary>{names.join('、')}</details>
  </div>
}

function updateLeader(nodes: DeptNode[], id: number, leader: DepartmentLeader | null, organizationVersion?: string): DeptNode[] {
  return nodes.map((node) => node.id === id
    ? { ...node, leader, organizationVersion }
    : { ...node, organizationVersion, children: node.children ? updateLeader(node.children, id, leader, organizationVersion) : node.children })
}

export default function DeptManage() {
  const canManage = useAuth((s) => s.hasPerm('dept:manage'))
  const canDelete = useAuth((s) => s.hasPerm('dept:delete'))
  const [tree, setTree] = useState<DeptNode[]>([])
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState(false)
  const [reloadKey, setReloadKey] = useState(0)
  const [selected, setSelected] = useState<DeptNode | null>(null)
  const [moreFor, setMoreFor] = useState<number | null>(null)
  const [keyword, setKeyword] = useState('')
  const [onlyMissingLeader, setOnlyMissingLeader] = useState(false)
  const [expandedKeys, setExpandedKeys] = useState<string[] | null>(null)
  const [editOpen, setEditOpen] = useState(false)
  const [saving, setSaving] = useState(false)
  const saveInFlight = useRef(false)
  const [editing, setEditing] = useState<DeptNode | null>(null)
  const [parentForNew, setParentForNew] = useState<DeptNode | null>(null)
  const [form] = Form.useForm()
  const [leaderOpen, setLeaderOpen] = useState(false)
  const [leaderTarget, setLeaderTarget] = useState<DeptNode | null>(null)
  const [leaderKeyword, setLeaderKeyword] = useState('')
  const [leaderOptions, setLeaderOptions] = useState<DepartmentLeaderOption[]>([])
  const [leaderOptionsLoading, setLeaderOptionsLoading] = useState(false)
  const [leaderOptionsError, setLeaderOptionsError] = useState(false)
  const [leaderDraft, setLeaderDraft] = useState<DepartmentLeaderOption | null>(null)
  const [leaderSaving, setLeaderSaving] = useState(false)
  const leaderModalSession = useRef(0)
  const leaderRequestSequence = useRef(0)
  const leaderModalOpen = useRef(false)
  const leaderSaveInFlight = useRef(false)
  const leaderSearchTimer = useRef<number | undefined>(undefined)
  const leaderTargetId = useRef<number | null>(null)
  const canManageLeader = useAuth((s) => s.hasPerm('dept:leader_manage'))
  const pendingConfirmation = useRef<ReturnType<typeof Modal.confirm> | null>(null)
  useEffect(() => () => {
    pendingConfirmation.current?.close()
    pendingConfirmation.current = null
  }, [canManage, canDelete, canManageLeader, selected?.id])
  if (!canManage && editOpen) setEditOpen(false)
  if (!canManage && moreFor !== null) setMoreFor(null)
  const clearLeaderSearchTimer = useCallback(() => {
    if (leaderSearchTimer.current === undefined) return
    window.clearTimeout(leaderSearchTimer.current)
    leaderSearchTimer.current = undefined
  }, [])

  const fetchTree = useCallback(async () => {
    const r = await http.get<ApiResponses['GET /departments']>('/departments')
    return r.data as DeptNode[]
  }, [])

  const applyTree = useCallback((next: DeptNode[]) => {
    setTree(next)
    setSelected((current) => current ? findNode(next, current.id) : null)
  }, [])

  const load = useCallback(() => {
    setLoading(true)
    setLoadError(false)
    setReloadKey((value) => value + 1)
  }, [])

  useEffect(() => {
    let active = true
    fetchTree().then((next) => {
      if (active) {
        applyTree(next)
        setLoadError(false)
      }
    }).catch(() => {
      if (active) setLoadError(true)
    }).finally(() => {
      if (active) setLoading(false)
    })
    return () => {
      active = false
    }
  }, [applyTree, fetchTree, reloadKey])

  useEffect(() => () => {
    leaderModalOpen.current = false
    leaderRequestSequence.current += 1
    clearLeaderSearchTimer()
  }, [clearLeaderSearchTimer])

  useEffect(() => {
    if (canManageLeader) return
    leaderModalOpen.current = false
    leaderRequestSequence.current += 1
    clearLeaderSearchTimer()
  }, [canManageLeader, clearLeaderSearchTimer])

  const fetchLeaderOptions = useCallback(async (search: string, session: number) => {
    const request = ++leaderRequestSequence.current
    setLeaderOptionsLoading(true)
    setLeaderOptionsError(false)
    try {
      const term = search.trim()
      const response = await http.get<DepartmentLeaderOption[]>('/admin/department-leader-options', {
        params: { ...(term ? { keyword: term } : {}), ...(leaderTargetId.current ? { departmentId: leaderTargetId.current } : {}) },
      })
      if (leaderModalOpen.current && session === leaderModalSession.current && request === leaderRequestSequence.current) {
        setLeaderOptions(response.data)
      }
    } catch {
      if (leaderModalOpen.current && session === leaderModalSession.current && request === leaderRequestSequence.current) {
        setLeaderOptionsError(true)
      }
    } finally {
      if (leaderModalOpen.current && session === leaderModalSession.current && request === leaderRequestSequence.current) {
        setLeaderOptionsLoading(false)
      }
    }
  }, [])

  const scheduleLeaderSearch = useCallback((value: string) => {
    clearLeaderSearchTimer()
    const session = leaderModalSession.current
    leaderSearchTimer.current = window.setTimeout(() => {
      leaderSearchTimer.current = undefined
      void fetchLeaderOptions(value, session)
    }, 300)
  }, [clearLeaderSearchTimer, fetchLeaderOptions])

  const openLeaderDialog = (target: DeptNode) => {
    const session = leaderModalSession.current + 1
    leaderModalSession.current = session
    leaderModalOpen.current = true
    leaderTargetId.current = target.id
    setLeaderTarget(target)
    setLeaderDraft(target.leader ? {
      id: target.leader.id,
      employeeNo: target.leader.employeeNo,
      realName: target.leader.realName,
      departmentName: null,
    } : null)
    setLeaderKeyword('')
    setLeaderOptions([])
    setLeaderOptionsError(false)
    setLeaderOpen(true)
    clearLeaderSearchTimer()
    void fetchLeaderOptions('', session)
  }

  const closeLeaderDialog = () => {
    leaderModalOpen.current = false
    leaderRequestSequence.current += 1
    clearLeaderSearchTimer()
    setLeaderOpen(false)
    setLeaderTarget(null)
    setLeaderKeyword('')
    setLeaderOptions([])
    setLeaderOptionsError(false)
  }

  const saveLeader = async (target: DeptNode, leaderUserId: number | null) => {
    if (leaderSaveInFlight.current) return false
    leaderSaveInFlight.current = true
    setLeaderSaving(true)
    try {
      const response = await http.put<DepartmentLeaderUpdate>(`/admin/departments/${target.id}/leader`, { leaderUserId,
        ...(target.organizationVersion ? { expectedOrganizationVersion: target.organizationVersion } : {}),
      })
      const nextLeader = response.data.leader
      setTree((current) => updateLeader(current, target.id, nextLeader, response.data.organizationVersion))
      setSelected((current) => current ? updateLeader([current], target.id, nextLeader, response.data.organizationVersion)[0] : current)
      Message.success(nextLeader ? '组织主管已更新' : '组织主管已清空')
      return true
    } catch (error) {
      if (isVersionConflict(error)) { closeLeaderDialog(); load() }
      if (!isReportedByInterceptor(error)) Message.error('主管配置保存失败，请重试')
      return false
    } finally {
      leaderSaveInFlight.current = false
      setLeaderSaving(false)
    }
  }

  const submitLeader = async () => {
    if (!leaderTarget || !leaderDraft || leaderDraft.id === leaderTarget.leader?.id) return
    if (await saveLeader(leaderTarget, leaderDraft.id)) closeLeaderDialog()
  }

  const creatingKind: OrgKind = parentForNew
    ? (ORG_KIND[nodeKind(parentForNew)].childKind || 'SECTION')
    : 'DIVISION'
  const modalKind: OrgKind = editing ? nodeKind(editing) : creatingKind
  const modalKindMeta = ORG_KIND[modalKind]

  const openCreate = (parent: DeptNode | null) => {
    if (parent && !ORG_KIND[nodeKind(parent)].childKind) return
    setEditing(null)
    setParentForNew(parent)
    form.resetFields()
    const siblings = parent ? (parent.children || []) : tree
    const sortNo = siblings.reduce((max, node) => Math.max(max, node.sortNo), 0) + 1
    form.setFieldsValue({ name: '', sortNo })
    setEditOpen(true)
  }

  const submit = async () => {
    if (!canManage || saveInFlight.current) return
    saveInFlight.current = true
    try {
      const v = await form.validate().catch(() => null)
      if (!v) return
      setSaving(true)
      const trimmedName = v.name.trim()
      if (editing) {
        await http.put<ApiResponses['PUT /admin/departments/{id}']>(`/admin/departments/${editing.id}`, { name: trimmedName, parentId: editing.parentId ?? null, sortNo: v.sortNo ?? 0 })
        Message.success(`${ORG_KIND[nodeKind(editing)].label}已更新`)
      } else {
        await http.post<ApiResponses['POST /admin/departments']>('/admin/departments', { name: trimmedName, parentId: parentForNew?.id ?? null, sortNo: v.sortNo ?? 0 })
        Message.success(`${ORG_KIND[creatingKind].label}已创建`)
      }
      setEditOpen(false)
      form.resetFields()
      load()
    } catch (error) {
      if (isVersionConflict(error)) load()
      else throw error
    } finally {
      saveInFlight.current = false
      setSaving(false)
    }
  }

  const toggle = async (d: DeptNode) => {
    const disabling = d.status === 'ACTIVE'
    await http.put<ApiResponses['PUT /admin/departments/{id}/status']>(`/admin/departments/${d.id}/status`, { status: disabling ? 'DISABLED' : 'ACTIVE' })
    Message.success(`${ORG_KIND[nodeKind(d)].label}已${disabling ? '停用' : '启用'}`)
    load()
  }

  const remove = async (d: DeptNode) => {
    await http.delete<ApiResponses['DELETE /admin/departments/{id}']>(`/admin/departments/${d.id}`)
    Message.success(`${ORG_KIND[nodeKind(d)].label}已删除`)
    setSelected((current) => current?.id === d.id ? null : current)
    load()
  }

  const stats = treeStats(tree)
  const selectedKind = selected ? nodeKind(selected) : null
  const selectedMeta = selectedKind ? ORG_KIND[selectedKind] : null
  const selectedPath = selected ? findPath(tree, selected.id).map((node) => node.name).join(' > ') : ''
  const selectedParent = selected ? findPath(tree, selected.id).slice(-2, -1)[0] : undefined
  const selectedChildrenCount = selected?.children?.length || 0
  const filterMissingLeader = canManageLeader && onlyMissingLeader
  const visibleTree = filterTree(tree, keyword, filterMissingLeader)
  const childNodes = selected ? selected.children || [] : tree
  const navigateTo = (node: DeptNode | null) => {
    setSelected(node)
    setKeyword('')
    setExpandedKeys((current) => [...new Set([...(current || allKeys(tree)), ...(node ? findPath(tree, node.id).map((item) => String(item.id)) : [])])])
  }

  return (
    <Card className="page-card org-view-page">
      <div className="org-view-page-header page-heading">
        <div className="org-view-page-title">
          <h1 className="visually-hidden">组织架构</h1>
          <div className="org-view-summary" aria-label="组织统计">
            <span><b>{stats.division}</b> 个事业部</span>
            <span><b>{stats.department}</b> 个部门</span>
            <span><b>{stats.section}</b> 个课别</span>
            {canManageLeader && stats.missingLeader > 0 && <span><b>{stats.missingLeader}</b> 个待设主管</span>}
          </div>
        </div>
        {canManage && (
          <Button
            type="primary"
            icon={<IconPlus />}
            onClick={() => openCreate(null)}
          >
            新增事业部
          </Button>
        )}
      </div>

      <div className="org-view-workspace">
        <section className="org-view-tree-panel">
          <div className="org-view-panel-head">
            <div className="org-view-tree-heading">
              <Typography.Text bold>组织目录</Typography.Text>
              <div className="org-view-tree-tools">
                {canManageLeader && (
                  <Button
                    type={onlyMissingLeader ? 'primary' : 'text'}
                    size="mini"
                    aria-pressed={onlyMissingLeader}
                    onClick={() => {
                      const next = !onlyMissingLeader
                      setOnlyMissingLeader(next)
                      setExpandedKeys(allKeys(filterTree(tree, keyword, next)))
                    }}
                  >
                    仅看待设主管
                  </Button>
                )}
                <Button type="text" size="mini" onClick={() => setExpandedKeys(allKeys(visibleTree))}>展开</Button>
                <Button type="text" size="mini" onClick={() => setExpandedKeys([])}>收起</Button>
              </div>
            </div>
            <Input allowClear prefix={<IconSearch />} placeholder="搜索组织名称" value={keyword} onChange={(value) => {
              setKeyword(value)
              setExpandedKeys(allKeys(filterTree(tree, value, filterMissingLeader)))
            }} />
          </div>
          <div className="org-view-tree-scroll">
            {loadError ? (
              <LoadError onRetry={load} />
            ) : (
              <Spin loading={loading} style={{ width: '100%' }}>
                {visibleTree.length ? <Tree
                  blockNode
                  showLine
                  treeData={toTreeData(visibleTree, canManageLeader)}
                  expandedKeys={expandedKeys ?? allKeys(visibleTree)}
                  onExpand={(keys) => setExpandedKeys(keys.map(String))}
                  selectedKeys={selected ? [String(selected.id)] : []}
                  onSelect={(keys) => {
                    const id = Number(keys[0])
                    setSelected(id ? findNode(tree, id) : null)
                  }}
                /> : !loading && <div className="org-view-tree-empty">{keyword.trim() || filterMissingLeader ? '未找到匹配的组织' : '暂无组织'}</div>}
              </Spin>
            )}
          </div>
        </section>

        <section className="org-view-detail-panel">
          <nav className="org-view-breadcrumb" aria-label="层级路径">
            <button type="button" onClick={() => navigateTo(null)}>全部组织</button>
            {selected && findPath(tree, selected.id).map((node) => <span key={node.id}>
              <IconRight />
              <button type="button" title={node.name} aria-current={node.id === selected.id ? 'location' : undefined} onClick={() => navigateTo(node)}>{node.name}</button>
            </span>)}
          </nav>
          {selected && selectedMeta ? (
            <>
              <div className="org-view-detail-head">
                <div className="org-view-identity">
                  <div className="org-view-identity-text">
                    <span className="org-view-detail-kind">{selectedMeta.label}</span>
                    <h2 className="org-view-name">{selected.name}</h2>
                    <div className="org-view-detail-meta"><StatusTag status={selected.status} /><span>排序号 {selected.sortNo}</span></div>
                  </div>
                </div>
                {canManage && (
                  <div className="org-view-actions">
                    {selectedMeta.childLabel && (
                      <Button type="primary" onClick={() => openCreate(selected)}>{`新增${selectedMeta.childLabel}`}</Button>
                    )}
                    <Button
                      onClick={() => {
                        setEditing(selected)
                        form.resetFields()
                        form.setFieldsValue({ name: selected.name, sortNo: selected.sortNo })
                        setEditOpen(true)
                      }}
                    >
                      {`编辑${selectedMeta.label}`}
                    </Button>
                    <Dropdown
                      key={selected.id}
                      trigger="click"
                      position="br"
                      triggerProps={{ escToClose: true }}
                      popupVisible={moreFor === selected.id}
                      onVisibleChange={(visible) => setMoreFor(visible ? selected.id : null)}
                      droplist={<Menu onClickMenuItem={(action) => {
                        setMoreFor(null)
                        const target = selected
                        const label = selectedMeta.label
                        if (action === 'delete' && canDelete) {
                          pendingConfirmation.current = Modal.confirm({
                            title: `删除${label}`,
                            content: `删除后不可恢复；有下级或关联用户时无法删除。确认删除该${label}？`,
                            okText: '确认删除', cancelText: '取消', okButtonProps: { status: 'danger' },
                            onOk: () => remove(target),
                          })
                        } else if (action === 'status') {
                          const verb = target.status === 'ACTIVE' ? '停用' : '启用'
                          pendingConfirmation.current = Modal.confirm({
                            title: `${verb}${label}`,
                            content: `确认${verb}“${target.name}”？`,
                            okText: `确认${verb}`, cancelText: '取消',
                            okButtonProps: target.status === 'ACTIVE' ? { status: 'danger' } : undefined,
                            onOk: () => toggle(target),
                          })
                        }
                      }}>
                        <Menu.Item key="status">{selected.status === 'ACTIVE' ? `停用${selectedMeta.label}` : `启用${selectedMeta.label}`}</Menu.Item>
                        {canDelete && <Menu.Item key="delete">{`删除${selectedMeta.label}`}</Menu.Item>}
                      </Menu>}
                    >
                      <Button className="org-view-more-trigger" aria-haspopup="menu" aria-expanded={moreFor === selected.id}>
                        <span>更多</span><IconDown />
                      </Button>
                    </Dropdown>
                  </div>
                )}
              </div>
              <section className="org-view-leader" aria-label={`${selected.name}主管配置`}>
                <div className="org-view-leader-copy">
                  <h3>组织主管</h3>
                  {selected.leader ? (
                    <div className="org-view-leader-person">
                      <strong>{selected.leader.realName}</strong>
                      <span>账号 {selected.leader.employeeNo}</span>
                      {!selected.leader.active && <Tag color="red" size="small">账号已停用</Tag>}
                    </div>
                  ) : <Typography.Text type="secondary">暂未配置主管</Typography.Text>}
                </div>
                {canManageLeader && (
                  <div className="org-view-leader-actions">
                    <Button onClick={() => openLeaderDialog(selected)}>{selected.leader ? '更换主管' : '设置主管'}</Button>
                    {selected.leader && <Button
                      status="danger"
                      disabled={leaderSaving}
                      onClick={() => {
                        const target = selected
                        pendingConfirmation.current = Modal.confirm({
                          title: '清空组织主管',
                          content: <><p>确认清空“{target.name}”的组织主管？</p><LeaderImpact target={target} /></>,
                          okText: '确认清空',
                          cancelText: '取消',
                          okButtonProps: { status: 'danger' },
                          onOk: () => saveLeader(target, null),
                        })
                      }}
                    >清空主管</Button>}
                  </div>
                )}
              </section>
              {!selectedMeta.childLabel && <div className="org-view-leaf-info">
                <h3>基本信息</h3>
                <dl><div><dt>所属部门</dt><dd>{selectedParent?.name || '-'}</dd></div><div><dt>层级路径</dt><dd>{selectedPath}</dd></div></dl>
              </div>}
            </>
          ) : (
            <div className="org-view-overview-head">
              <div><h2 className="org-view-name">全部组织</h2><Typography.Text type="secondary">事业部 · 部门 · 课别</Typography.Text></div>
            </div>
          )}
          {(!selected || selectedMeta?.childLabel) && <div className="org-view-children">
            <div className="org-view-children-heading"><h3>{selected ? `直属${selectedMeta?.childLabel}` : '事业部'}</h3><span>{selected ? selectedChildrenCount : tree.length} 个</span></div>
            {loading ? <div className="org-view-loading"><Spin /></div> : loadError ? <div className="org-view-tree-empty">组织加载失败<Button type="text" onClick={load}>重试</Button></div> : childNodes.length ? <div className="org-view-child-list">
              {childNodes.map((node) => <button type="button" className="org-view-child" key={node.id} onClick={() => navigateTo(node)}>
                <span className="org-view-child-main"><strong>{node.name}</strong><small>{ORG_KIND[nodeKind(node)].label}{ORG_KIND[nodeKind(node)].childLabel ? ` · ${node.children?.length || 0} 个${ORG_KIND[nodeKind(node)].childLabel}` : ''}</small>{node.leader && <small className="org-view-child-leader">主管：{node.leader.realName}（{node.leader.employeeNo}）</small>}</span>
                <StatusTag status={node.status} size="small" /><IconRight />
              </button>)}
            </div> : <div className="org-view-tree-empty">{selected ? `暂无直属${selectedMeta?.childLabel}` : '暂无事业部'}</div>}
          </div>}
        </section>
      </div>

      <Modal
        className="form-dialog"
        title={editing ? `编辑${modalKindMeta.label}` : `新增${modalKindMeta.label}`}
        visible={canManage && editOpen}
        unmountOnExit
        confirmLoading={saving}
        closable={!saving}
        maskClosable={!saving}
        escToExit={!saving}
        cancelButtonProps={{ disabled: saving }}
        okText={editing ? `保存${modalKindMeta.label}` : `创建${modalKindMeta.label}`}
        onOk={submit}
        onCancel={() => {
          if (!saving) {
            setEditOpen(false)
            form.resetFields()
          }
        }}
      >
        <Form onSubmit={() => void submit()} form={form} layout="vertical">
          <div className="form-grid">
            <Form.Item label={`${modalKindMeta.label}名称`} field="name" rules={[{ required: true, message: `请输入${modalKindMeta.label}名称` }, textLengthRule(`${modalKindMeta.label}名称`, 64)]}>
              <Input autoFocus maxLength={64} placeholder={`请输入${modalKindMeta.label}名称`} />
            </Form.Item>
            <Form.Item label="排序号" field="sortNo">
              <InputNumber min={0} precision={0} placeholder="数字越小越靠前" style={{ width: '100%' }} />
            </Form.Item>
          </div>
          {!editing && (
            <div className="dialog-note">
              {parentForNew ? `将在“${parentForNew.name}”下创建${modalKindMeta.label}。` : '事业部将创建在组织架构顶层。'}
            </div>
          )}
        <EnterSubmit /></Form>
      </Modal>

      <Modal
        className="form-dialog org-view-leader-dialog"
        title={leaderTarget ? `设置主管 · ${leaderTarget.name}` : '设置主管'}
        visible={leaderOpen && canManageLeader}
        unmountOnExit
        afterClose={() => {
          if (!canManageLeader) closeLeaderDialog()
        }}
        confirmLoading={leaderSaving}
        closable={!leaderSaving}
        maskClosable={!leaderSaving}
        escToExit={!leaderSaving}
        cancelButtonProps={{ disabled: leaderSaving }}
        okButtonProps={{ disabled: !leaderDraft || leaderDraft.id === leaderTarget?.leader?.id || leaderOptionsLoading }}
        okText="保存主管"
        onOk={submitLeader}
        onCancel={() => {
          if (!leaderSaving) closeLeaderDialog()
        }}
      >
        <div className="org-view-leader-search">
          <Input
            allowClear
            prefix={<IconSearch />}
            aria-label="搜索主管候选"
            placeholder="搜索姓名或账号"
            value={leaderKeyword}
            onChange={(value) => {
              setLeaderKeyword(value)
              scheduleLeaderSearch(value)
            }}
          />
          <div className="org-view-leader-selection" aria-live="polite">
            <span>当前选择</span>
            {leaderDraft
              ? <strong>{leaderDraft.realName}<small>{leaderDraft.employeeNo}</small></strong>
              : <Typography.Text type="secondary">请选择主管</Typography.Text>}
          </div>
          {leaderTarget && leaderDraft && <LeaderImpact target={leaderTarget} next={leaderDraft.realName} />}
        </div>
        <div className="org-view-leader-options" role="radiogroup" aria-label="主管候选">
          {leaderOptionsLoading ? <div className="org-view-leader-option-state"><Spin /> 正在查询候选人</div>
            : leaderOptionsError ? <div className="org-view-leader-option-state">
              <Typography.Text type="error">候选人加载失败</Typography.Text>
              <Button size="small" onClick={() => void fetchLeaderOptions(leaderKeyword, leaderModalSession.current)}>重试</Button>
            </div>
              : leaderOptions.length ? leaderOptions.map((option, index) => <button
                type="button"
                role="radio"
                aria-checked={leaderDraft?.id === option.id}
                // 单选组只有一个 Tab 停靠点：已选项，未选时为第一项；组内用方向键切换。
                tabIndex={(leaderOptions.some((item) => item.id === leaderDraft?.id) ? leaderDraft?.id === option.id : index === 0) ? 0 : -1}
                className={`org-view-leader-option${leaderDraft?.id === option.id ? ' is-selected' : ''}`}
                key={option.id}
                onClick={() => setLeaderDraft(option)}
                onKeyDown={(event) => {
                  const step = event.key === 'ArrowDown' || event.key === 'ArrowRight' ? 1
                    : event.key === 'ArrowUp' || event.key === 'ArrowLeft' ? -1 : 0
                  if (!step) return
                  event.preventDefault()
                  const nextIndex = (index + step + leaderOptions.length) % leaderOptions.length
                  setLeaderDraft(leaderOptions[nextIndex])
                  const buttons = event.currentTarget.parentElement?.querySelectorAll<HTMLButtonElement>('[role="radio"]')
                  buttons?.[nextIndex]?.focus()
                }}
              >
                <span><strong>{option.realName}</strong><small>{option.employeeNo}</small></span>
                <small>{option.departmentName || '未归属组织'}</small>
              </button>)
                : <div className="org-view-leader-option-state">未找到匹配的启用内部账号</div>}
        </div>
      </Modal>
    </Card>
  )
}
