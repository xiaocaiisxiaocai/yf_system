import type { ReactNode } from 'react'
import './ContactSheet.css'

/** 表格里的一个人：姓名、电话、邮箱、微信各占一行；部门/岗位没有电话时只显示名称。 */
export interface SheetPerson {
  personId?: number
  kind: string
  name: string
  phone: string
  email?: string | null
  wechat?: string | null
  status?: string
}

export interface SheetRow {
  id: number
  project: string
  groupChat: string
  remark: string
  internalNote?: string
  internalWindow: SheetPerson[]
  internalManager: SheetPerson[]
  vendorWindow: SheetPerson[]
  vendorManager: SheetPerson[]
}

function People({ people }: { people: SheetPerson[] }) {
  return (
    <>
      {people.map((person) => (
        <div key={`${person.personId ?? ''}|${person.name}|${person.phone}`} className={`contact-sheet-person${person.status === 'DISABLED' ? ' is-disabled' : ''}`}>
          <div className="contact-sheet-person-name">
            {person.name}{person.kind === 'DEPARTMENT' && <span className="contact-sheet-tag">部门/岗位</span>}{person.status === 'DISABLED' && <span className="contact-sheet-tag">已停用</span>}
          </div>
          {person.phone && <div>电话：{person.phone}</div>}
          {person.email && <div>邮箱：{person.email}</div>}
          {person.wechat && <div>微信：{person.wechat}</div>}
        </div>
      ))}
    </>
  )
}

/** 对接联络表（版式同 Excel）：左为我司窗口，中间是整张表共用的串接工作，右为厂商窗口。 */
export default function ContactSheetTable<R extends SheetRow>({ rows, handoffText, vendorName, showInternalNote, renderActions }: {
  rows: R[]
  handoffText: string
  vendorName: string
  showInternalNote?: boolean
  renderActions?: (row: R, index: number) => ReactNode
}) {
  const colSpanTotal = 8 + (showInternalNote ? 1 : 0) + (renderActions ? 1 : 0)
  return (
    <div className="contact-sheet-scroll">
      <table className="contact-sheet" aria-label="对接联络表">
        <thead>
          <tr>
            <th colSpan={5}>迅得研发窗口</th>
            <th colSpan={3 + (showInternalNote ? 1 : 0)}>{vendorName || '厂商'}窗口</th>
            {renderActions && <th rowSpan={2} className="contact-sheet-actions-head">操作</th>}
          </tr>
          <tr>
            <th>项目</th><th>窗口</th><th>主管</th><th>群聊名</th><th>串接工作</th>
            <th>窗口</th><th>主管</th><th>备注</th>
            {showInternalNote && <th>内部备注</th>}
          </tr>
        </thead>
        <tbody>
          {rows.length === 0 && <tr><td colSpan={colSpanTotal} className="contact-sheet-empty">暂无联络行</td></tr>}
          {rows.map((row, index) => (
            <tr key={row.id}>
              <td className="contact-sheet-project">{row.project}</td>
              <td><People people={row.internalWindow} /></td>
              <td><People people={row.internalManager} /></td>
              <td className="contact-sheet-text">{row.groupChat}</td>
              {index === 0 && <td rowSpan={rows.length} className="contact-sheet-handoff">{handoffText || <span className="contact-sheet-muted">未填写</span>}</td>}
              <td><People people={row.vendorWindow} /></td>
              <td><People people={row.vendorManager} /></td>
              <td className="contact-sheet-text">{row.remark}</td>
              {showInternalNote && <td className="contact-sheet-text">{row.internalNote}</td>}
              {renderActions && <td className="contact-sheet-actions">{renderActions(row, index)}</td>}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}
