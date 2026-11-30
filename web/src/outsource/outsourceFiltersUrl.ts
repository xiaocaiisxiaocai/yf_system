/** 外发工令列表的筛选条件与网址 `?f=` 之间的转换：刷新或从详情返回后保持原来的筛选。 */
export interface OutsourceFilters {
  workOrders?: string
  columnFilters?: Record<string, string>
  vendorId?: number
  typeId?: number
  status?: string
  sendStatus?: string
  dateRange?: [string, string]
  includeClosed: boolean
  /** Only what waits for a sender (opened from the count on the outsourcing entry). */
  sendQueue: boolean
}

const isText = (value: unknown): value is string => typeof value === 'string' && value.length > 0 && value.length <= 500
const isId = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value > 0

/** 网址里的值不可信：只取已知字段，类型不对的丢弃。 */
export function parseOutsourceFilters(raw: string | null, sendQueue = false): OutsourceFilters {
  const filters: OutsourceFilters = { includeClosed: false, sendQueue }
  if (!raw) return filters
  let value: unknown
  try { value = JSON.parse(raw) } catch { return filters }
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return filters
  const source = value as Record<string, unknown>
  if (isText(source.workOrders)) filters.workOrders = source.workOrders
  if (isId(source.vendorId)) filters.vendorId = source.vendorId
  if (isId(source.typeId)) filters.typeId = source.typeId
  if (isText(source.status)) filters.status = source.status
  if (isText(source.sendStatus)) filters.sendStatus = source.sendStatus
  if (source.includeClosed === true) filters.includeClosed = true
  if (source.sendQueue === true) filters.sendQueue = true
  if (Array.isArray(source.dateRange) && source.dateRange.length === 2 && source.dateRange.every(isText))
    filters.dateRange = [source.dateRange[0], source.dateRange[1]]
  if (typeof source.columnFilters === 'object' && source.columnFilters !== null && !Array.isArray(source.columnFilters)) {
    const entries = Object.entries(source.columnFilters as Record<string, unknown>).filter(([key, text]) => key.length <= 64 && isText(text))
    if (entries.length) filters.columnFilters = Object.fromEntries(entries) as Record<string, string>
  }
  return filters
}

/** 没有任何筛选时返回空串，网址里不带 `f`。 */
export function serializeOutsourceFilters(filters: OutsourceFilters): string {
  const compact: Record<string, unknown> = {}
  if (filters.workOrders) compact.workOrders = filters.workOrders
  if (filters.vendorId !== undefined) compact.vendorId = filters.vendorId
  if (filters.typeId !== undefined) compact.typeId = filters.typeId
  if (filters.status) compact.status = filters.status
  if (filters.sendStatus) compact.sendStatus = filters.sendStatus
  if (filters.includeClosed) compact.includeClosed = true
  if (filters.sendQueue) compact.sendQueue = true
  if (filters.dateRange) compact.dateRange = filters.dateRange
  if (filters.columnFilters && Object.keys(filters.columnFilters).length) compact.columnFilters = filters.columnFilters
  return Object.keys(compact).length ? JSON.stringify(compact) : ''
}
