import { Button, Empty, Pagination, Spin, Tooltip } from '@arco-design/web-react'
import { IconDoubleLeft, IconExclamationCircleFill } from '@arco-design/web-react/icon'
import { fmtTime } from '../../../../api/types'
import StatusTag from '../../../../components/StatusTag'
import type { Company } from '../../../api/types'
import { useCan } from '../../../OemContext'

type Props = {
  rows: Company[]
  total: number
  page: number
  pageSize: number
  loading: boolean
  selectedId: number | undefined
  onSelect: (id: number) => void
  onPageChange: (page: number, pageSize: number) => void
  /** 启用中的厂商缺少哪些必需资料（账号、联络人、外协邮箱）；没有问题返回空数组。 */
  problemsOf?: (row: Company) => string[]
  /** 折叠整个列表，把宽度让给右侧详情。 */
  onCollapse?: () => void
}

/** 账号名称（服务端只对能查看账号的人返回）；没有名称时退回数量。 */
function accountSummary(row: Company) {
  const names = row.accountNames
  if (!names) return `账号 ${row.accountCount ?? 0}`
  return names.length > 0 ? `账号 ${names.join('、')}` : '暂无账号'
}

/** 左侧厂商列表：名称、状态、登录账号与联络人数量，超过一页时显示分页。 */
export default function VendorListPanel({ rows, total, page, pageSize, loading, selectedId, onSelect, onPageChange, problemsOf, onCollapse }: Props) {
  const can = useCan()
  const metaSummary = (row: Company) => [
    can.viewAccounts ? accountSummary(row) : null,
    can.manageContacts ? `联络人 ${row.contactCount ?? 0}` : null,
  ].filter(Boolean).join(' · ')

  return (
    <aside className="oem-vendor-panel" aria-label="厂商列表">
      <div className="oem-vendor-panel-head">
        <span className="oem-vendor-panel-title">厂商列表</span>
        <span className="oem-vendor-panel-count">共 {total} 家</span>
        {onCollapse && (
          <Button size="mini" type="outline" icon={<IconDoubleLeft />} aria-label="折叠厂商列表" onClick={onCollapse}>收起</Button>
        )}
      </div>
      <div className="oem-vendor-list oem-directory-table">
        {loading && rows.length === 0 ? (
          <div className="oem-vendor-state"><Spin /></div>
        ) : rows.length === 0 ? (
          <div className="oem-vendor-state"><Empty description="暂无厂商" /></div>
        ) : (
          <Spin loading={loading} className="oem-vendor-spin">
            <ul className="oem-vendor-items">
              {rows.map((row) => {
                const selected = selectedId === row.id
                const counts = metaSummary(row)
                const createdLabel = fmtTime(row.createdAt)
                const problems = problemsOf?.(row) ?? []
                return (
                  <li key={row.id}>
                    <button
                      type="button"
                      className={`oem-vendor-item${selected ? ' is-selected' : ''}`}
                      aria-current={selected ? 'true' : undefined}
                      onClick={() => onSelect(row.id)}
                    >
                      <span className="oem-vendor-item-top">
                        <span className="oem-vendor-item-name" title={row.name}>{row.name}</span>
                        <span className="oem-vendor-item-flags">
                          {problems.length > 0 && (
                            <Tooltip content={problems.join('；')}>
                              <span role="img" aria-label={`需要补充：${problems.join('；')}`} style={{ color: 'rgb(var(--orange-6))', display: 'inline-flex' }}><IconExclamationCircleFill /></span>
                            </Tooltip>
                          )}
                          {row.allowElectricalHandoff && (
                            <Tooltip content="已开通转迅得电控">
                              <span role="img" aria-label="已开通转迅得电控" className="oem-vendor-handoff-mark">电</span>
                            </Tooltip>
                          )}
                          <StatusTag status={row.status} size="small" />
                        </span>
                      </span>
                      <span className="oem-vendor-item-meta">
                        <span className="oem-vendor-item-summary" title={counts || undefined}>{counts || createdLabel}</span>
                        {counts && <span className="oem-vendor-item-time" title={createdLabel}>{createdLabel.slice(0, 10)}</span>}
                      </span>
                    </button>
                  </li>
                )
              })}
            </ul>
          </Spin>
        )}
      </div>
      {total > pageSize && (
        <div className="oem-vendor-footer">
          <Pagination
            size="small"
            current={page}
            total={total}
            pageSize={pageSize}
            bufferSize={1}
            showTotal={false}
            sizeCanChange={false}
            onChange={onPageChange}
          />
        </div>
      )}
    </aside>
  )
}
