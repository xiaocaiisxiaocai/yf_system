import type { ReactNode } from 'react'
import { Pagination, Spin, type TableColumnProps, type TableProps } from '@arco-design/web-react'

type Props<T> = {
  columns: TableColumnProps<T>[]
  data: T[]
  rowKey?: TableProps<T>['rowKey']
  loading?: TableProps['loading']
  pagination: TableProps['pagination']
  noDataElement?: ReactNode
}

const isLoading = (loading: TableProps['loading']) => typeof loading === 'object' && loading !== null ? Boolean(loading.loading) : Boolean(loading)

function cellValue<T extends object>(column: TableColumnProps<T>, record: T, index: number): ReactNode {
  const raw = typeof column.dataIndex === 'string' ? (record as Record<string, unknown>)[column.dataIndex] : undefined
  const value = column.render ? column.render(raw, record, index) : raw
  return value === undefined || value === null || value === '' ? '—' : (value as ReactNode)
}

/** 手机上的列表卡片：第一列作卡片标题，其余列是「标签 + 值」，「操作」列放在卡片底部；分页沿用表格的设置。 */
export default function MobileCardList<T extends object>({ columns, data, rowKey, loading, pagination, noDataElement }: Props<T>) {
  const heading = columns[0]
  const actions = columns.find((column, index) => index > 0 && column.title === '操作')
  const fields = columns.filter((column, index) => index > 0 && column !== actions)
  const keyOf = (record: T, index: number) => {
    const key = typeof rowKey === 'function' ? rowKey(record) : typeof rowKey === 'string' ? (record as Record<string, unknown>)[rowKey] : undefined
    return String(key ?? index)
  }
  const page = pagination && typeof pagination === 'object' ? pagination : undefined
  return (
    <Spin loading={isLoading(loading)} block>
      <div className="mobile-card-list">
        {data.length === 0 && !isLoading(loading) ? <div className="mobile-card-empty">{noDataElement}</div> : null}
        {data.map((record, index) => (
          <article key={keyOf(record, index)} className="mobile-card">
            <header className="mobile-card-title">{cellValue(heading, record, index)}</header>
            <dl className="mobile-card-fields">
              {fields.map((column, fieldIndex) => (
                <div key={String(column.key ?? column.dataIndex ?? fieldIndex)} className="mobile-card-field">
                  <dt>{column.title as ReactNode}</dt>
                  <dd>{cellValue(column, record, index)}</dd>
                </div>
              ))}
            </dl>
            {actions ? <footer className="mobile-card-actions">{cellValue(actions, record, index)}</footer> : null}
          </article>
        ))}
      </div>
      {page && page.total ? <Pagination size="small" simple {...page} sizeCanChange={false} className="mobile-card-pagination" /> : null}
    </Spin>
  )
}
