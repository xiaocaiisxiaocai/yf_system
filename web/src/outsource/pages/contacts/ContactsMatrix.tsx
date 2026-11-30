import type { Dispatch, SetStateAction } from 'react'
import { Button, Checkbox, Space, Tag, Tooltip } from '@arco-design/web-react'
import { IconArrowDown, IconArrowUp, IconCopy, IconDelete, IconEdit } from '@arco-design/web-react/icon'
import DangerPopconfirm from '../../../components/DangerPopconfirm'
import { GROUP_MATRIX_COLUMN_WIDTH, VISIBILITY_LABELS, type ContactColumn, type ContactGrid, type ContactRow } from './shared'

type Props = {
  grid: ContactGrid
  allRows: ContactRow[]
  canManage: boolean
  activeGroup: string
  vendorNamesById: Map<number, string>
  pulsedPersonId: number | null
  selectedRowIds: number[]
  setSelectedRowIds: Dispatch<SetStateAction<number[]>>
  onEditCell: (column: ContactColumn, rowIds: number[]) => void
  onEditVisibility: (rowIds: number[]) => void
  onQuickPhone: (personId: number) => void
  onDuplicate: (rowId: number) => void
  onMove: (rowId: number, dir: -1 | 1) => void
  onDelete: (row: ContactRow) => void
}

const Dash = () => <span style={{ color: 'var(--color-text-3)' }}>—</span>

/** 联络总表本体：按分组/合并单元格渲染，管理员可点格编辑。 */
export default function ContactsMatrix({
  grid, allRows, canManage, activeGroup, vendorNamesById, pulsedPersonId, selectedRowIds, setSelectedRowIds,
  onEditCell, onEditVisibility, onQuickPhone, onDuplicate, onMove, onDelete,
}: Props) {
  const phoneButton = (p: { personId: number; name: string; phone: string }) => canManage ? (
    <button
      type="button"
      className="contacts-phone-link"
      title={`点击联动修改「${p.name}」的电话`}
      onClick={(e) => { e.stopPropagation(); onQuickPhone(p.personId) }}
    >
      {p.phone}
    </button>
  ) : (
    <span className="contacts-phone-plain">{p.phone}</span>
  )

  const renderCellBody = (col: ContactColumn, kind: string, row: ContactRow) => {
    if (kind === 'TEXT' || kind === 'MULTILINE') {
      const val = row.values[col.colKey] ?? ''
      if (!val) return <Dash />
      return kind === 'TEXT' ? <span>{val}</span> : <div className="contacts-multiline">{val}</div>
    }
    const people = row.people[col.colKey] ?? []
    if (people.length === 0) return <Dash />

    if (kind === 'PERSON_NAME') {
      return (
        <div>
          {people.map((p) => `${p.prefixLabel ? `${p.prefixLabel}：` : ''}${p.name}${p.status !== 'ACTIVE' ? '（停用）' : ''}`).join(' / ')}
        </div>
      )
    }
    if (kind === 'PERSON_PHONE') {
      const showName = people.length > 1
      return (
        <div className="contacts-person-list contacts-person-list--center">
          {people.map((p) => (
            <div key={p.personId} className={pulsedPersonId === p.personId ? 'contacts-sync-pulse' : undefined}>
              {showName ? <span style={{ color: 'var(--color-text-3)' }}>{p.name}：</span> : null}
              {phoneButton(p)}
            </div>
          ))}
        </div>
      )
    }
    return (
      <div className="contacts-person-list">
        {people.map((p) => (
          <div
            key={p.personId}
            className={[
              'contacts-person-item',
              p.status !== 'ACTIVE' ? 'contacts-person-item--disabled' : '',
              pulsedPersonId === p.personId ? 'contacts-sync-pulse' : '',
            ].filter(Boolean).join(' ')}
          >
            <span>
              {p.prefixLabel ? <span style={{ color: 'var(--color-text-3)' }}>{p.prefixLabel}：</span> : null}
              {p.name}
              {p.status !== 'ACTIVE' && <Tag size="small" color="gray" style={{ marginLeft: 4 }}>已停用</Tag>}
              {p.scopeType === 'VENDOR' && p.vendorName && (
                <Tag size="small" color="arcoblue" style={{ marginLeft: 4 }}>{p.vendorName}</Tag>
              )}
            </span>
            {phoneButton(p)}
          </div>
        ))}
      </div>
    )
  }

  const renderVisibilityCell = (row: ContactRow) => {
    const badge = row.visibility === 'INTERNAL_ONLY'
      ? <Tag color="gray">{VISIBILITY_LABELS.INTERNAL_ONLY}</Tag>
      : row.visibility === 'ALL_VENDORS'
        ? <Tag color="green">{VISIBILITY_LABELS.ALL_VENDORS}</Tag>
        : row.vendorIds.length === 0
          ? <Tag color="gray">未选外包</Tag>
          : (
            <Space size={4} wrap>
              {row.vendorIds.map((id) => (
                <Tag key={id} color="arcoblue">{vendorNamesById.get(id) ?? `厂商#${id}`}</Tag>
              ))}
            </Space>
          )
    if (!canManage) return badge
    return (
      <button type="button" className="contacts-visibility-btn" onClick={() => onEditVisibility([row.id])}>
        <span>{badge}</span>
        <IconEdit style={{ color: 'var(--color-text-3)', flexShrink: 0 }} />
      </button>
    )
  }

  const allVisibleRowIds = grid.rows.map((r) => r.id)
  const allVisibleSelected = allVisibleRowIds.length > 0 && allVisibleRowIds.every((id) => selectedRowIds.includes(id))
  const groupBand = activeGroup !== 'ALL' ? grid.grid[0]?.find((cell) =>
    cell.visualCol.isGroupColumn && cell.visualCol.autoMerge && cell.rowSpan === grid.rows.length,
  ) : undefined
  const selectionHeading = canManage && (
    <th scope="col" style={{ minWidth: 42, width: 42 }}>
      <Checkbox
        aria-label="选择当前显示的全部记录"
        checked={allVisibleSelected}
        onChange={(checked) => setSelectedRowIds(checked ? allVisibleRowIds : [])}
      />
    </th>
  )
  const columnHeadings = (
    <tr className="contacts-matrix-column-headings">
      {groupBand && (
        <th className="contacts-group-band" scope="rowgroup" rowSpan={groupBand.rowSpan + 1}>
          {canManage ? (
            <button type="button" className="contacts-group-band-action"
              onClick={() => onEditCell(groupBand.visualCol.col, groupBand.rowIds)}>
              {activeGroup}
            </button>
          ) : activeGroup}
        </th>
      )}
      {!groupBand && selectionHeading}
      {grid.visualCols.filter((column) => column.visualId !== groupBand?.visualCol.visualId).map((column) => (
        <th
          key={column.visualId}
          scope="col"
          style={groupBand ? { minWidth: GROUP_MATRIX_COLUMN_WIDTH[column.kind] } : undefined}
        >
          {column.title}
        </th>
      ))}
      <th scope="col" style={{ minWidth: 150 }}>给谁看（可见范围）</th>
      {groupBand && selectionHeading}
      {canManage && <th scope="col" style={{ minWidth: 155, width: 155 }}>行操作</th>}
    </tr>
  )

  return (
    <div className="contacts-table-wrap">
      <table className={groupBand ? 'contacts-matrix-table contacts-group-matrix' : 'contacts-matrix-table'}>
        {!groupBand && <thead>{columnHeadings}</thead>}
        <tbody>
          {groupBand && columnHeadings}
          {grid.grid.map((rowCells, rIdx) => {
            const rowObj = grid.rows[rIdx]
            const prevObj = rIdx > 0 ? grid.rows[rIdx - 1] : null
            const isNewGroup = Boolean(
              grid.groupColumn
              && prevObj
              && (rowObj.values[grid.groupColumn.colKey] ?? '').trim() !== (prevObj.values[grid.groupColumn.colKey] ?? '').trim(),
            )
            const rawIndex = allRows.findIndex((r) => r.id === rowObj.id)
            const selectionCell = canManage && (
              <td className="contacts-cell--center">
                <Checkbox
                  aria-label="选择这一行"
                  checked={selectedRowIds.includes(rowObj.id)}
                  onChange={(val) => setSelectedRowIds((prev) => (val ? [...prev, rowObj.id] : prev.filter((id) => id !== rowObj.id)))}
                />
              </td>
            )
            return (
              <tr key={rowObj.id} className={isNewGroup ? 'contacts-group-divider' : undefined}>
                {!groupBand && selectionCell}
                {rowCells.map((cell) => {
                  if (cell.skip || cell.visualCol.visualId === groupBand?.visualCol.visualId) return null
                  const { visualCol, rowIds, rowSpan } = cell
                  const isGroup = visualCol.isGroupColumn
                  const centered = isGroup || visualCol.kind === 'PERSON_NAME' || visualCol.kind === 'PERSON_PHONE' || visualCol.kind === 'TEXT'
                  return (
                    <td
                      key={visualCol.visualId}
                      rowSpan={rowSpan}
                      className={[
                        'contacts-matrix-data-cell',
                        isGroup ? 'contacts-cell--group' : '',
                        centered ? 'contacts-cell--center' : '',
                        canManage ? 'contacts-cell--editable' : '',
                      ].filter(Boolean).join(' ')}
                      tabIndex={canManage ? 0 : undefined}
                      onClick={canManage ? () => onEditCell(visualCol.col, rowIds) : undefined}
                      onKeyDown={canManage ? (event) => {
                        if (event.target !== event.currentTarget || (event.key !== 'Enter' && event.key !== ' ')) return
                        event.preventDefault()
                        onEditCell(visualCol.col, rowIds)
                      } : undefined}
                    >
                      {renderCellBody(visualCol.col, visualCol.kind, rowObj)}
                    </td>
                  )
                })}
                <td>{renderVisibilityCell(rowObj)}</td>
                {groupBand && selectionCell}
                {canManage && (
                  <td className="contacts-cell--center">
                    <Space size="mini">
                      <Button size="mini" icon={<IconCopy />} title="在下方复制一行" onClick={() => onDuplicate(rowObj.id)}>复制</Button>
                      <Tooltip content="上移一行"><Button size="mini" aria-label="上移一行" icon={<IconArrowUp />} disabled={rawIndex <= 0} onClick={() => onMove(rowObj.id, -1)} /></Tooltip>
                      <Tooltip content="下移一行"><Button size="mini" aria-label="下移一行" icon={<IconArrowDown />} disabled={rawIndex < 0 || rawIndex >= allRows.length - 1} onClick={() => onMove(rowObj.id, 1)} /></Tooltip>
                      <DangerPopconfirm title="确认删除这一行吗？" onOk={() => onDelete(rowObj)}>
                        <Tooltip content="删除这一行"><Button size="mini" status="danger" aria-label="删除这一行" icon={<IconDelete />} /></Tooltip>
                      </DangerPopconfirm>
                    </Space>
                  </td>
                )}
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
  )
}
