import { useRef, useState } from 'react'
import { Checkbox } from '@arco-design/web-react'
import http from '../../api/client'
import { requestErrorMessage } from '../../api/requestError'
import type { ApiResponses } from '../../api/types'
import ExcelImportDialog, { type ImportBatchOutcome, type ImportPreviewRow, type ImportRowOutcome } from '../../components/ExcelImportDialog'
import type { ExcelImportRow } from '../../utils/excelWorkbook'
import { FIELD_KEYS, MAX_ROWS, TEMPLATE, handoffOf, headerNoteOf, readContactSheetTable, toPayload, type SheetImportRow } from './sheetImportReader'

export default function ContactSheetImportDialog({ vendorId, onClose, onImported }: {
  vendorId: number
  onClose: () => void
  onImported: () => void
}) {
  const [replaceRows, setReplaceRows] = useState(false)
  const handoff = useRef('')
  const headerNote = useRef('')
  const replace = useRef(false)

  const prepare = async (rows: ExcelImportRow[]) => {
    handoff.current = handoffOf(rows)
    headerNote.current = headerNoteOf(rows)
    const payload = rows.map(toPayload)
    try {
      const response = await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/import/preview']>(
        `/outsource/contacts/vendors/${vendorId}/import/preview`, { rows: payload, handoffText: handoff.current, headerNote: headerNote.current, replaceRows: replace.current })
      const byRow = new Map(response.data.rows.map((row) => [row.rowNumber, row]))
      const preview: ImportPreviewRow[] = payload.map((row) => {
        const result = byRow.get(row.rowNumber)
        return {
          rowNumber: row.rowNumber, key: row.project, detail: result?.detail ?? '',
          status: (result?.status ?? 'INVALID') as ImportPreviewRow['status'], message: result?.message ?? undefined,
        }
      })
      return { payload, preview }
    } catch (error) {
      throw new Error(requestErrorMessage(error, '预览失败，请稍后重试'))
    }
  }
  const commit = async (rows: SheetImportRow[]): Promise<ImportBatchOutcome> => {
    const { data } = await http.post<ApiResponses['POST /outsource/contacts/vendors/{vendorId}/import']>(
      `/outsource/contacts/vendors/${vendorId}/import`, { rows, handoffText: handoff.current, headerNote: headerNote.current, replaceRows: replace.current })
    return { ...data, rows: data.rows.map((row) => ({ ...row, status: row.status as ImportRowOutcome['status'] })) }
  }

  return (
    <ExcelImportDialog<SheetImportRow> visible title="导入联络表" templateName="对接联络表导入模板.xlsx"
      requiredHeaders={FIELD_KEYS} templateSheets={TEMPLATE} readTable={readContactSheetTable} maxRows={MAX_ROWS} keyTitle="项目"
      notice={<>
        版式与「导出」的联络表相同，可先导出再修改。窗口、主管格内每人一行写姓名，其后用「电话：」「邮箱：」「微信：」逐行补充，多人之间空一行；没有电话的按部门/岗位处理。
        姓名已在人员档案里的直接引用（不会覆盖其资料），没有的自动新建；串接工作、表头说明有内容时覆盖现有文字；文件里合并的单元格会保持合并。最多 {MAX_ROWS} 行。
        <div style={{ marginTop: 8 }}>
          <Checkbox checked={replaceRows} onChange={(checked) => { setReplaceRows(checked); replace.current = checked }}>替换现有联络行（默认追加到末尾；请在选择文件前设定）</Checkbox>
        </div>
      </>}
      prepare={prepare} commit={commit}
      onImported={() => onImported()} onClose={onClose} />
  )
}
