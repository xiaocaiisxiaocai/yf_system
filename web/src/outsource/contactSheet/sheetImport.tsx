import { useRef } from 'react'
import http from '../../api/client'
import { requestErrorMessage } from '../../api/requestError'
import type { ApiResponses } from '../../api/types'
import ExcelImportDialog, { type ImportBatchOutcome, type ImportPreviewRow } from '../../components/ExcelImportDialog'
import type { ExcelImportRow } from '../../utils/excelWorkbook'
import { MAX_ROWS, TEMPLATE, readContactWorkbook, type ContactImportSheet } from './sheetImportReader'

/** 预览的每一项是一个部门；导出错误数据时也只写部门名与原因。 */
const KEY_HEADERS = ['部门'] as const

/** 按部门导入：每张工作表是一个部门，确认后该部门现有的行整体替换为文件里的行。 */
export default function ContactSheetImportDialog({ vendorId, onClose, onImported }: {
  vendorId: number
  onClose: () => void
  onImported: () => void
}) {
  const sheets = useRef<ContactImportSheet[]>([])
  const invalid = useRef(0)

  const readTable = async (file: File): Promise<ExcelImportRow[]> => {
    sheets.current = await readContactWorkbook(file)
    return sheets.current.map((sheet, index) => ({ rowNumber: index + 1, values: { 部门: sheet.name }, numericCells: new Set() }))
  }

  const prepare = async (rows: ExcelImportRow[]) => {
    const read = sheets.current.slice(0, rows.length)
    try {
      const { data } = await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/import/preview']>(
        `/outsource/contacts/vendors/${vendorId}/import/preview`, { sheets: read })
      const byRow = new Map(data.rows.map((row) => [row.rowNumber, row]))
      const preview: ImportPreviewRow[] = read.map((sheet, index) => {
        const result = byRow.get(index + 1)
        return {
          rowNumber: index + 1, key: sheet.name, detail: `${sheet.rows.length} 行`,
          status: (result?.status ?? 'INVALID') as ImportPreviewRow['status'], message: result?.message ?? undefined,
        }
      })
      invalid.current = preview.filter((row) => row.status !== 'READY').length
      return { payload: read.filter((_, index) => preview[index].status === 'READY'), preview }
    } catch (error) {
      throw new Error(requestErrorMessage(error, '预览失败，请稍后重试'))
    }
  }

  const commit = async (ready: ContactImportSheet[]): Promise<ImportBatchOutcome> => {
    const { data } = await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/import']>(
      `/outsource/contacts/vendors/${vendorId}/import`, { sheets: ready })
    // The server judges every sheet again; one that became invalid since the preview stays out of the count.
    const failedNow = data.failed
    return {
      created: data.created, skipped: 0, failed: failedNow + invalid.current,
      rows: failedNow > 0 ? [] : ready.map((sheet) => ({
        rowNumber: sheets.current.indexOf(sheet) + 1, key: sheet.name, status: 'CREATED' as const,
      })),
    }
  }

  return (
    <ExcelImportDialog<ContactImportSheet> visible title="导入联络表" templateName="对接联络表导入模板.xlsx"
      requiredHeaders={KEY_HEADERS} templateSheets={TEMPLATE} readTable={readTable} maxRows={MAX_ROWS} keyTitle="部门"
      notice={<>
        版式与「导出」的联络表相同，可先导出再修改：每个部门一张工作表，表名为部门名称，列与该部门的联络表一致。
        确认后，文件里各部门现有的行会整体替换为文件中的行。只能导入自己可维护的部门；每个部门最多 {MAX_ROWS} 行。
      </>}
      prepare={prepare} commit={commit}
      onImported={() => onImported()} onClose={onClose} />
  )
}
