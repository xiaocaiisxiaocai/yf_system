import { useState, type ReactNode } from 'react'
import { Input, Typography } from '@arco-design/web-react'
import { conditionalRequirement, LEVEL_TITLES, PERMISSION_AREAS, permissionItem, type PermissionLevel, type PermissionPage, type ScopeDomain } from './permissionCatalog'
import { pageEntry } from './pageEntry'
import './PermissionPages.css'

export interface PagePermission { id: number; code: string; name: string }
export interface PageRow<T> { permission: T; label: string; tip: string; level: PermissionLevel }
type VisiblePage<T> = PermissionPage & { rows: PageRow<T>[] }

const LEVELS: PermissionLevel[] = ['see', 'do', 'risk']

/** 左侧是系统里的页面，右侧只列这一页能做什么；角色授权与个人调整共用。 */
export default function PermissionPages<T extends PagePermission>({ permissions, isOn, renderItem, renderScope, renderPageActions, stacked }: {
  permissions: T[]
  /** 用于页面上的已开数量。 */
  isOn: (permission: T) => boolean
  renderItem: (row: PageRow<T>, visible: PageRow<T>[]) => ReactNode
  /** 带数据范围的页面在操作下面显示它。 */
  renderScope?: (domain: ScopeDomain) => ReactNode
  renderPageActions?: (rows: PageRow<T>[], filtered: boolean) => ReactNode
  /** 每行一项（个人调整需要放下拉框）。 */
  stacked?: boolean
}) {
  const [keyword, setKeyword] = useState('')
  const [pageId, setPageId] = useState<string | null>(null)

  const byCode = new Map(permissions.map((permission) => [permission.code, permission]))
  const selected = new Set(permissions.filter(isOn).map((p) => p.code))
  const term = keyword.trim().toLowerCase()
  const matches = (...texts: string[]) => texts.some((text) => text.toLowerCase().includes(term))
  // 目录里有、但还没登记页面的权限放进「其他」，保证任何权限都能被看到和收回。
  const unplaced = permissions.filter((permission) => !permissionItem(permission.code))
  const areas = PERMISSION_AREAS.map((area, index) => ({
    name: area.name,
    pages: [
      ...area.pages,
      ...(index === PERMISSION_AREAS.length - 1 && unplaced.length > 0 ? [{
        id: 'other', name: '其他',
        items: unplaced.map((permission) => ({ code: permission.code, label: permission.name, tip: '', level: 'do' as const })),
      }] : []),
    ].map((page: PermissionPage): VisiblePage<T> => ({
      ...page,
      rows: page.items.flatMap((item) => {
        const permission = byCode.get(item.code)
        return permission && (!term || matches(page.name, item.label, permission.name, item.code))
          ? [{ permission, label: item.label, tip: item.tip, level: item.level }] : []
      }),
    })).filter((page) => page.rows.length > 0 || Boolean(renderScope && page.scope && (!term || matches(page.name)))),
  })).filter((area) => area.pages.length > 0)
  const visible = areas.flatMap((area) => area.pages)
  const current = visible.find((page) => page.id === pageId) ?? visible.find((page) => page.rows.length > 0) ?? visible[0]
  const entry = current && pageEntry(current.id, selected)
  const conditional = [...selected].map((code) => conditionalRequirement(code, selected)).filter(Boolean)

  return (
    <div className="perm-pages">
      <Input allowClear placeholder="筛选权限名称或标识" value={keyword} onChange={setKeyword} />
      {conditional.length > 0 && <div role="status" className="dialog-note">{conditional.join('。')}</div>}
      {!current ? <Typography.Text type="secondary">未找到匹配的权限点</Typography.Text> : (
        <div className="perm-pages-body">
          <nav className="perm-pages-nav" aria-label="权限页面">
            {areas.map((area) => (
              <div key={area.name}>
                <h4>{area.name}</h4>
                {area.pages.map((page) => {
                  const all = page.items.filter((item) => byCode.has(item.code))
                  const on = all.filter((item) => selected.has(item.code)).length
                  return (
                    <button type="button" key={page.id} aria-current={page.id === current.id}
                      aria-label={`${page.name} ${on}/${all.length}`} onClick={() => setPageId(page.id)}>
                      <span>{page.name}</span>
                      {all.length > 0 && <small className={on ? 'on' : undefined}>{on}/{all.length}</small>}
                    </button>
                  )
                })}
              </div>
            ))}
          </nav>
          <section className="perm-pages-main" aria-label={current.name}>
            <header>
              <h3>{current.name}{entry && <small className="perm-entry">{entry}</small>}</h3>
              {current.rows.length > 0 && renderPageActions?.(current.rows, !!term)}
            </header>
            {LEVELS.map((level) => {
              const rows = current.rows.filter((row) => row.level === level)
              return rows.length > 0 && (
                <div className={`perm-group perm-group--${level}`} key={level}>
                  <h5>{LEVEL_TITLES[level]}</h5>
                  <div className={stacked ? 'perm-items perm-items--stacked' : 'perm-items'}>
                    {rows.map((row) => <div className="perm-item" key={row.permission.id}>{renderItem(row, current.rows)}</div>)}
                  </div>
                </div>
              )
            })}
            {current.scope && renderScope && (
              <div className="perm-group">
                <h5>{current.scope === 'announcement' ? '管理范围' : '查看范围'}</h5>
                {renderScope(current.scope)}
              </div>
            )}
            {current.note && <Typography.Text type="secondary" className="perm-note">{current.note}</Typography.Text>}
          </section>
        </div>
      )}
    </div>
  )
}
