import { useRef, useState } from 'react'
import { Checkbox, Space, Typography } from '@arco-design/web-react'
import http from '../../api/client'
import { requestErrorMessage } from '../../api/requestError'
import type { ApiResponses } from '../../api/types'
import ExcelImportDialog, { type ImportBatchOutcome, type ImportPreviewRow } from '../../components/ExcelImportDialog'
import type { ExcelImportRow } from '../../utils/excelWorkbook'
import { MAX_ROWS, TEMPLATE, readContactWorkbook, type ContactImportSheet } from './sheetImportReader'

/** 预览的每一项是一个部门；导出错误数据时也只写部门名与原因。 */
const KEY_HEADERS = ['部门'] as const
const NOT_CHOSEN = '未勾选，不导入'

/**
 * 按部门导入：每张工作表是一个部门，可以只勾选其中几个（例如只导入采购部）；确认后所选部门现有的行整体替换为文件里的行。
 * 没勾选的部门不送到服务器，预览里显示为跳过。
 */
export default function ContactSheetImportDialog({ vendorId, onClose, onImported }: {
  vendorId: number
  onClose: () => void
  onImported: () => void
}) {
  const sheets = useRef<ContactImportSheet[]>([])
  const invalid = useRef(0)
  const skipped = useRef(0)
  const [names, setNames] = useState<string[]>([])
  const [chosen, setChosen] = useState<string[]>([])
  /** prepare 在读文件的同一轮里就会用到勾选结果，状态还没更新，所以另存一份。 */
  const chosenNow = useRef<string[]>([])
  const [committed, setCommitted] = useState(false)

  /** 改勾选后，对已读入的同一份文件重新预览。 */
  const choose = (next: string[], repreview: () => void) => {
    chosenNow.current = next
    setChosen(next)
    repreview()
  }

  const readTable = async (file: File): Promise<ExcelImportRow[]> => {
    sheets.current = await readContactWorkbook(file)
    const all = sheets.current.map((sheet) => sheet.name)
    chosenNow.current = all
    setNames(all)
    setChosen(all)
    setCommitted(false)
    return sheets.current.map((sheet, index) => ({ rowNumber: index + 1, values: { 部门: sheet.name }, numericCells: new Set() }))
  }

  const prepare = async (rows: ExcelImportRow[]) => {
    const read = sheets.current.slice(0, rows.length)
    const picked = read.filter((sheet) => chosenNow.current.includes(sheet.name))
    try {
      const results = picked.length === 0 ? [] : (await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/import/preview']>(
        `/outsource/contacts/vendors/${vendorId}/import/preview`, { sheets: picked })).data.rows
      // The server numbers the sheets it was sent from 1.
      const byName = new Map(picked.map((sheet, index) => [sheet.name, results.find((row) => row.rowNumber === index + 1)]))
      const preview = read.map((sheet, index): ImportPreviewRow => {
        const base = { rowNumber: index + 1, key: sheet.name, detail: `${sheet.rows.length} 个项目` }
        if (!byName.has(sheet.name)) return { ...base, status: 'SKIPPED', message: NOT_CHOSEN }
        const result = byName.get(sheet.name)
        return { ...base, status: (result?.status ?? 'INVALID') as ImportPreviewRow['status'], message: result?.message ?? undefined }
      })
      invalid.current = preview.filter((row) => row.status !== 'READY' && row.status !== 'SKIPPED').length
      skipped.current = preview.filter((row) => row.status === 'SKIPPED').length
      return { payload: read.filter((_, index) => preview[index].status === 'READY'), preview }
    } catch (error) {
      throw new Error(requestErrorMessage(error, '预览失败，请稍后重试'))
    }
  }

  const commit = async (ready: ContactImportSheet[]): Promise<ImportBatchOutcome> => {
    const { data } = await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/import']>(
      `/outsource/contacts/vendors/${vendorId}/import`, { sheets: ready })
    setCommitted(true)
    // The server judges every sheet again; one that became invalid since the preview stays out of the count.
    const failedNow = data.failed
    return {
      created: data.created, skipped: skipped.current, failed: failedNow + invalid.current,
      rows: failedNow > 0 ? [] : ready.map((sheet) => ({
        rowNumber: sheets.current.indexOf(sheet) + 1, key: sheet.name, status: 'CREATED' as const,
      })),
    }
  }

  const picker = ({ repreview, busy }: { repreview: () => void; busy: boolean }) => names.length > 0 && (
    <Space align="start" style={{ display: 'flex', marginBottom: 12 }} wrap>
      <Typography.Text>导入的部门：</Typography.Text>
      <Checkbox.Group aria-label="导入的部门" value={chosen} disabled={committed || busy} options={names}
        onChange={(value) => choose(value as string[], repreview)} />
      {names.length > 1 && !committed && (
        <Typography.Text type="secondary">取消勾选的部门不会改动</Typography.Text>
      )}
    </Space>
  )

  return (
    <ExcelImportDialog<ContactImportSheet> visible title="导入联络表" templateName="对接联络表导入模板.xlsx"
      requiredHeaders={KEY_HEADERS} templateSheets={TEMPLATE} readTable={readTable} maxRows={MAX_ROWS} keyTitle="部门"
      notice={<>
        版式与「导出」的联络表相同，可先导出再修改：每个部门一张工作表，表名为部门名称，列与该部门的联络表一致；
        窗口、主管等人员列分「姓名」「联系方式」两列，每条联系方式占一行，新项目从填了「项目」的那一行开始。
        选择文件后可以只勾选其中几个部门；确认后，所选部门现有的行会整体替换为文件中的行。只能导入自己可维护的部门；每个部门最多 {MAX_ROWS} 个项目。
      </>}
      extra={picker}
      prepare={prepare} commit={commit}
      onImported={() => onImported()} onClose={onClose} />
  )
}
