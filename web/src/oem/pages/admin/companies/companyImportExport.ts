import { Message } from '@arco-design/web-react'
import type { OemApi } from '../../../api/OemApi'
import { reportRequestError } from '../../../api/requestError'
import type { Company, CompanyContact, VendorAccount } from '../../../api/types'
import type { ImportBatchOutcome, ImportPreviewRow, PreparedImport } from '../../../../components/ExcelImportDialog'
import { downloadExcelWorkbook, type ExcelImportRow, type ExcelWorkbookSheet } from '../../../../utils/excelWorkbook'
import { ACCOUNT_NAME_MESSAGE, isValidAccountName } from '../../../../utils/accountName'
import { validateInitialPassword } from '../../../../utils/password'

export const OEM_COMPANY_IMPORT_HEADERS = ['厂商名称', '备注'] as const
export const OEM_COMPANY_WORKBOOK: ExcelWorkbookSheet[] = [
  { name: '数据', headers: OEM_COMPANY_IMPORT_HEADERS, rows: [['示例厂商', '示例备注']] },
  { name: '说明', headers: ['说明'], rows: [
    ['本模板仅新增 ODM/OEMA 厂商资料；已存在的厂商名称会跳过，不覆盖现有资料。'],
    ['“状态”、账号数和联络人数为只读信息，不参与导入。新建厂商默认为启用。'],
  ] },
]
export const OEM_ACCOUNT_IMPORT_HEADERS = ['厂商名称', '账号', '初始密码'] as const
export const OEM_ACCOUNT_EXPORT_HEADERS = ['厂商名称', '账号', '状态', '最近登录'] as const
export const OEM_ACCOUNT_WORKBOOK: ExcelWorkbookSheet[] = [
  { name: '数据', headers: OEM_ACCOUNT_IMPORT_HEADERS, rows: [['示例厂商', 'demo001', 'T7!kmQ4n']] },
  { name: '说明', headers: ['说明'], rows: [
    ['一行一个账号；同一厂商有多个账号时，重复填写厂商名称。'],
    ['厂商必须已存在，名称须与系统中的厂商名称一致。'],
    ['只新增账号，已存在的账号会跳过。初始密码为 5–20 个字符，新账号首次登录须修改密码。'],
  ] },
]
export const OEM_CONTACT_IMPORT_HEADERS = ['厂商名称', '联络人姓名', '邮箱', '排序'] as const
export const OEM_CONTACT_EXPORT_HEADERS = ['状态'] as const
export const OEM_CONTACT_WORKBOOK: ExcelWorkbookSheet[] = [
  { name: '数据', headers: OEM_CONTACT_IMPORT_HEADERS, rows: [['示例厂商', '示例联络人', 'example@example.com', '1']] },
  { name: '说明', headers: ['说明'], rows: [
    ['一行一个联络人；同一厂商有多个联络人时，重复填写厂商名称。'],
    ['厂商必须已存在，名称须与系统中的厂商名称一致。'],
    ['只新增联络人；同一厂商有多位联络人时重复填写厂商名称。邮箱用于厂商邮件通知。'],
  ] },
]

export interface OemCompanyImportPayload {
  rowNumber: number
  name: string
  remark: string
}
export interface OemAccountImportPayload {
  rowNumber: number
  companyId: number
  companyName: string
  employeeNo: string
  initialPassword: string
}
export interface OemContactImportPayload {
  rowNumber: number
  companyId: number
  companyName: string
  name: string
  email: string
  sortNo: number
}

/** 逐页取回全部厂商（导入校验与导出共用）。 */
export async function fetchAllCompanies(api: OemApi, search?: string, filterStatus?: string): Promise<Company[]> {
  const pageSize = 100
  const first = await api.companies({ page: 1, pageSize, keyword: search || undefined, status: filterStatus })
  const all = [...first.list]
  const pages = Math.ceil(first.total / pageSize)
  for (let current = 2; current <= pages; current++) {
    const result = await api.companies({ page: current, pageSize, keyword: search || undefined, status: filterStatus })
    all.push(...result.list)
  }
  return all
}

async function fetchAllCompanyAccounts(api: OemApi, companies: readonly Company[]) {
  const output: Array<{ company: Company; account: VendorAccount }> = []
  for (const company of companies) {
    const accounts = await api.accounts(company.id)
    output.push(...accounts.map(account => ({ company, account })))
  }
  return output
}

async function fetchAllCompanyContacts(api: OemApi, companies: readonly Company[]) {
  const output: Array<{ company: Company; contact: CompanyContact }> = []
  for (const company of companies) {
    const contacts = await api.contacts(company.id)
    output.push(...contacts.map(contact => ({ company, contact })))
  }
  return output
}

/** 账号/联络人导入按厂商分组逐个提交，再合并成一份结果。 */
async function importByCompany<T extends { companyId: number }>(
  rows: T[],
  send: (companyId: number, group: Array<Omit<T, 'companyId'>>) => Promise<unknown>,
): Promise<ImportBatchOutcome> {
  const grouped = new Map<number, T[]>()
  rows.forEach(row => grouped.set(row.companyId, [...(grouped.get(row.companyId) ?? []), row]))
  const outcomes: ImportBatchOutcome[] = []
  for (const [companyId, group] of grouped) {
    outcomes.push(await send(companyId, group.map(({ companyId: _companyId, ...row }) => row)) as ImportBatchOutcome)
  }
  return {
    created: outcomes.reduce((sum, result) => sum + result.created, 0),
    skipped: outcomes.reduce((sum, result) => sum + result.skipped, 0),
    failed: outcomes.reduce((sum, result) => sum + result.failed, 0),
    rows: outcomes.flatMap(result => result.rows),
  }
}

// ---- 厂商 ----
export async function prepareCompanyImport(api: OemApi, sourceRows: ExcelImportRow[]): Promise<PreparedImport<OemCompanyImportPayload>> {
  const existing = new Set((await fetchAllCompanies(api)).map(company => company.name.trim().toLowerCase()))
  const sourceCounts = new Map<string, number>()
  for (const row of sourceRows) {
    const name = row.values['厂商名称']?.trim().toLowerCase() ?? ''
    if (name) sourceCounts.set(name, (sourceCounts.get(name) ?? 0) + 1)
  }
  const payload: OemCompanyImportPayload[] = []
  const preview: ImportPreviewRow[] = sourceRows.map(row => {
    const name = row.values['厂商名称']?.trim() ?? ''
    const remark = row.values['备注']?.trim() ?? ''
    const key = name || `第 ${row.rowNumber} 行`
    const detail = remark
    const normalizedName = name.toLowerCase()
    if (normalizedName && (sourceCounts.get(normalizedName) ?? 0) > 1)
      return { rowNumber: row.rowNumber, key, detail, status: 'SKIPPED', message: '文件内厂商名称重复，本重复组未导入' }
    if (name && existing.has(normalizedName))
      return { rowNumber: row.rowNumber, key, detail, status: 'SKIPPED', message: '厂商名称已存在，不会覆盖现有资料' }
    if (!name || Array.from(name).length > 128)
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '厂商名称不能为空且不能超过 128 个字符' }
    if (Array.from(remark).length > 512)
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '备注超过长度限制' }
    payload.push({ rowNumber: row.rowNumber, name, remark })
    return { rowNumber: row.rowNumber, key, detail, status: 'READY' }
  })
  return { payload, preview }
}

export const importCompanies = (api: OemApi, rows: OemCompanyImportPayload[]) =>
  api.importCompanies(rows) as Promise<ImportBatchOutcome>

export async function exportCompanies(api: OemApi, keyword: string, status: string | undefined) {
  try {
    const all = await fetchAllCompanies(api, keyword, status)
    const rows = all.map(company => [
      company.name,
      company.remark ?? '', company.status, String(company.accountCount ?? 0), String(company.activeAccountCount ?? 0), String(company.contactCount ?? 0),
    ])
    await downloadExcelWorkbook('ODM-OEMA厂商.xlsx', [
      { name: '数据', headers: [...OEM_COMPANY_IMPORT_HEADERS, '状态', '账号数', '启用账号数', '联络人'], rows },
      ...OEM_COMPANY_WORKBOOK.slice(1),
    ])
    Message.success(`已导出 ${rows.length} 家厂商`)
  } catch (error) {
    reportRequestError(error, '厂商导出失败，请稍后重试')
  }
}

// ---- 账号 ----
export async function prepareAccountImport(api: OemApi, sourceRows: ExcelImportRow[]): Promise<PreparedImport<OemAccountImportPayload>> {
  const companies = await fetchAllCompanies(api)
  const companiesByName = new Map(companies.map(company => [company.name.trim().toLowerCase(), company]))
  const existing = new Set((await fetchAllCompanyAccounts(api, companies)).map(({ account }) => account.employeeNo.trim().toUpperCase()))
  const sourceCounts = new Map<string, number>()
  for (const row of sourceRows) {
    const employeeNo = row.values['账号']?.trim().toUpperCase() ?? ''
    if (employeeNo) sourceCounts.set(employeeNo, (sourceCounts.get(employeeNo) ?? 0) + 1)
  }
  const payload: OemAccountImportPayload[] = []
  const preview: ImportPreviewRow[] = sourceRows.map(row => {
    const companyName = row.values['厂商名称']?.trim() ?? ''
    const company = companiesByName.get(companyName.toLowerCase())
    const employeeNo = row.values['账号']?.trim() ?? ''
    const initialPassword = row.values['初始密码'] ?? ''
    const key = employeeNo || `第 ${row.rowNumber} 行`
    const detail = companyName
    if (!company) return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: 'ODM/OEMA 厂商不存在，请先建立厂商资料' }
    if (company.status !== 'ACTIVE') return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '厂商已停用，不能新增账号' }
    if (employeeNo && (sourceCounts.get(employeeNo.toUpperCase()) ?? 0) > 1)
      return { rowNumber: row.rowNumber, key, detail, status: 'SKIPPED', message: '文件内账号重复，本重复组未导入' }
    if (employeeNo && existing.has(employeeNo.toUpperCase()))
      return { rowNumber: row.rowNumber, key, detail, status: 'SKIPPED', message: '登录账号已存在，不会覆盖现有资料' }
    if (!employeeNo || !isValidAccountName(employeeNo))
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: ACCOUNT_NAME_MESSAGE }
    if (row.numericCells.has('账号'))
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '账号列请设置为文本格式，以保留前导零' }
    const passwordError = validateInitialPassword(initialPassword)
    if (passwordError)
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: passwordError }
    payload.push({ rowNumber: row.rowNumber, companyId: company.id, companyName, employeeNo, initialPassword })
    return { rowNumber: row.rowNumber, key, detail, status: 'READY' }
  })
  return { payload, preview }
}

export const importAccounts = (api: OemApi, rows: OemAccountImportPayload[]) =>
  importByCompany(rows, (companyId, group) => api.importAccounts(companyId, group))

export async function exportAllAccounts(api: OemApi, keyword: string, status: string | undefined) {
  try {
    const all = await fetchAllCompanies(api, keyword, status)
    const data: string[][] = []
    for (const company of all) {
      const accounts = await api.accounts(company.id)
      data.push(...accounts.map(account => [company.name, account.employeeNo, account.status, account.lastLoginAt ?? '']))
    }
    await downloadExcelWorkbook('ODM-OEMA账号.xlsx', [
      { name: '数据', headers: [...OEM_ACCOUNT_EXPORT_HEADERS], rows: data },
    ])
    Message.success(`已导出 ${data.length} 个账号；导出文件不含密码`)
  } catch (error) {
    reportRequestError(error, 'ODM/OEMA账号导出失败')
  }
}

// ---- 联络人 ----
export async function prepareContactImport(api: OemApi, sourceRows: ExcelImportRow[]): Promise<PreparedImport<OemContactImportPayload>> {
  const companies = await fetchAllCompanies(api)
  const companiesByName = new Map(companies.map(company => [company.name.trim().toLowerCase(), company]))
  const existing = new Set((await fetchAllCompanyContacts(api, companies)).map(({ company, contact }) =>
    `${company.id}:${contact.name.trim().toLowerCase()}`))
  const counts = new Map<string, number>()
  for (const row of sourceRows) {
    const company = companiesByName.get((row.values['厂商名称']?.trim() ?? '').toLowerCase())
    const name = row.values['联络人姓名']?.trim().toLowerCase() ?? ''
    if (company && name) {
      const key = `${company.id}:${name}`
      counts.set(key, (counts.get(key) ?? 0) + 1)
    }
  }
  const payload: OemContactImportPayload[] = []
  const preview: ImportPreviewRow[] = sourceRows.map(row => {
    const companyName = row.values['厂商名称']?.trim() ?? ''
    const company = companiesByName.get(companyName.toLowerCase())
    const name = row.values['联络人姓名']?.trim() ?? ''
    const email = row.values['邮箱']?.trim() ?? ''
    const sortText = row.values['排序']?.trim() ?? ''
    const key = name || `第 ${row.rowNumber} 行`
    const detail = [companyName, email].filter(Boolean).join(' · ')
    if (!company) return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: 'ODM/OEMA 厂商不存在，请先建立厂商资料' }
    if (company.status !== 'ACTIVE') return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '厂商已停用，不能新增联络人' }
    const contactKey = `${company.id}:${name.toLowerCase()}`
    if (name && (counts.get(contactKey) ?? 0) > 1)
      return { rowNumber: row.rowNumber, key, detail, status: 'SKIPPED', message: '文件内该厂商的联络人姓名重复，本重复组未导入' }
    if (name && existing.has(contactKey))
      return { rowNumber: row.rowNumber, key, detail, status: 'SKIPPED', message: '该厂商已有同名联络人，未覆盖现有资料' }
    if (!name || Array.from(name).length > 64)
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '联络人姓名不能为空且不能超过 64 个字符' }
    if (!email) return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '请输入邮箱' }
    if (email && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email))
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '邮箱格式不正确' }
    const sortNo = sortText === '' ? 0 : /^\d+$/.test(sortText) ? Number(sortText) : NaN
    if (!Number.isSafeInteger(sortNo) || sortNo < 0 || sortNo > 9999)
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '排序需为 0–9999 的整数' }
    payload.push({ rowNumber: row.rowNumber, companyId: company.id, companyName, name, email, sortNo })
    return { rowNumber: row.rowNumber, key, detail, status: 'READY' }
  })
  return { payload, preview }
}

export const importContacts = (api: OemApi, rows: OemContactImportPayload[]) =>
  importByCompany(rows, (companyId, group) => api.importContacts(companyId, group))

export async function exportAllContacts(api: OemApi, keyword: string, status: string | undefined) {
  try {
    const all = await fetchAllCompanies(api, keyword, status)
    const data: string[][] = []
    for (const company of all) {
      const contacts = await api.contacts(company.id)
      data.push(...contacts.map(contact => [company.name, contact.name, contact.email ?? '', String(contact.sortNo), contact.status]))
    }
    await downloadExcelWorkbook('ODM-OEMA联络人.xlsx', [
      { name: '数据', headers: [...OEM_CONTACT_IMPORT_HEADERS, ...OEM_CONTACT_EXPORT_HEADERS], rows: data },
      ...OEM_CONTACT_WORKBOOK.slice(1),
    ])
    Message.success(`已导出 ${data.length} 位联络人`)
  } catch (error) {
    reportRequestError(error, 'ODM/OEMA联络人导出失败')
  }
}
