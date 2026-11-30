import { useState } from 'react'
import { reportRequestError } from '../../../api/requestError'
import type { ApiResponses } from '../../../api/types'
import type { buildMergedContactGrid } from '../../contactsMerge'

export type MatrixResponse = ApiResponses['GET /outsource/contacts']
export type ContactColumn = MatrixResponse['columns'][number]
export type ContactRow = MatrixResponse['rows'][number]
export type ContactVendor = MatrixResponse['vendors'][number]
export type PeopleResponse = ApiResponses['GET /outsource/contacts/people']
export type ContactPerson = PeopleResponse['people'][number]
export type PersonRef = ApiResponses['GET /outsource/contacts/people/{id}/references'][number]
export type UserOption = ApiResponses['GET /outsource/contacts/user-options'][number]
export type ImportPreview = ApiResponses['POST /outsource/contacts/import/preview']
export type ImportPreviewRow = ImportPreview['rows'][number]
export type ContactGrid = ReturnType<typeof buildMergedContactGrid<ContactRow, ContactColumn>>
export type ImportMode = 'APPEND' | 'REPLACE_ALL' | 'REPLACE_GROUPS'

/** 弹窗保存成功后由页面重新加载总表；传入人员 id 时让该人员的单元格闪一下。 */
export type OnChanged = (pulsePersonId?: number) => Promise<void>
export type RunAction = (fn: () => Promise<void>) => Promise<void>

export const VISIBILITY_LABELS: Record<string, string> = {
  INTERNAL_ONLY: '仅内部可见',
  ALL_VENDORS: '全部外包',
  SPECIFIC_VENDORS: '仅指定外包',
}

export const DATA_TYPE_LABELS: Record<string, string> = {
  TEXT: '单行文本',
  MULTILINE: '多行文本',
  PERSON: '人员与电话',
}

export const GROUP_MATRIX_COLUMN_WIDTH = {
  TEXT: 130,
  MULTILINE: 210,
  PERSON: 155,
  PERSON_NAME: 150,
  PERSON_PHONE: 155,
} as const

export const IMPORT_ROW_STATUS: Record<string, { label: string; color: string }> = {
  READY: { label: '可导入', color: 'green' },
  SKIPPED: { label: '范例', color: 'gray' },
  DUPLICATE: { label: '已存在', color: 'orange' },
  INVALID: { label: '异常', color: 'red' },
}

/** 保存中不允许关闭的弹窗共用属性。 */
export const busyModalProps = (saving: boolean, onClose: () => void) => ({
  confirmLoading: saving,
  closable: !saving,
  maskClosable: !saving,
  escToExit: !saving,
  cancelButtonProps: { disabled: saving },
  onCancel: () => { if (!saving) onClose() },
  unmountOnExit: true,
})

/** 同一时间只跑一个写操作；失败统一提示。 */
export function useActionRunner() {
  const [saving, setSaving] = useState(false)
  const runAction: RunAction = async (fn) => {
    if (saving) return
    setSaving(true)
    try {
      await fn()
    } catch (err) {
      reportRequestError(err, '操作失败')
    } finally {
      setSaving(false)
    }
  }
  return { saving, runAction }
}
