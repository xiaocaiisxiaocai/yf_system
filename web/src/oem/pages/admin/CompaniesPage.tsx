import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Button, Empty, Input, Message, Modal, Select, Space, Switch, Tabs, Typography } from '@arco-design/web-react'
import { DEFAULT_PAGE_SIZE } from '../../../components/tablePagination'
import { IconDoubleRight, IconPlus } from '@arco-design/web-react/icon'
import http from '../../../api/client'
import { fmtTime, type ApiResponses } from '../../../api/types'
import { useAuth } from '../../../store/auth'
import { OUTSOURCE_PERMISSIONS } from '../../../outsource/outsourceNavigation'
import { useClampPage } from '../../../hooks/useClampPage'
import { oemRequestError } from '../../api/requestError'
import type { Company, VendorAccount } from '../../api/types'
import { useCan, useOem } from '../../OemContext'
import ExcelImportDialog from '../../../components/ExcelImportDialog'
import { useLatestRequest, useLoadEffect } from '../../useLoadEffect'
import { useUrlNumber, useUrlOptional, useUrlString } from '../../../hooks/useUrlStates'
import '../../../styles/directory-workspace.css'
import './CompaniesPage.css'
import ToolbarMenuButton from '../../../components/ToolbarMenuButton'
import StatusTag from '../../../components/StatusTag'
import DirectoryPanel from './companies/DirectoryPanel'
import CompanyFormDialog from './companies/CompanyFormDialog'
import ContactSheetPanel from '../../../outsource/contactSheet/ContactSheetPanel'
import { confirmUnsavedLeave } from '../../../components/unsavedChanges'
import InternalRecipientsDrawer from './companies/InternalRecipientsDrawer'
import VendorListPanel from './companies/VendorListPanel'
import VendorOrderDialog from './companies/VendorOrderDialog'
import {
  exportAllAccounts, exportAllContacts, exportCompanies, importAccounts, importCompanies, importContacts,
  OEM_ACCOUNT_EXPORT_HEADERS, OEM_ACCOUNT_IMPORT_HEADERS, OEM_ACCOUNT_WORKBOOK,
  OEM_COMPANY_IMPORT_HEADERS, OEM_COMPANY_WORKBOOK,
  OEM_CONTACT_EXPORT_HEADERS, OEM_CONTACT_IMPORT_HEADERS, OEM_CONTACT_WORKBOOK,
  prepareAccountImport, prepareCompanyImport, prepareContactImport,
  type OemAccountImportPayload, type OemCompanyImportPayload, type OemContactImportPayload,
} from './companies/companyImportExport'

type ExportKind = 'companies' | 'accounts' | 'contacts'

const LIST_COLLAPSED_KEY = 'yf:oem-vendor-list-collapsed'
const readListCollapsed = () => { try { return localStorage.getItem(LIST_COLLAPSED_KEY) === '1' } catch { return false } }

export default function CompaniesPage() {
  const { api, permissions: grants } = useOem()
  const can = useCan()
  const [rows, setRows] = useState<Company[]>([])
  const [setupCompany, setSetupCompany] = useState<Company | null>(null)
  const [detailTab, setDetailTab] = useState<'sheet' | 'accounts'>('sheet')
  const [listCollapsed, setListCollapsed] = useState(readListCollapsed)
  const toggleList = (collapsed: boolean) => {
    setListCollapsed(collapsed)
    try { localStorage.setItem(LIST_COLLAPSED_KEY, collapsed ? '1' : '0') } catch { /* 偏好存不下也不影响使用 */ }
  }
  const [total, setTotal] = useState(0)
  const [page, setPage] = useUrlNumber('page', 1)
  const [pageSize, setPageSize] = useUrlNumber('pageSize', DEFAULT_PAGE_SIZE)
  const [status, setStatus] = useUrlOptional('status')
  const [keyword, setKeyword] = useUrlString('q')
  // 选中的厂商记在网址里（?vendor=），刷新后仍停在同一家。
  const [vendorRaw, setVendorRaw] = useUrlOptional('vendor')
  const vendorParam = Number(vendorRaw)
  const selectedCompanyId = Number.isSafeInteger(vendorParam) && vendorParam > 0 ? vendorParam : null
  // 弹窗各自持有草稿，这里只记「打开了什么」。
  const [formTarget, setFormTarget] = useState<{ company: Company | null } | null>(null)
  const [importOpen, setImportOpen] = useState(false)
  const [accountImportOpen, setAccountImportOpen] = useState(false)
  const [contactImportOpen, setContactImportOpen] = useState(false)
  const [recipientsOpen, setRecipientsOpen] = useState(false)
  const [orderOpen, setOrderOpen] = useState(false)
  const [exporting, setExporting] = useState<Record<ExportKind, boolean>>({ companies: false, accounts: false, contacts: false })
  const [accountsRefreshVersion, setAccountsRefreshVersion] = useState(0)
  const [contactsRefreshVersion, setContactsRefreshVersion] = useState(0)
  const [actionError, setActionError] = useState('')
  const [listLoading, setListLoading] = useState(can.viewCompanies)
  const [listError, setListError] = useState('')
  const deletingIdsRef = useRef(new Set<number>())
  const [deletingIds, setDeletingIds] = useState<ReadonlySet<number>>(new Set())
  const beginRequest = useLatestRequest()
  if (formTarget && !can.manageCompanies) setFormTarget(null)
  if (importOpen && !can.importCompanies) setImportOpen(false)
  if (accountImportOpen && !can.importAccounts) setAccountImportOpen(false)
  if (contactImportOpen && !can.importContacts) setContactImportOpen(false)
  if (recipientsOpen && !can.manageRecipients) setRecipientsOpen(false)
  if (orderOpen && !can.manageCompanies) setOrderOpen(false)

  const selectCompany = (id: number | null) => {
    setVendorRaw(id ? String(id) : undefined)
    setActionError('')
  }
  // 停用、启用、删除失败的红字只属于当时选中的那家厂商。
  const selectedCompany = rows.find((item) => item.id === selectedCompanyId) ?? rows[0] ?? null
  /** 用户换厂商：对接联络表还在编辑且有未保存的修改时先确认。 */
  const pickCompany = (id: number) => {
    if (id === selectedCompany?.id) return
    confirmUnsavedLeave(() => selectCompany(id))
  }

  // Arco renders static confirmations outside this page. Revoke their callbacks with the current scope.
  const companyConfirm = useRef<ReturnType<typeof Modal.confirm> | null>(null)
  useEffect(() => () => {
    companyConfirm.current?.close()
    companyConfirm.current = null
  }, [can.manageCompanies, can.deleteCompanies, selectedCompany?.id])

  const load = useCallback(async () => {
    if (!can.viewCompanies) return
    const isLatest = beginRequest()
    setListLoading(true)
    try {
      const result = await api.companies({ page, pageSize, keyword: keyword || undefined, status })
      if (!isLatest()) return
      setRows(result.list)
      setTotal(result.total)
      setListError('')
    } catch (error) {
      if (isLatest()) setListError(oemRequestError(error, '厂商列表加载失败，请重试'))
      throw error
    } finally {
      if (isLatest()) setListLoading(false)
    }
  }, [api, page, pageSize, keyword, status, can.viewCompanies, beginRequest])
  useLoadEffect(load)
  useClampPage(page, pageSize, setPage, listLoading || listError ? undefined : { total, pageSize })

  // 有外协邮箱的厂商：外发工令邮件只寄到这些邮箱；没有设定权限的账号看不到，也就不提示。
  const permissions = useAuth((state) => state.permissions)
  const canViewSheet = permissions.includes(OUTSOURCE_PERMISSIONS.contactView)
  const canManageSheet = permissions.includes(OUTSOURCE_PERMISSIONS.contactManage)
  const canSeeMailboxes = grants.has(OUTSOURCE_PERMISSIONS.settings) && grants.has(OUTSOURCE_PERMISSIONS.recipientSettings)
  const [mailboxVendors, setMailboxVendors] = useState<Map<number, Set<string>>>()
  const [mailRefresh, setMailRefresh] = useState(0)
  useEffect(() => {
    const controller = new AbortController()
    void Promise.resolve().then(async () => {
      if (controller.signal.aborted) return
      setMailboxVendors(undefined)
      if (!canSeeMailboxes) return
      const options = { signal: controller.signal }
      const [emails, vendors] = await Promise.all([
        http.get<ApiResponses['GET /outsource/settings/vendor-emails']>('/outsource/settings/vendor-emails', options),
        http.get<ApiResponses['GET /outsource/settings/vendors']>('/outsource/settings/vendors', options),
      ])
      if (controller.signal.aborted) return
      const byVendor = new Map(vendors.data.map(row => [row.id, new Set<string>()]))
      for (const row of emails.data) byVendor.get(row.vendorId)?.add(row.email.trim().toLowerCase())
      setMailboxVendors(byVendor)
    }).catch(() => undefined)
    return () => controller.abort()
  }, [canSeeMailboxes, mailRefresh])
  const problemsOf = (row: Company) => {
    if (row.status !== 'ACTIVE') return []
    const problems: string[] = []
    if (can.viewAccounts && row.accountCount !== undefined && (row.activeAccountCount ?? 0) === 0) problems.push('没有启用的账号，厂商无法登录门户')
    if (can.manageContacts && row.contactCount !== undefined && row.contactCount === 0) problems.push('没有联络人，收不到文件传递邮件')
    if (canSeeMailboxes && mailboxVendors?.get(row.id)?.size === 0) problems.push('没有外协邮箱，不能发送外发工令邮件')
    return problems
  }

  const runExport = async (kind: ExportKind, task: () => Promise<void>) => {
    if (exporting[kind]) return
    setExporting((current) => ({ ...current, [kind]: true }))
    try {
      await task()
    } finally {
      setExporting((current) => ({ ...current, [kind]: false }))
    }
  }

  // The server refuses disabling a vendor with in-flight transfers; keep its reason visible.
  const toggleCompanyStatus = async (company: Company) => {
    const disabling = company.status === 'ACTIVE'
    setActionError('')
    try {
      await api.setCompanyStatus(company.id, disabling ? 'DISABLED' : 'ACTIVE')
      Message.success(disabling ? '厂商已停用' : '厂商已启用')
    } catch (error) {
      setActionError(`${disabling ? '停用' : '启用'}失败：${oemRequestError(error, '操作失败，请稍后重试')}`)
      return
    }
    await load()
  }

  const toggleElectricalHandoff = async (company: Company, allow: boolean) => {
    setActionError('')
    try {
      await api.setCompanyElectricalHandoff(company.id, allow)
      Message.success(allow ? '已开启转迅得电控' : '已关闭转迅得电控')
    } catch (error) {
      setActionError(`设置转迅得电控失败：${oemRequestError(error, '操作失败，请稍后重试')}`)
      return
    }
    await load()
  }

  const removeCompany = async (company: Company) => {
    if (deletingIdsRef.current.has(company.id)) return
    const pending = new Set(deletingIdsRef.current).add(company.id)
    deletingIdsRef.current = pending
    setDeletingIds(pending)
    setActionError('')
    try {
      await api.deleteCompany(company.id)
    } catch (error) {
      setActionError(`删除失败：${oemRequestError(error, '无法删除该厂商，请稍后重试；如有业务历史请改为停用。')}`)
      return
    } finally {
      const remaining = new Set(deletingIdsRef.current)
      remaining.delete(company.id)
      deletingIdsRef.current = remaining
      setDeletingIds(remaining)
    }

    setRows((current) => current.filter((item) => item.id !== company.id))
    setTotal((current) => Math.max(0, current - 1))
    if (selectedCompanyId === company.id) selectCompany(null)
    Message.success('厂商已删除')
    if (rows.length === 1 && page > 1) {
      setPage(page - 1)
      return
    }
    try {
      await load()
    } catch {
      setActionError('厂商已删除，但列表刷新失败；请重新搜索或切换分页重试。')
    }
  }

  // Turning it off is confirmed; the vendor's open handoffs stay in place and only their column display changes.
  const confirmCloseElectricalHandoff = (company: Company) => {
    companyConfirm.current = Modal.confirm({
      title: `关闭“${company.name}”的转迅得电控`,
      content: '关闭后该厂商不能再发起转迅得电控，外发工令的该列将显示“-”。已转交的记录保留，确定关闭？',
      okText: '确定关闭',
      cancelText: '取消',
      okButtonProps: { status: 'danger' },
      onOk: () => toggleElectricalHandoff(company, false),
    })
  }

  const confirmToggleCompanyStatus = (company: Company) => {
    const disabling = company.status === 'ACTIVE'
    companyConfirm.current = Modal.confirm({
      title: disabling ? `停用厂商“${company.name}”` : `启用厂商“${company.name}”`,
      content: disabling ? '停用后该厂商所有账号将立即退出登录，确定？' : '确定启用该厂商？',
      okText: '确定',
      cancelText: '取消',
      okButtonProps: disabling ? { status: 'danger' } : undefined,
      onOk: () => toggleCompanyStatus(company),
    })
  }

  const confirmDeleteCompany = (company: Company) => {
    companyConfirm.current = Modal.confirm({
      title: `删除厂商“${company.name}”`,
      content: `确认永久删除“${company.name}”？请先删除关联账号。该厂商剩余的未发送记录也会一并删除。已有业务记录时，请停用厂商。`,
      okText: '确认删除',
      cancelText: '取消',
      okButtonProps: { status: 'danger' },
      onOk: () => removeCompany(company),
    })
  }

  const handleAccountCreated = useCallback(async (company: Company) => {
    setRows((current) => current.map((row) => row.id === company.id ? {
      ...row,
      accountCount: (row.accountCount ?? 0) + 1,
      activeAccountCount: (row.activeAccountCount ?? 0) + 1,
    } : row))
    await load()
  }, [load])

  const handleAccountStatusToggled = useCallback((company: Company, account: VendorAccount, nextStatus: 'ACTIVE' | 'DISABLED') => {
    if (account.status === nextStatus) return
    const delta = nextStatus === 'ACTIVE' ? 1 : -1
    setRows((current) => current.map((row) => row.id === company.id ? {
      ...row,
      activeAccountCount: Math.max(0, (row.activeAccountCount ?? 0) + delta),
    } : row))
  }, [])

  const handleAccountDeleted = useCallback(async (company: Company, account: VendorAccount) => {
    setRows((current) => current.map((row) => row.id === company.id ? {
      ...row,
      accountCount: Math.max(0, (row.accountCount ?? 0) - 1),
      activeAccountCount: Math.max(0, (row.activeAccountCount ?? 0) - (account.status === 'ACTIVE' ? 1 : 0)),
      accountNames: row.accountNames?.filter((name) => name !== account.employeeNo),
    } : row))
    await load()
  }, [load])

  const directory = (company: Company) => (
    <DirectoryPanel
      key={`${company.id}-${can.viewAccounts}-${can.manageAccounts}-${can.resetAccounts}-${can.statusAccounts}-${can.deleteAccounts}-${can.manageContacts}`}
      company={company}
      showAccounts={can.viewAccounts}
      showContacts={can.manageContacts}
      accountsRefreshVersion={accountsRefreshVersion}
      contactsRefreshVersion={contactsRefreshVersion}
      onAccountCreated={handleAccountCreated}
      onAccountStatusToggled={handleAccountStatusToggled}
      onAccountDeleted={handleAccountDeleted}
      vendorEmails={canSeeMailboxes ? mailboxVendors?.get(company.id) : undefined}
      onContactsChanged={(synced) => {
        if (synced) setMailRefresh(value => value + 1)
        void load().catch(() => undefined)
      }}
    />
  )
  const canSetup = can.manageCompanies && (can.manageAccounts || can.manageContacts)
  if (setupCompany && !canSetup) setSetupCompany(null)

  return (
    <>
      <div className="page-toolbar responsive-toolbar">
        <Space>
          <Input.Search allowClear placeholder="厂商名称" style={{ width: 260 }} defaultValue={keyword} onSearch={(value) => { setKeyword(value); setPage(1) }} onClear={() => { setKeyword(''); setPage(1) }} />
          <Select allowClear placeholder="全部状态" style={{ width: 110 }} value={status} onChange={(value) => { setStatus(value); setPage(1) }}>
            <Select.Option value="ACTIVE">启用</Select.Option><Select.Option value="DISABLED">停用</Select.Option>
          </Select>
        </Space>
        <Space wrap>
          <ToolbarMenuButton label="导入" items={[
            can.importCompanies && { key: 'companies', label: '导入厂商', onClick: () => setImportOpen(true) },
            can.importAccounts && { key: 'accounts', label: '导入账号', onClick: () => setAccountImportOpen(true) },
            can.importContacts && { key: 'contacts', label: '导入联络人', onClick: () => setContactImportOpen(true) },
          ]} />
          <ToolbarMenuButton label="导出" items={[
            can.exportCompanies && { key: 'companies', label: '导出厂商', loading: exporting.companies, onClick: () => void runExport('companies', () => exportCompanies(api, keyword, status)) },
            can.exportAccounts && { key: 'accounts', label: '导出账号', loading: exporting.accounts, onClick: () => void runExport('accounts', () => exportAllAccounts(api, keyword, status)) },
            can.exportContacts && { key: 'contacts', label: '导出联络人', loading: exporting.contacts, onClick: () => void runExport('contacts', () => exportAllContacts(api, keyword, status)) },
          ]} />
          {can.manageCompanies && <Button onClick={() => setOrderOpen(true)}>厂商排序</Button>}
          {can.manageRecipients && <Button onClick={() => setRecipientsOpen(true)}>可通知人员（全部厂商）</Button>}
          {can.manageCompanies && (
            <Button type="primary" icon={<IconPlus />} onClick={() => setFormTarget({ company: null })}>新增厂商</Button>
          )}
        </Space>
      </div>
      {actionError && <Typography.Text className="oem-delete-error" type="error" role="alert">{actionError}</Typography.Text>}
      {listError && (
        <Alert type="error" style={{ marginBottom: 12 }} content={`厂商列表加载失败：${listError}`}
          action={<Button size="small" loading={listLoading} onClick={() => void load().catch(() => undefined)}>重试</Button>} />
      )}

      <div className={`oem-directory-workspace${listCollapsed ? ' is-list-collapsed' : ''}`}>
        {!listCollapsed && <VendorListPanel
          onCollapse={() => toggleList(true)}
          rows={rows}
          total={total}
          page={page}
          pageSize={pageSize}
          loading={listLoading}
          selectedId={selectedCompany?.id}
          onSelect={pickCompany}
          problemsOf={problemsOf}
          onPageChange={(nextPage, nextSize) => { setPage(nextPage); setPageSize(nextSize) }}
        />}

        <div className="oem-detail-panel">
          {!selectedCompany ? (
            <div className="oem-detail-empty">
              <Empty description={listLoading ? '正在加载厂商…' : '暂无厂商'} />
            </div>
          ) : (
            <>
              <section className="oem-company-summary" aria-label="厂商信息">
                <div className="oem-company-summary-main">
                  <div className="oem-company-summary-head">
                    {listCollapsed && (
                      <Button size="mini" type="outline" icon={<IconDoubleRight />} aria-label="展开厂商列表" onClick={() => toggleList(false)}>厂商列表</Button>
                    )}
                    <h2 className="oem-company-summary-name">{selectedCompany.name}</h2>
                    <StatusTag status={selectedCompany.status} />
                    {listCollapsed && rows.length > 1 && (
                      <Select size="small" aria-label="切换厂商" placeholder="切换厂商" style={{ width: 200 }} value={undefined}
                        onChange={(id: number) => pickCompany(id)}>
                        {rows.filter((row) => row.id !== selectedCompany.id).map((row) => <Select.Option key={row.id} value={row.id}>{row.name}</Select.Option>)}
                      </Select>
                    )}
                  </div>
                  <div className="oem-company-summary-meta">
                    <span>创建时间：{fmtTime(selectedCompany.createdAt)}</span>
                    {selectedCompany.remark && <span className="oem-company-summary-remark">备注：{selectedCompany.remark}</span>}
                    <span className="oem-company-summary-switch">
                      转迅得电控
                      <Switch size="small" aria-label="转迅得电控" checked={selectedCompany.allowElectricalHandoff}
                        disabled={!can.manageCompanies || (!selectedCompany.allowElectricalHandoff && selectedCompany.status !== 'ACTIVE')}
                        onChange={(checked) => (checked ? void toggleElectricalHandoff(selectedCompany, true) : confirmCloseElectricalHandoff(selectedCompany))} />
                    </span>
                  </div>
                </div>
                {can.manageCompanies && (
                  <Space size={8} wrap className="oem-company-summary-actions">
                    <Button size="small" onClick={() => setFormTarget({ company: selectedCompany })}>编辑</Button>
                    <Button
                      size="small"
                      status={selectedCompany.status === 'ACTIVE' ? 'danger' : 'success'}
                      onClick={() => confirmToggleCompanyStatus(selectedCompany)}
                    >
                      {selectedCompany.status === 'ACTIVE' ? '停用' : '启用'}
                    </Button>
                    {can.deleteCompanies && (
                      <Button
                        size="small"
                        status="danger"
                        loading={deletingIds.has(selectedCompany.id)}
                        disabled={deletingIds.has(selectedCompany.id)}
                        onClick={() => confirmDeleteCompany(selectedCompany)}
                      >
                        删除
                      </Button>
                    )}
                  </Space>
                )}
              </section>

              {(() => {
                const showDirectory = can.viewAccounts || can.manageContacts
                // 两块都有权限时用页签分开：联络表是最常用的，默认显示；只有一块时不出页签。
                const tab = showDirectory && canViewSheet ? detailTab : canViewSheet ? 'sheet' : 'accounts'
                return (
                  <>
                    {showDirectory && canViewSheet && (
                      <Tabs className="oem-detail-tabs" activeTab={tab} onChange={(key) => setDetailTab(key as 'sheet' | 'accounts')}>
                        <Tabs.TabPane key="sheet" title="对接联络表" />
                        <Tabs.TabPane key="accounts" title="账号与联络人" />
                      </Tabs>
                    )}
                    {showDirectory && (
                      <div hidden={tab !== 'accounts'} className="oem-detail-pane">
                        {!setupCompany && directory(selectedCompany)}
                      </div>
                    )}
                    {canViewSheet && (
                      <div hidden={tab !== 'sheet'} className="oem-detail-pane">
                        <ContactSheetPanel
                          key={`sheet-${selectedCompany.id}-${canManageSheet}`}
                          vendorId={selectedCompany.id}
                          vendorName={selectedCompany.name}
                          canManage={canManageSheet}
                          embedded={showDirectory}
                        />
                      </div>
                    )}
                  </>
                )
              })()}
            </>
          )}
        </div>
      </div>

      {can.importCompanies && <ExcelImportDialog<OemCompanyImportPayload>
        visible={importOpen}
        title="导入 ODM/OEMA 厂商资料"
        templateName="ODM-OEMA厂商导入模板.xlsx"
        requiredHeaders={OEM_COMPANY_IMPORT_HEADERS}
        optionalHeaders={['状态', '账号数', '启用账号数', '联络人']}
        templateSheets={OEM_COMPANY_WORKBOOK}
        maxRows={500}
        prepare={(sourceRows) => prepareCompanyImport(api, sourceRows)}
        commit={(imported) => importCompanies(api, imported)}
        onImported={() => void load()}
        onClose={() => setImportOpen(false)}
      />}
      {can.importAccounts && <ExcelImportDialog<OemAccountImportPayload>
        visible={accountImportOpen}
        title="导入 ODM/OEMA 厂商账号"
        templateName="ODM-OEMA账号导入模板.xlsx"
        requiredHeaders={OEM_ACCOUNT_IMPORT_HEADERS}
        optionalHeaders={OEM_ACCOUNT_EXPORT_HEADERS}
        templateSheets={OEM_ACCOUNT_WORKBOOK}
        maxRows={100}
        prepare={(sourceRows) => prepareAccountImport(api, sourceRows)}
        commit={(imported) => importAccounts(api, imported)}
        onImported={() => { setAccountsRefreshVersion((version) => version + 1); void load().catch(() => undefined) }}
        onClose={() => setAccountImportOpen(false)}
      />}
      {can.importContacts && <ExcelImportDialog<OemContactImportPayload>
        visible={contactImportOpen}
        title="导入 ODM/OEMA 厂商联络人"
        templateName="ODM-OEMA联络人导入模板.xlsx"
        requiredHeaders={OEM_CONTACT_IMPORT_HEADERS}
        optionalHeaders={OEM_CONTACT_EXPORT_HEADERS}
        templateSheets={OEM_CONTACT_WORKBOOK}
        maxRows={100}
        prepare={(sourceRows) => prepareContactImport(api, sourceRows)}
        commit={(imported) => importContacts(api, imported)}
        onImported={() => { setContactsRefreshVersion((version) => version + 1); void load().catch(() => undefined) }}
        onClose={() => setContactImportOpen(false)}
      />}
      {setupCompany && canSetup && (
        <Modal visible title={`账号与联络人 · ${setupCompany.name}`} footer={null} unmountOnExit
          style={{ width: 'min(1280px, 96vw)' }} onCancel={() => setSetupCompany(null)}>
          {directory(setupCompany)}
        </Modal>
      )}
      {formTarget && (
        <CompanyFormDialog
          company={formTarget.company}
          onClose={() => setFormTarget(null)}
          onSaved={async created => {
            if (created) {
              selectCompany(created.id)
              setMailRefresh(value => value + 1)
              if (canSetup) {
                setDetailTab('accounts')
                setSetupCompany(created)
              }
            }
            await load()
          }}
        />
      )}
      {can.manageRecipients && <InternalRecipientsDrawer open={recipientsOpen} onClose={() => setRecipientsOpen(false)} />}
      {orderOpen && <VendorOrderDialog onClose={() => setOrderOpen(false)}
        onSaved={() => { setOrderOpen(false); Message.success('厂商顺序已保存'); void load().catch(() => undefined) }} />}
    </>
  )
}
