import { useMemo, useRef, useState } from 'react'
import { Alert, Button, Checkbox, Message, Modal, Radio, Space, Tag } from '@arco-design/web-react'
import { IconUpload } from '@arco-design/web-react/icon'
import http from '../../../api/client'
import { reportRequestError, requestErrorMessage } from '../../../api/requestError'
import type { ApiResponses } from '../../../api/types'
import ResizableTable from '../../../components/ResizableTable'
import { parseContactsWorkbook, type ContactImportRowPayload } from '../../contactsWorkbook'
import {
  IMPORT_ROW_STATUS, VISIBILITY_LABELS,
  type ContactColumn, type ContactGrid, type ImportMode, type ImportPreview, type ImportPreviewRow, type OnChanged, type RunAction,
} from './shared'

type Draft = {
  mode: ImportMode
  parsedRows: ContactImportRowPayload[]
  preview: ImportPreview | null
  overrides: Record<string, number | null>
  confirmPhoneUpdates: boolean
  parsing: boolean
  fileName: string
}

type Props = {
  columns: ContactColumn[]
  grid: ContactGrid
  saving: boolean
  runAction: RunAction
  onClose: () => void
  onChanged: OnChanged
}

const personOverridesOf = (overrides: Record<string, number | null>) =>
  Object.entries(overrides).map(([matchKey, vendorId]) => ({ matchKey, vendorId }))

/** Excel 导入：选文件 → 服务端预览 → 确认写入；覆盖模式需二次确认。 */
export default function ImportDialog({ columns, grid, saving, runAction, onClose, onChanged }: Props) {
  const [draft, setDraft] = useState<Draft>({
    mode: 'APPEND', parsedRows: [], preview: null, overrides: {}, confirmPhoneUpdates: false, parsing: false, fileName: '',
  })
  const previewSeq = useRef(0)
  const fileInput = useRef<HTMLInputElement | null>(null)

  const duplicateCount = draft.preview?.rows.filter((row) => row.status === 'DUPLICATE').length ?? 0
  const cellsByRow = useMemo(() => new Map(draft.parsedRows.map((row) => [
    row.rowNumber, new Map(row.cells.map((cell) => [cell.colKey, cell])),
  ])), [draft.parsedRows])
  // 解析器对每一行输出相同的映射列（含空单元格），以首行判断该列有没有内容。
  const firstCells = cellsByRow.get(draft.parsedRows[0]?.rowNumber ?? 0)
  const contentColumns = grid.visualCols.flatMap(({ col, kind, title, visualId, isGroupColumn }) => {
    if (isGroupColumn) return []
    const field = kind === 'PERSON_PHONE' ? 'phonePairText' : 'textValue'
    if (firstCells?.get(col.colKey)?.[field] == null) return []
    return [{
      key: visualId,
      title: kind === 'PERSON' ? `${title} / 电话` : title,
      width: kind === 'MULTILINE' ? 240 : kind === 'PERSON' ? 180 : 140,
      render: (_: unknown, row: ImportPreviewRow) => (
        <span className="contacts-import-source">{cellsByRow.get(row.rowNumber)?.get(col.colKey)?.[field] || '—'}</span>
      ),
    }]
  })

  const runPreview = async (mode: ImportMode, parsedRows: ContactImportRowPayload[], overrides: Record<string, number | null>, fileName: string) => {
    const seq = ++previewSeq.current
    setDraft({ mode, parsedRows, overrides, fileName, preview: null, confirmPhoneUpdates: false, parsing: true })
    try {
      const res = await http.post<ApiResponses['POST /outsource/contacts/import/preview']>(
        '/outsource/contacts/import/preview',
        { mode, rows: parsedRows, personOverrides: personOverridesOf(overrides) },
      )
      if (seq === previewSeq.current) setDraft((curr) => ({ ...curr, preview: res.data, parsing: false }))
    } catch (err) {
      if (seq !== previewSeq.current) return
      setDraft((curr) => ({ ...curr, parsing: false }))
      reportRequestError(err, '导入预览失败')
    }
  }

  const pickFile = async (file: File) => {
    const seq = ++previewSeq.current
    setDraft({ ...draft, parsing: true, fileName: file.name, parsedRows: [], preview: null, overrides: {}, confirmPhoneUpdates: false })
    try {
      const parsed = await parseContactsWorkbook(file, columns)
      if (seq === previewSeq.current) await runPreview(draft.mode, parsed, {}, file.name)
    } catch (err) {
      if (seq !== previewSeq.current) return
      setDraft((curr) => ({ ...curr, parsing: false }))
      Message.error(err instanceof Error ? err.message : requestErrorMessage(err, '解析 Excel 失败'))
    }
  }

  const confirmImport = () => {
    if (!draft.preview || draft.parsing) return
    const { mode, parsedRows, overrides, confirmPhoneUpdates } = draft
    const previewVersion = draft.preview.previewVersion
    return runAction(async () => {
      const res = await http.post<ApiResponses['POST /outsource/contacts/import']>('/outsource/contacts/import', {
        mode, rows: parsedRows, personOverrides: personOverridesOf(overrides), confirmPhoneUpdates, previewVersion,
      }).catch((err: unknown) => {
        // 预览已过期：清掉预览，要求重新预览后再确认。
        if ((err as { response?: { status?: number } } | null)?.response?.status === 409) {
          setDraft((curr) => ({ ...curr, preview: null, confirmPhoneUpdates: false }))
        }
        throw err
      })
      onClose()
      const skipped = res.data.skipped > 0 ? `，跳过 ${res.data.skipped} 行` : ''
      Message.success(`导入成功：写入 ${res.data.inserted} 行，新建人员 ${res.data.createdPeople} 位，联动更新电话 ${res.data.updatedPhones} 位${skipped}`)
      await onChanged()
    })
  }

  const overwrite = draft.mode !== 'APPEND'
  const close = () => {
    if (saving) return
    ++previewSeq.current
    onClose()
  }
  const preview = draft.preview

  return (
    <Modal
      unmountOnExit
      visible
      style={{ width: 1120, maxWidth: 'calc(100vw - 32px)' }}
      title="Excel 导入对接联络表"
      onOk={() => {
        if (!overwrite || !preview) { void confirmImport(); return }
        Modal.confirm({
          title: draft.mode === 'REPLACE_ALL' ? '确认整表覆盖？' : '确认按分组覆盖？',
          content: `将覆盖 ${preview.replaceCount} 条现有记录，导入后无法恢复。`,
          okText: '确认覆盖',
          okButtonProps: { status: 'danger' },
          onOk: () => confirmImport(),
        })
      }}
      okText={overwrite ? '覆盖并导入' : '确认导入'}
      okButtonProps={{
        status: overwrite ? 'danger' : undefined,
        disabled: !preview
          || draft.parsing
          || preview.invalid > 0
          || preview.ready === 0
          || (preview.phoneChangeCount > 0 && !draft.confirmPhoneUpdates),
      }}
      onCancel={close}
      confirmLoading={saving}
    >
      <Space direction="vertical" style={{ width: '100%' }} size="medium">
        <Space wrap>
          <span>导入模式：</span>
          <Radio.Group
            value={draft.mode}
            disabled={draft.parsing || saving}
            onChange={(val) => {
              const nextMode = val as ImportMode
              if (draft.parsedRows.length > 0) void runPreview(nextMode, draft.parsedRows, draft.overrides, draft.fileName)
              else setDraft({ ...draft, mode: nextMode })
            }}
          >
            <Radio value="APPEND">末尾追加</Radio>
            {grid.groupColumn && <Radio value="REPLACE_GROUPS">{`按「${grid.groupColumn.title}」覆盖`}</Radio>}
            <Radio value="REPLACE_ALL">整表覆盖</Radio>
          </Radio.Group>
        </Space>

        <Space>
          <input
            ref={fileInput}
            type="file"
            aria-label="选择 Excel 文件"
            accept=".xlsx"
            style={{ display: 'none' }}
            onChange={(e) => {
              const file = e.target.files?.[0]
              if (file) void pickFile(file)
              e.target.value = ''
            }}
          />
          <Button icon={<IconUpload />} loading={draft.parsing} disabled={saving} onClick={() => fileInput.current?.click()}>
            选择 .xlsx 文件
          </Button>
          {draft.fileName && <span>{draft.fileName}</span>}
          {!preview && !draft.parsing && draft.parsedRows.length > 0 && (
            <Button onClick={() => void runPreview(draft.mode, draft.parsedRows, draft.overrides, draft.fileName)}>重新预览</Button>
          )}
        </Space>

        {preview && (
          <>
            <Space wrap>
              <Tag color="green">待写入：{preview.ready}</Tag>
              {overwrite && <Tag color="orange">待覆盖：{preview.replaceCount}</Tag>}
              <Tag color="gray">忽略范例：{preview.skipped - duplicateCount}</Tag>
              {duplicateCount > 0 && <Tag color="orange">重复跳过：{duplicateCount}</Tag>}
              <Tag color={preview.invalid > 0 ? 'red' : 'gray'}>异常：{preview.invalid}</Tag>
            </Space>

            <ResizableTable<ImportPreviewRow>
              tableId="outsource-contacts-import-preview"
              growKey="message"
              size="small"
              pagination={false}
              scroll={{ y: 200 }}
              rowKey="rowNumber"
              data={preview.rows}
              columns={[
                { title: '行号', dataIndex: 'rowNumber', width: 70 },
                {
                  title: '校验',
                  dataIndex: 'status',
                  width: 85,
                  render: (status: string) => {
                    const display = IMPORT_ROW_STATUS[status]
                    return <Tag color={display?.color ?? 'gray'}>{display?.label ?? status}</Tag>
                  },
                },
                { title: '分组值', dataIndex: 'groupValue', width: 110, render: (v) => v ?? '—' },
                ...contentColumns,
                { title: '可见范围', dataIndex: 'visibility', width: 140, render: (_, r) => r.vendorNames.length ? r.vendorNames.join('、') : (VISIBILITY_LABELS[r.visibility] ?? r.visibility) },
                { title: '说明', dataIndex: 'message', render: (m) => m ?? '校验通过' },
              ]}
            />

            {preview.peoplePlans.some((p) => p.action !== 'REUSE') && (
              <div style={{ maxHeight: 160, overflowY: 'auto', border: '1px solid var(--color-border-2)', padding: 8, borderRadius: 6 }}>
                <div style={{ fontWeight: 600, marginBottom: 6 }}>人员匹配与联动明细：</div>
                <Space direction="vertical" style={{ width: '100%' }}>
                  {preview.peoplePlans.filter((p) => p.action !== 'REUSE').map((p) => (
                    <Space key={p.matchKey} wrap>
                      <Tag color={p.action === 'CREATE' ? 'arcoblue' : 'orange'}>
                        {p.action === 'CREATE' ? '将新建人员' : '电话变更'}
                      </Tag>
                      <span>{p.name} ({p.existingPhone ? `${p.existingPhone} → ` : ''}{p.phone})</span>
                      {p.canMarkVendor && p.suggestedVendorId && p.action === 'CREATE' && (
                        <Checkbox
                          disabled={saving}
                          checked={draft.overrides[p.matchKey] === p.suggestedVendorId}
                          onChange={(checked) => {
                            const nextOverrides = { ...draft.overrides, [p.matchKey]: checked ? p.suggestedVendorId! : null }
                            void runPreview(draft.mode, draft.parsedRows, nextOverrides, draft.fileName)
                          }}
                        >
                          {`标记为【${p.suggestedVendorName}】外包联系人`}
                        </Checkbox>
                      )}
                    </Space>
                  ))}
                </Space>
              </div>
            )}

            {preview.phoneChangeCount > 0 && (
              <Alert
                type="warning"
                content={
                  <Checkbox
                    disabled={saving}
                    checked={draft.confirmPhoneUpdates}
                    onChange={(v) => setDraft({ ...draft, confirmPhoneUpdates: v })}
                  >
                    {`检测到 ${preview.phoneChangeCount} 位已有同名人员电话发生变化，勾选确认导入后将全局联动更新全表引用`}
                  </Checkbox>
                }
              />
            )}
          </>
        )}
      </Space>
    </Modal>
  )
}
