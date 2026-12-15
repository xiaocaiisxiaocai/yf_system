/** 外发工令列表的筛选条件与网址 `?f=` 之间的转换：刷新或从详情返回后保持原来的筛选。 */
export type MachineState = 'OPEN' | 'SHIPPED' | 'ALL'

export interface OutsourceFilters {
  workOrders?: string
  columnFilters?: Record<string, string>
  vendorIds?: number[]
  /** 外发类型可多选。 */
  typeIds?: number[]
  statuses?: string[]
  sendStatuses?: string[]
  dateRange?: [string, string]
  /** 单列服务端排序。 */
  sortField?: string
  sortOrder?: 'asc' | 'desc'
  /** 出机状态：未出机（默认）、已出机或全部；已出机即已完成，由 IPMS 同步结案。 */
  machineState: MachineState
  /** Only what waits for a sender (opened from the count on the outsourcing entry). */
  sendQueue: boolean
}

const isText = (value: unknown): value is string => typeof value === 'string' && value.length > 0 && value.length <= 500
const isId = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value > 0
const sortableFields = new Set(['outsourceDate', 'workOrderNo', 'workOrderIssuedOn', 'bomOn', 'drawingReleasedOn', 'originalDueDate', 'latestDueDate', 'quantity', 'importedAt', 'modifiedAt', 'machineModel', 'vendor'])

export const isOutsourceSortable = (key: string) => sortableFields.has(key)

function readValues<T>(many: unknown, legacy: unknown, valid: (value: unknown) => value is T, limit: number): T[] | undefined {
  const values = [...new Set((Array.isArray(many) ? many : [legacy]).filter(valid))].slice(0, limit)
  return values.length ? values : undefined
}

/** 网址里的值不可信：只取已知字段，类型不对的丢弃。 */
export function parseOutsourceFilters(raw: string | null, sendQueue = false): OutsourceFilters {
  const filters: OutsourceFilters = { machineState: 'OPEN', sendQueue }
  if (!raw) return filters
  let value: unknown
  try { value = JSON.parse(raw) } catch { return filters }
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return filters
  const source = value as Record<string, unknown>
  if (isText(source.workOrders)) filters.workOrders = source.workOrders
  filters.vendorIds = readValues(source.vendorIds, source.vendorId, isId, 100)
  filters.typeIds = readValues(source.typeIds, source.typeId, isId, 50)
  if (typeof source.sortField === 'string' && isOutsourceSortable(source.sortField) && (source.sortOrder === 'asc' || source.sortOrder === 'desc')) {
    filters.sortField = source.sortField; filters.sortOrder = source.sortOrder
  }
  filters.statuses = readValues(source.statuses, source.status, isText, 3)
  filters.sendStatuses = readValues(source.sendStatuses, source.sendStatus, isText, 4)
  if (source.machineState === 'SHIPPED' || source.machineState === 'ALL') filters.machineState = source.machineState
  else if (source.includeClosed === true) filters.machineState = 'ALL' // 旧网址里的「显示已完成」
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
  if (filters.vendorIds?.length) compact.vendorIds = filters.vendorIds
  if (filters.typeIds?.length) compact.typeIds = filters.typeIds
  if (filters.sortField && filters.sortOrder) { compact.sortField = filters.sortField; compact.sortOrder = filters.sortOrder }
  if (filters.statuses?.length) compact.statuses = filters.statuses
  if (filters.sendStatuses?.length) compact.sendStatuses = filters.sendStatuses
  if (filters.machineState !== 'OPEN') compact.machineState = filters.machineState
  if (filters.sendQueue) compact.sendQueue = true
  if (filters.dateRange) compact.dateRange = filters.dateRange
  if (filters.columnFilters && Object.keys(filters.columnFilters).length) compact.columnFilters = filters.columnFilters
  return Object.keys(compact).length ? JSON.stringify(compact) : ''
}
