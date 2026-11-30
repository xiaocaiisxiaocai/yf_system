import { useState } from 'react'
import { Button, Checkbox, Input, Message, Modal, Select, Space, Tag } from '@arco-design/web-react'
import { IconPlus } from '@arco-design/web-react/icon'
import http from '../../../api/client'
import { reportRequestError } from '../../../api/requestError'
import type { ApiResponses } from '../../../api/types'
import DangerPopconfirm from '../../../components/DangerPopconfirm'
import ToolbarMenuButton from '../../../components/ToolbarMenuButton'
import { HandoverDialog, PersonEditDialog, RefsDialog } from './PersonDialogs'
import {
  busyModalProps,
  type ContactColumn, type ContactPerson, type ContactRow, type ContactVendor, type OnChanged, type PersonRef, type RunAction,
} from './shared'

type Props = {
  column: ContactColumn
  rowIds: number[]
  rowById: Map<number, ContactRow>
  allPeople: ContactPerson[]
  groups: string[]
  vendors: ContactVendor[]
  saving: boolean
  runAction: RunAction
  onClose: () => void
  onChanged: OnChanged
}

type PersonEntry = { personId: number; prefixLabel: string }

/** 编辑一个单元格（或一个合并块）：文本直接改，人员列可选人、新建、停用、交接。 */
export default function CellEditDialog({ column, rowIds, rowById, allPeople, groups, vendors, saving, runAction, onClose, onChanged }: Props) {
  const [draft, setDraft] = useState(() => {
    const first = rowById.get(rowIds[0])
    return {
      applyToAll: true,
      textValue: first?.values[column.colKey] ?? '',
      peopleList: (first?.people[column.colKey] ?? []).map((p): PersonEntry => ({ personId: p.personId, prefixLabel: p.prefixLabel ?? '' })),
      pickedPersonId: undefined as number | undefined,
    }
  })
  const [personEdit, setPersonEdit] = useState<{ person: ContactPerson | null } | null>(null)
  const [refsView, setRefsView] = useState<{ person: ContactPerson; refs: PersonRef[] } | null>(null)
  const [handover, setHandover] = useState<{ source: ContactPerson; refs: PersonRef[] } | null>(null)
  const personById = new Map(allPeople.map((p) => [p.id, p]))

  const fetchRefs = async (personId: number) => (await http.get<ApiResponses['GET /outsource/contacts/people/{id}/references']>(
    `/outsource/contacts/people/${personId}/references`,
  )).data

  const save = () => runAction(async () => {
    const targetIds = draft.applyToAll ? rowIds : [rowIds[0]]
    await http.put<ApiResponses['PUT /outsource/contacts/cells']>('/outsource/contacts/cells', {
      columnId: column.id,
      rows: targetIds.map((id) => ({ rowId: id, expectedVersion: rowById.get(id)?.version ?? 1 })),
      textValue: column.dataType === 'PERSON' ? null : draft.textValue,
      people: column.dataType === 'PERSON'
        ? draft.peopleList.map((p) => ({ personId: p.personId, prefixLabel: p.prefixLabel.trim() || null }))
        : null,
    })
    onClose()
    Message.success('已保存修改')
    await onChanged()
  })

  const openRefs = async (person: ContactPerson) => {
    try {
      setRefsView({ person, refs: await fetchRefs(person.id) })
    } catch (err) {
      reportRequestError(err, '查询引用失败')
    }
  }

  const openHandover = async (source: ContactPerson) => {
    try {
      const refs = await fetchRefs(source.id)
      if (refs.length === 0) {
        Message.info('该人员当前未被表格引用，可直接停用')
        return
      }
      setHandover({ source, refs })
    } catch (err) {
      reportRequestError(err, '加载交接信息失败')
    }
  }

  const togglePersonStatus = (p: ContactPerson) => runAction(async () => {
    const nextStatus = p.status === 'ACTIVE' ? 'DISABLED' : 'ACTIVE'
    await http.put<ApiResponses['PUT /outsource/contacts/people/{id}/status']>(`/outsource/contacts/people/${p.id}/status`, { status: nextStatus })
    Message.success(nextStatus === 'DISABLED' ? `已停用「${p.name}」（外包门户自动隐藏）` : `已恢复启用「${p.name}」`)
    await onChanged()
  })

  const setPeopleList = (peopleList: PersonEntry[]) => setDraft({ ...draft, peopleList })

  return (
    <>
      <Modal title={`编辑 · ${column.title}`} visible onOk={() => void save()} {...busyModalProps(saving, onClose)}>
        <Space direction="vertical" style={{ width: '100%' }} size="medium">
          {rowIds.length > 1 && (
            <Checkbox checked={draft.applyToAll} onChange={(v) => setDraft({ ...draft, applyToAll: v })}>
              同步更新当前合并块的全部 {rowIds.length} 行（取消勾选仅改首行并自动拆分）
            </Checkbox>
          )}
          {column.dataType === 'TEXT' && (
            <>
              <Input value={draft.textValue} onChange={(v) => setDraft({ ...draft, textValue: v })} />
              {column.isGroupColumn && groups.length > 0 && (
                <Space wrap>
                  <span style={{ fontSize: 12, color: 'var(--color-text-3)' }}>快速选用：</span>
                  {groups.map((g) => (
                    <Tag key={g} role="button" tabIndex={0} style={{ cursor: 'pointer' }}
                      onClick={() => setDraft({ ...draft, textValue: g })}
                      onKeyDown={(event) => { if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); setDraft({ ...draft, textValue: g }) } }}>{g}</Tag>
                  ))}
                </Space>
              )}
            </>
          )}
          {column.dataType === 'MULTILINE' && (
            <Input.TextArea rows={6} value={draft.textValue} onChange={(v) => setDraft({ ...draft, textValue: v })} />
          )}
          {column.dataType === 'PERSON' && (
            <>
              <Space style={{ width: '100%', justifyContent: 'space-between' }}>
                <span>已选联系人</span>
                <Button type="text" size="small" icon={<IconPlus />} onClick={() => setPersonEdit({ person: null })}>
                  新建联系人
                </Button>
              </Space>
              {draft.peopleList.map((entry, idx) => {
                const p = personById.get(entry.personId)
                return (
                  <Space key={entry.personId} wrap style={{ width: '100%' }}>
                    <Input
                      style={{ width: 120 }}
                      placeholder="角色前缀(选填)"
                      value={entry.prefixLabel}
                      onChange={(v) => {
                        const next = [...draft.peopleList]
                        next[idx] = { ...next[idx], prefixLabel: v }
                        setPeopleList(next)
                      }}
                    />
                    <span style={{ flex: 1 }}>
                      {p ? `${p.name} (${p.phone})${p.scopeType === 'VENDOR' && p.vendorName ? ` [${p.vendorName}]` : ''}` : `人员#${entry.personId}`}
                    </span>
                    {p && (
                      <ToolbarMenuButton size="mini" label={`管理 ${p.name}`} items={[
                        { key: 'edit', label: '编辑联系人', onClick: () => setPersonEdit({ person: p }) },
                        { key: 'refs', label: '引用位置', onClick: () => void openRefs(p) },
                        { key: 'handover', label: '交接替换', onClick: () => void openHandover(p) },
                      ]} />
                    )}
                    {p && (
                      <DangerPopconfirm title={p.status === 'ACTIVE' ? `确认停用「${p.name}」？` : `确认启用「${p.name}」？`}
                        okButtonProps={p.status === 'ACTIVE' ? undefined : { status: 'default' }}
                        onOk={() => void togglePersonStatus(p)}>
                        <Button size="mini" status={p.status === 'ACTIVE' ? 'warning' : 'success'}>
                          {p.status === 'ACTIVE' ? '停用' : '启用'}
                        </Button>
                      </DangerPopconfirm>
                    )}
                    <Button size="mini" status="danger" onClick={() => setPeopleList(draft.peopleList.filter((_, i) => i !== idx))}>
                      移除
                    </Button>
                  </Space>
                )
              })}
              <div className="contacts-cell-add-row">
                <Select
                  showSearch
                  placeholder="搜索姓名或电话并添加"
                  className="contacts-cell-add-select"
                  filterOption={(input, option) => String(option.props.children).toLowerCase().includes(input.toLowerCase())}
                  value={draft.pickedPersonId}
                  onChange={(val) => setDraft({ ...draft, pickedPersonId: val as number })}
                >
                  {allPeople.filter((p) => p.status === 'ACTIVE').map((p) => (
                    <Select.Option key={p.id} value={p.id}>
                      {`${p.name} · ${p.phone} (${p.scopeType === 'VENDOR' ? `外包:${p.vendorName ?? ''}` : '内部'})`}
                    </Select.Option>
                  ))}
                </Select>
                <Button
                  type="primary"
                  onClick={() => {
                    const pid = draft.pickedPersonId
                    if (!pid || draft.peopleList.some((x) => x.personId === pid)) return
                    setDraft({ ...draft, peopleList: [...draft.peopleList, { personId: pid, prefixLabel: '' }], pickedPersonId: undefined })
                  }}
                >
                  添加
                </Button>
              </div>
            </>
          )}
        </Space>
      </Modal>

      {personEdit && (
        <PersonEditDialog
          person={personEdit.person}
          vendors={vendors}
          saving={saving}
          runAction={runAction}
          onClose={() => setPersonEdit(null)}
          onChanged={onChanged}
          onCreated={(personId) => setDraft((curr) => ({ ...curr, peopleList: [...curr.peopleList, { personId, prefixLabel: '' }] }))}
        />
      )}
      {refsView && <RefsDialog person={refsView.person} refs={refsView.refs} onClose={() => setRefsView(null)} />}
      {handover && (
        <HandoverDialog
          source={handover.source}
          refs={handover.refs}
          allPeople={allPeople}
          saving={saving}
          runAction={runAction}
          onClose={() => setHandover(null)}
          onDone={async (targetId) => { onClose(); await onChanged(targetId) }}
        />
      )}
    </>
  )
}
