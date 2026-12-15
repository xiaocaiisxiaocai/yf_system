import type { ApiResponses } from '../../api/types'

export type Item = ApiResponses['GET /outsource/items']['list'][number]
export type Vendor = ApiResponses['GET /outsource/settings/vendors'][number]
export type OutsourceType = ApiResponses['GET /outsource/settings/types'][number]
export type FieldColumn = ApiResponses['GET /outsource/fields']['fields'][number]

export const STATUS_OPTIONS = [
  { label: '正常', value: 'NORMAL' },
  { label: '暂停', value: 'PAUSED' },
  { label: '取消', value: 'CANCELLED' },
]
export const BOOLEAN_OPTIONS = [{ label: '是', value: 'true' }, { label: '否', value: 'false' }]
/** 转迅得研发电控设计：厂商没有开通该开关时列里显示「-」，筛选里单独列出。 */
export const HANDOFF_OPTIONS = [...BOOLEAN_OPTIONS, { label: '-（未开通）', value: 'notOpened' }]
