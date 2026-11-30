import { useMemo, useRef, useState } from 'react'
import { Button, Card, Empty, Input, Message, Radio, Select, Space, Spin } from '@arco-design/web-react'
import { IconDownload, IconPlus, IconSearch, IconSettings, IconUpload } from '@arco-design/web-react/icon'
import http from '../../api/client'
import { reportRequestError } from '../../api/requestError'
import type { ApiResponses } from '../../api/types'
import LoadError from '../../components/LoadError'
import { saveBlob } from '../../utils/saveBlob'
import { buildMergedContactGrid, getDistinctGroups } from '../contactsMerge'
import CellEditDialog from './contacts/CellEditDialog'
import ColumnsManager from './contacts/ColumnsManager'
import ContactsMatrix from './contacts/ContactsMatrix'
import ImportDialog from './contacts/ImportDialog'
import { QuickPhoneDialog } from './contacts/PersonDialogs'
import { useActionRunner, type ContactColumn, type ContactRow } from './contacts/shared'
import { useContactsData } from './contacts/useContactsData'
import VisibilityDialog from './contacts/VisibilityDialog'
import './OutsourceContactsPage.css'

export default function OutsourceContactsPage() {
  const { matrix, peopleData, loading, error, reload } = useContactsData()
  const { saving, runAction } = useActionRunner()
  const [exporting, setExporting] = useState(false)
  const [downloadingTemplate, setDownloadingTemplate] = useState(false)

  // 筛选与选择
  const [groupFilter, setGroupFilter] = useState('ALL')
  const [keyword, setKeyword] = useState('')
  const [vendorPreviewId, setVendorPreviewId] = useState<number | undefined>(undefined)
  const [selectedRowIds, setSelectedRowIds] = useState<number[]>([])
  const [pulsedPersonId, setPulsedPersonId] = useState<number | null>(null)
  const pulseTimer = useRef<number | undefined>(undefined)

  // 弹窗：每个弹窗自带草稿，这里只记「打开了什么」
  const [columnsOpen, setColumnsOpen] = useState(false)
  const [cellTarget, setCellTarget] = useState<{ column: ContactColumn; rowIds: number[] } | null>(null)
  const [visibilityRowIds, setVisibilityRowIds] = useState<number[] | null>(null)
  const [phonePersonId, setPhonePersonId] = useState<number | null>(null)
  const [importOpen, setImportOpen] = useState(false)

  const columns = useMemo(() => matrix?.columns ?? [], [matrix?.columns])
  const allRows = useMemo(() => matrix?.rows ?? [], [matrix?.rows])
  const vendors = useMemo(() => matrix?.vendors ?? [], [matrix?.vendors])
  const allPeople = useMemo(() => peopleData?.people ?? [], [peopleData?.people])
  const canManage = matrix?.canManage ?? false
  const canConfigureColumns = matrix?.canConfigureColumns ?? false

  const vendorNamesById = useMemo(() => new Map(vendors.map((v) => [v.id, v.name])), [vendors])
  const rowById = useMemo(() => new Map(allRows.map((r) => [r.id, r])), [allRows])
  const groups = useMemo(() => getDistinctGroups(allRows, columns), [allRows, columns])
  const activeGroup = groupFilter !== 'ALL' && groups.includes(groupFilter) ? groupFilter : 'ALL'

  const previewFilteredRows = useMemo(() => {
    if (!vendorPreviewId) return allRows
    return allRows.filter((r) => r.visibility === 'ALL_VENDORS'
      || (r.visibility === 'SPECIFIC_VENDORS' && r.vendorIds.includes(vendorPreviewId)))
  }, [allRows, vendorPreviewId])

  const grid = useMemo(
    () => buildMergedContactGrid<ContactRow, ContactColumn>(columns, previewFilteredRows, {
      groupFilter: activeGroup,
      keyword,
      vendorNamesById,
    }),
    [columns, previewFilteredRows, activeGroup, keyword, vendorNamesById],
  )

  /** 弹窗保存后：重新加载总表，并让被改动的人员单元格闪一下。 */
  const onChanged = async (pulsePersonId?: number) => {
    await reload()
    if (pulsePersonId === undefined) return
    setPulsedPersonId(pulsePersonId)
    window.clearTimeout(pulseTimer.current)
    pulseTimer.current = window.setTimeout(() => setPulsedPersonId((curr) => (curr === pulsePersonId ? null : curr)), 2200)
  }

  // ---- 导出 / 模板 ----
  const handleExport = async () => {
    if (exporting || columns.length === 0) return
    setExporting(true)
    try {
      const res = await http.get<ApiResponses['GET /outsource/contacts/export']>('/outsource/contacts/export', {
        params: {
          group: activeGroup !== 'ALL' ? activeGroup : undefined,
          keyword: keyword.trim() || undefined,
          vendorId: vendorPreviewId,
        },
        responseType: 'blob',
        timeout: 0,
      })
      const day = new Date().toLocaleDateString('sv-SE', { timeZone: 'Asia/Shanghai' }).replaceAll('-', '')
      saveBlob(res.data, `对接联络表_${day}.xlsx`)
    } catch (err) {
      reportRequestError(err, '导出失败')
    } finally {
      setExporting(false)
    }
  }

  const handleDownloadTemplate = async () => {
    if (downloadingTemplate) return
    setDownloadingTemplate(true)
    try {
      const res = await http.get<ApiResponses['GET /outsource/contacts/template']>('/outsource/contacts/template', {
        responseType: 'blob',
        timeout: 0,
      })
      saveBlob(res.data, '对接联络表导入模板.xlsx')
    } catch (err) {
      reportRequestError(err, '下载模板失败')
    } finally {
      setDownloadingTemplate(false)
    }
  }

  // ---- 行操作 ----
  const handleAddRow = () => runAction(async () => {
    await http.post<ApiResponses['POST /outsource/contacts/rows']>('/outsource/contacts/rows', {})
    Message.success('已新增一行（默认仅内部可见）')
    await reload()
  })

  const handleDuplicateRow = (rowId: number) => runAction(async () => {
    await http.post<ApiResponses['POST /outsource/contacts/rows/{id}/duplicate']>(`/outsource/contacts/rows/${rowId}/duplicate`, {})
    Message.success('已在下方复制一行')
    await reload()
  })

  const handleMoveRow = (rowId: number, dir: -1 | 1) => runAction(async () => {
    const idx = allRows.findIndex((r) => r.id === rowId)
    const target = idx + dir
    if (idx < 0 || target < 0 || target >= allRows.length) return
    const nextIds = allRows.map((r) => r.id)
    ;[nextIds[idx], nextIds[target]] = [nextIds[target], nextIds[idx]]
    await http.put<ApiResponses['PUT /outsource/contacts/rows/order']>('/outsource/contacts/rows/order', { rowIds: nextIds })
    await reload()
  })

  const handleDeleteRow = (row: ContactRow) => runAction(async () => {
    await http.delete<ApiResponses['DELETE /outsource/contacts/rows/{id}']>(`/outsource/contacts/rows/${row.id}`, {
      params: { expectedVersion: row.version },
    })
    setSelectedRowIds((prev) => prev.filter((id) => id !== row.id))
    Message.success('已删除该行')
    await reload()
  })

  const openCellEdit = (column: ContactColumn, rowIds: number[]) => {
    if (canManage && rowIds.length > 0 && rowById.has(rowIds[0])) setCellTarget({ column, rowIds })
  }
  const openVisibility = (rowIds: number[]) => {
    if (canManage && rowIds.length > 0) setVisibilityRowIds(rowIds)
  }
  const openQuickPhone = (personId: number) => {
    if (canManage && allPeople.some((p) => p.id === personId)) setPhonePersonId(personId)
  }
  const phonePerson = phonePersonId === null ? undefined : allPeople.find((p) => p.id === phonePersonId)

  return (
    <Card className="page-card page-card--table contacts-page">
      <div className="page-heading"><h1>对接联络总表</h1></div>

      {loading ? (
        <div style={{ padding: 48, textAlign: 'center' }}><Spin /></div>
      ) : error ? (
        <LoadError message="对接联络表加载失败" onRetry={() => void reload()} />
      ) : (
        <>
          <div className="contacts-toolbar">
            <Space wrap>
              {groups.length > 0 && (
                <Radio.Group type="button" value={activeGroup} onChange={(val) => setGroupFilter(String(val))}>
                  <Radio value="ALL">全部 ({previewFilteredRows.length})</Radio>
                  {groups.map((g) => (
                    <Radio key={g} value={g}>{g}</Radio>
                  ))}
                </Radio.Group>
              )}
              <Input
                allowClear
                prefix={<IconSearch />}
                placeholder="姓名、电话、内容或厂商"
                style={{ width: 260 }}
                value={keyword}
                onChange={(val) => setKeyword(val)}
              />
              <Select
                allowClear
                placeholder="按外包厂商筛选预览"
                style={{ width: 190 }}
                value={vendorPreviewId}
                onChange={(val) => setVendorPreviewId(val as number | undefined)}
              >
                {vendors.map((v) => (
                  <Select.Option key={v.id} value={v.id}>{v.name}</Select.Option>
                ))}
              </Select>
            </Space>

            <Space wrap>
              {canManage && selectedRowIds.length > 0 && (
                <Button type="primary" onClick={() => openVisibility(selectedRowIds)}>
                  批量设置给谁看 ({selectedRowIds.length})
                </Button>
              )}
              <Button icon={<IconDownload />} loading={exporting} disabled={columns.length === 0} onClick={() => void handleExport()}>
                导出 Excel
              </Button>
              {canManage && (
                <>
                  <Button icon={<IconDownload />} loading={downloadingTemplate} disabled={columns.length === 0} onClick={() => void handleDownloadTemplate()}>下载模板</Button>
                  <Button icon={<IconUpload />} disabled={columns.length === 0} onClick={() => setImportOpen(true)}>
                    Excel 导入
                  </Button>
                  <Button type="primary" icon={<IconPlus />} disabled={columns.length === 0} loading={saving} onClick={() => void handleAddRow()}>
                    新增一行
                  </Button>
                </>
              )}
              {canConfigureColumns && (
                <Button type={columns.length === 0 ? 'primary' : 'secondary'} icon={<IconSettings />} onClick={() => setColumnsOpen(true)}>
                  管理列
                </Button>
              )}
            </Space>
          </div>

          {columns.length === 0 ? (
            <div style={{ padding: '48px 0', textAlign: 'center' }}>
              <Empty description={canConfigureColumns ? '配置列后即可按模板导入 Excel' : '管理员尚未配置联络表结构'} />
              {canConfigureColumns && (
                <div style={{ marginTop: 12 }}>
                  <Button type="primary" icon={<IconSettings />} onClick={() => setColumnsOpen(true)}>
                    立即配置列
                  </Button>
                </div>
              )}
            </div>
          ) : grid.rows.length === 0 ? (
            <Empty description="当前条件下暂无联络记录" style={{ padding: '40px 0' }} />
          ) : (
            <ContactsMatrix
              grid={grid}
              allRows={allRows}
              canManage={canManage}
              activeGroup={activeGroup}
              vendorNamesById={vendorNamesById}
              pulsedPersonId={pulsedPersonId}
              selectedRowIds={selectedRowIds}
              setSelectedRowIds={setSelectedRowIds}
              onEditCell={openCellEdit}
              onEditVisibility={openVisibility}
              onQuickPhone={openQuickPhone}
              onDuplicate={(rowId) => void handleDuplicateRow(rowId)}
              onMove={(rowId, dir) => void handleMoveRow(rowId, dir)}
              onDelete={(row) => void handleDeleteRow(row)}
            />
          )}
        </>
      )}

      <ColumnsManager
        open={columnsOpen}
        columns={columns}
        saving={saving}
        runAction={runAction}
        onClose={() => setColumnsOpen(false)}
        reload={reload}
      />

      {cellTarget && (
        <CellEditDialog
          column={cellTarget.column}
          rowIds={cellTarget.rowIds}
          rowById={rowById}
          allPeople={allPeople}
          groups={groups}
          vendors={vendors}
          saving={saving}
          runAction={runAction}
          onClose={() => setCellTarget(null)}
          onChanged={onChanged}
        />
      )}

      {visibilityRowIds && (
        <VisibilityDialog
          rowIds={visibilityRowIds}
          rowById={rowById}
          vendors={vendors}
          saving={saving}
          runAction={runAction}
          onClose={() => setVisibilityRowIds(null)}
          onChanged={async () => { setSelectedRowIds([]); await onChanged() }}
        />
      )}

      {phonePerson && (
        <QuickPhoneDialog
          person={phonePerson}
          saving={saving}
          runAction={runAction}
          onClose={() => setPhonePersonId(null)}
          onChanged={onChanged}
        />
      )}

      {importOpen && (
        <ImportDialog
          columns={columns}
          grid={grid}
          saving={saving}
          runAction={runAction}
          onClose={() => setImportOpen(false)}
          onChanged={onChanged}
        />
      )}
    </Card>
  )
}
