import { describe, expect, it } from 'vitest'
import { parseOutsourceFilters, serializeOutsourceFilters, type OutsourceFilters } from '../outsource/outsourceFiltersUrl'

describe('外发工令筛选与网址互转', () => {
  it('无筛选时不写网址，写出再读回得到同样的筛选', () => {
    expect(serializeOutsourceFilters({ machineState: 'OPEN', sendQueue: false })).toBe('')
    const filters: OutsourceFilters = {
      workOrders: 'WO-1', vendorIds: [3, 5], typeIds: [2, 3], statuses: ['NORMAL', 'PAUSED'],
      sendStatuses: ['UNSENT', 'PENDING_NOTICE'], dateRange: ['2026-11-01', '2026-11-30'],
      machineState: 'SHIPPED', sendQueue: false, sortField: 'vendor', sortOrder: 'desc', columnFilters: { remark: '急' },
    }
    expect(parseOutsourceFilters(serializeOutsourceFilters(filters))).toEqual(filters)
  })

  it('旧链接的单选条件读取为多选列表', () => {
    const legacy = JSON.stringify({ vendorId: 3, typeId: 2, status: 'PAUSED', sendStatus: 'UNSENT' })
    expect(parseOutsourceFilters(legacy)).toEqual({
      vendorIds: [3], typeIds: [2], statuses: ['PAUSED'], sendStatuses: ['UNSENT'], machineState: 'OPEN', sendQueue: false,
    })
  })

  it('网址里的坏数据被丢弃，不抛错', () => {
    expect(parseOutsourceFilters('不是 JSON')).toEqual({ machineState: 'OPEN', sendQueue: false })
    expect(parseOutsourceFilters('[1,2]')).toEqual({ machineState: 'OPEN', sendQueue: false })
    expect(parseOutsourceFilters(JSON.stringify({ vendorId: '3', typeId: -1, status: 5, dateRange: ['2026-11-01'], columnFilters: { a: 1 } })))
      .toEqual({ machineState: 'OPEN', sendQueue: false })
  })

  it('出机状态写进网址，默认未出机不写；旧的「显示已完成」读作全部', () => {
    expect(serializeOutsourceFilters({ machineState: 'ALL', sendQueue: false })).toBe('{"machineState":"ALL"}')
    expect(parseOutsourceFilters('{"machineState":"SHIPPED"}').machineState).toBe('SHIPPED')
    expect(parseOutsourceFilters('{"machineState":"x"}').machineState).toBe('OPEN')
    expect(parseOutsourceFilters('{"includeClosed":true}').machineState).toBe('ALL')
  })

  it('旧的 sendQueue=1 参数仍能打开待发送视图', () => {
    expect(parseOutsourceFilters(null, true).sendQueue).toBe(true)
  })
})
