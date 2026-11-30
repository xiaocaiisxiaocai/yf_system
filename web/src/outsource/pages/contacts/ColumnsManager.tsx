import { useState } from 'react'
import { Button, Checkbox, Drawer, Empty, Input, InputNumber, Message, Modal, Radio, Select, Space, Tag, Tooltip } from '@arco-design/web-react'
import { IconArrowDown, IconArrowUp, IconDelete, IconEdit, IconPlus } from '@arco-design/web-react/icon'
import http from '../../../api/client'
import type { ApiResponses } from '../../../api/types'
import DangerPopconfirm from '../../../components/DangerPopconfirm'
import { busyModalProps, DATA_TYPE_LABELS, type ContactColumn, type RunAction } from './shared'

type ColumnForm = {
  id?: number
  title: string
  dataType: string
  personDisplay: string
  phoneTitle: string
  autoMerge: boolean
  vendorVisible: boolean
  isGroupColumn: boolean
  widthHint: number
}

const NEW_COLUMN: ColumnForm = {
  title: '',
  dataType: 'TEXT',
  personDisplay: 'COMBINED',
  phoneTitle: '',
  autoMerge: false,
  vendorVisible: true,
  isGroupColumn: false,
  widthHint: 18,
}

type Props = {
  open: boolean
  columns: ContactColumn[]
  saving: boolean
  runAction: RunAction
  onClose: () => void
  reload: () => Promise<void>
}

/** 管理动态列（outsource:contact_settings）：列表抽屉 + 新增/编辑列弹窗。 */
export default function ColumnsManager({ open, columns, saving, runAction, onClose, reload }: Props) {
  const [editor, setEditor] = useState<ColumnForm | null>(null)

  const moveColumn = (colId: number, dir: -1 | 1) => runAction(async () => {
    const idx = columns.findIndex((c) => c.id === colId)
    const target = idx + dir
    if (idx < 0 || target < 0 || target >= columns.length) return
    const nextIds = columns.map((c) => c.id)
    ;[nextIds[idx], nextIds[target]] = [nextIds[target], nextIds[idx]]
    await http.put<ApiResponses['PUT /outsource/contacts/columns/order']>('/outsource/contacts/columns/order', { columnIds: nextIds })
    await reload()
  })

  const deleteColumn = (col: ContactColumn) => runAction(async () => {
    await http.delete<ApiResponses['DELETE /outsource/contacts/columns/{id}']>(`/outsource/contacts/columns/${col.id}`)
    Message.success(`已删除列「${col.title}」`)
    await reload()
  })

  const saveColumn = () => {
    if (!editor) return
    if (!editor.title.trim()) { Message.warning('请填写列标题'); return }
    return runAction(async () => {
      const payload = {
        title: editor.title.trim(),
        dataType: editor.dataType,
        personDisplay: editor.dataType === 'PERSON' ? editor.personDisplay : 'COMBINED',
        phoneTitle: editor.dataType === 'PERSON' && editor.personDisplay === 'SPLIT' ? editor.phoneTitle.trim() || null : null,
        autoMerge: editor.autoMerge,
        vendorVisible: editor.vendorVisible,
        isGroupColumn: editor.isGroupColumn,
        widthHint: editor.widthHint,
      }
      if (editor.id === undefined) {
        await http.post<ApiResponses['POST /outsource/contacts/columns']>('/outsource/contacts/columns', payload)
        Message.success('已新增列')
      } else {
        await http.put<ApiResponses['PUT /outsource/contacts/columns/{id}']>(`/outsource/contacts/columns/${editor.id}`, payload)
        Message.success('已更新列设置')
      }
      setEditor(null)
      await reload()
    })
  }

  return (
    <>
      <Drawer
        width="min(560px, 100vw)"
        title="管理动态列配置"
        visible={open}
        onCancel={onClose}
        footer={
          <Space>
            <Button type="primary" icon={<IconPlus />} onClick={() => setEditor(NEW_COLUMN)}>新增一列</Button>
            <Button onClick={onClose}>关闭</Button>
          </Space>
        }
      >
        {columns.length === 0 ? (
          <Empty description="暂无列配置，点击下方「新增一列」开始创建" />
        ) : (
          <Space direction="vertical" style={{ width: '100%' }} size="medium">
            {columns.map((col, idx) => (
              <div key={col.id} className="contacts-col-card">
                <div style={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'space-between', alignItems: 'center', gap: 8 }}>
                  <Space wrap>
                    <strong>{col.title}</strong>
                    <Tag>{DATA_TYPE_LABELS[col.dataType] ?? col.dataType}</Tag>
                    {col.dataType === 'PERSON' && <Tag color="blue">{col.personDisplay === 'SPLIT' ? '拆姓名+电话两列' : '合为一列'}</Tag>}
                    {col.isGroupColumn && <Tag color="arcoblue">分组列</Tag>}
                    {col.autoMerge && <Tag color="green">自动合并</Tag>}
                    {!col.vendorVisible && <Tag color="gray">仅内部</Tag>}
                  </Space>
                  <Space size="mini">
                    <Tooltip content="左移一列"><Button size="mini" aria-label={`左移列「${col.title}」`} icon={<IconArrowUp />} disabled={idx === 0} onClick={() => void moveColumn(col.id, -1)} /></Tooltip>
                    <Tooltip content="右移一列"><Button size="mini" aria-label={`右移列「${col.title}」`} icon={<IconArrowDown />} disabled={idx === columns.length - 1} onClick={() => void moveColumn(col.id, 1)} /></Tooltip>
                    <Button
                      size="mini"
                      icon={<IconEdit />}
                      onClick={() => setEditor({
                        id: col.id,
                        title: col.title,
                        dataType: col.dataType,
                        personDisplay: col.personDisplay,
                        phoneTitle: col.phoneTitle ?? '',
                        autoMerge: col.autoMerge,
                        vendorVisible: col.vendorVisible,
                        isGroupColumn: col.isGroupColumn,
                        widthHint: col.widthHint,
                      })}
                    >
                      编辑
                    </Button>
                    <DangerPopconfirm title={`确认删除列「${col.title}」及其填报内容？`} onOk={() => void deleteColumn(col)}>
                      <Tooltip content="删除这一列"><Button size="mini" status="danger" aria-label={`删除列「${col.title}」`} icon={<IconDelete />} /></Tooltip>
                    </DangerPopconfirm>
                  </Space>
                </div>
              </div>
            ))}
          </Space>
        )}
      </Drawer>

      <Modal
        title={editor?.id === undefined ? '新增列' : '编辑列'}
        visible={Boolean(editor)}
        onOk={() => void saveColumn()}
        {...busyModalProps(saving, () => setEditor(null))}
      >
        {editor && (
          <Space direction="vertical" style={{ width: '100%' }} size="medium">
            <div>
              <div style={{ marginBottom: 4 }}>列标题 *</div>
              <Input value={editor.title} placeholder="如：归属端、对应课别、当值工程师" onChange={(v) => setEditor({ ...editor, title: v })} />
            </div>
            <div>
              <div style={{ marginBottom: 4 }}>列类型</div>
              <Select value={editor.dataType} onChange={(v) => setEditor({ ...editor, dataType: String(v) })}>
                <Select.Option value="TEXT">单行文本</Select.Option>
                <Select.Option value="MULTILINE">多行文本（职责与要求等）</Select.Option>
                <Select.Option value="PERSON">人员与电话（全局联动）</Select.Option>
              </Select>
            </div>
            {editor.dataType === 'PERSON' && (
              <>
                <div>
                  <div style={{ marginBottom: 4 }}>人员显示方式</div>
                  <Radio.Group value={editor.personDisplay} onChange={(v) => setEditor({ ...editor, personDisplay: String(v) })}>
                    <Radio value="COMBINED">合为一列（姓名+电话）</Radio>
                    <Radio value="SPLIT">拆为姓名列 + 电话列</Radio>
                  </Radio.Group>
                </div>
                {editor.personDisplay === 'SPLIT' && (
                  <div>
                    <div style={{ marginBottom: 4 }}>电话列标题</div>
                    <Input value={editor.phoneTitle} placeholder="留空默认「列标题+电话」" onChange={(v) => setEditor({ ...editor, phoneTitle: v })} />
                  </div>
                )}
              </>
            )}
            <Space direction="vertical" size="small">
              <Checkbox checked={editor.autoMerge} onChange={(v) => setEditor({ ...editor, autoMerge: v })}>
                连续相同内容自动纵向合并单元格
              </Checkbox>
              <Checkbox checked={editor.vendorVisible} onChange={(v) => setEditor({ ...editor, vendorVisible: v })}>
                外包门户与门户导出可见
              </Checkbox>
              <Checkbox checked={editor.isGroupColumn} onChange={(v) => setEditor({ ...editor, isGroupColumn: v })}>
                设为分组列（全表至多 1 列，顶部生成筛选标签且禁止其余列跨组合并）
              </Checkbox>
            </Space>
            <div>
              <div style={{ marginBottom: 4 }}>导出 Excel 建议列宽（8–60）</div>
              <InputNumber min={8} max={60} value={editor.widthHint} onChange={(v) => setEditor({ ...editor, widthHint: Number(v) || 18 })} />
            </div>
          </Space>
        )}
      </Modal>
    </>
  )
}
