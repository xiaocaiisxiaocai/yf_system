import type { ImportPreviewRow, PreparedImport } from '../../../components/ExcelImportDialog'
import { downloadExcelWorkbook, type ExcelImportRow, type ExcelWorkbookSheet } from '../../../utils/excelWorkbook'
import { ACCOUNT_NAME_MESSAGE, isValidAccountName } from '../../../utils/accountName'
import { validateInitialPassword } from '../../../utils/password'
import {
  departmentSections, fetchAllUsers, ORG_KIND_LABEL,
  type DeptNode, type DepartmentSectionOption, type RoleOpt,
} from './shared'

export const USER_IMPORT_HEADERS = ['账号', '姓名', '邮箱', '所属组织', '角色', '初始密码'] as const
const USER_IMPORT_EXAMPLE = ['demo001', '示例员工', 'example@example.com', '示例部门', '示例角色', 'T7!kmQ4n'] as const
// 2026-11 之前的模板第 4 列叫“课别”，旧文件仍可导入。
export const USER_IMPORT_HEADER_ALIASES = { 课别: '所属组织' } as const
export const USER_EXPORT_HEADERS = ['状态', '需改密', '最近登录'] as const
const USER_OPTION_HEADERS = ['所属组织', '组织层级', '角色名称'] as const

export interface InternalUserImportPayload {
  rowNumber: number
  employeeNo: string
  realName: string
  email: string
  departmentId: number
  roleId: number
  initialPassword: string
}

/** 导入模板 / 导出文件共用的三张表：数据、选项、说明。 */
export function buildUserWorkbookSheets(activeOrganizations: DepartmentSectionOption[], roles: RoleOpt[]): ExcelWorkbookSheet[] {
  const optionRows = Array.from({ length: Math.max(activeOrganizations.length, roles.length) }, (_, index) => [
    activeOrganizations[index]?.name ?? '',
    activeOrganizations[index] ? ORG_KIND_LABEL[activeOrganizations[index].kind as keyof typeof ORG_KIND_LABEL] ?? '' : '',
    roles[index]?.name ?? '',
  ])
  return [
    { name: '数据', headers: USER_IMPORT_HEADERS, rows: [USER_IMPORT_EXAMPLE] },
    { name: '选项', headers: USER_OPTION_HEADERS, rows: optionRows },
    { name: '说明', headers: ['说明'], rows: [
      ['仅新增账号；已存在账号会跳过，不会覆盖。'],
      ['所属组织可填事业部、部门或课别名称，必须来自“选项”工作表；组织名称重名时请先区分名称再导入。角色必须来自“选项”工作表。'],
      ['邮箱可留空；未填邮箱的账号不会收到邮件通知。'],
      ['必须填写初始密码（5–20 个字符，如 123456 也可）；新账号首次登录须修改为符合密码规则的新密码。导出文件不包含密码。'],
    ] },
  ]
}

/** 逐行校验导入文件，生成预览与可提交的数据。 */
export async function prepareUserImport(
  sourceRows: ExcelImportRow[],
  activeOrganizations: DepartmentSectionOption[],
  roles: RoleOpt[],
): Promise<PreparedImport<InternalUserImportPayload>> {
  const allUsers = await fetchAllUsers()
  const existingEmployees = new Set(allUsers.map(user => user.employeeNo.trim().toUpperCase()))
  const organizationsByName = new Map<string, DepartmentSectionOption[]>()
  for (const organization of activeOrganizations) {
    const key = organization.name.trim().toLowerCase()
    organizationsByName.set(key, [...(organizationsByName.get(key) ?? []), organization])
  }
  const roleByName = new Map(roles.map(role => [role.name.trim().toLowerCase(), role.id]))
  const sourceCounts = new Map<string, number>()
  for (const row of sourceRows) {
    const employeeNo = row.values['账号']?.trim().toUpperCase() ?? ''
    if (employeeNo) sourceCounts.set(employeeNo, (sourceCounts.get(employeeNo) ?? 0) + 1)
  }
  const payload: InternalUserImportPayload[] = []
  const preview: ImportPreviewRow[] = sourceRows.map(row => {
    const employeeNo = row.values['账号']?.trim() ?? ''
    const realName = row.values['姓名']?.trim() ?? ''
    const email = row.values['邮箱']?.trim() ?? ''
    const departmentName = row.values['所属组织']?.trim() ?? ''
    const roleName = row.values['角色']?.trim() ?? ''
    const initialPassword = row.values['初始密码'] ?? ''
    const key = employeeNo || `第 ${row.rowNumber} 行`
    const detail = [realName, departmentName, roleName].filter(Boolean).join(' · ')
    const normalizedEmployeeNo = employeeNo.toUpperCase()
    if (normalizedEmployeeNo && (sourceCounts.get(normalizedEmployeeNo) ?? 0) > 1)
      return { rowNumber: row.rowNumber, key, detail, status: 'SKIPPED', message: '文件内账号重复，本重复组未导入' }
    if (employeeNo && existingEmployees.has(normalizedEmployeeNo))
      return { rowNumber: row.rowNumber, key, detail, status: 'SKIPPED', message: '账号已存在，不会覆盖现有资料' }
    if (!employeeNo || !isValidAccountName(employeeNo))
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: ACCOUNT_NAME_MESSAGE }
    if (row.numericCells.has('账号'))
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '账号列请设置为文本格式，以保留前导零' }
    if (!realName || Array.from(realName).length > 32)
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '姓名不能为空且不能超过 32 个字符' }
    if (email && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email))
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '邮箱格式不正确' }
    const organizations = organizationsByName.get(departmentName.toLowerCase()) ?? []
    if (organizations.length > 1)
      return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '组织名称重名，请先区分组织名称再导入' }
    const organization = organizations[0]
    if (!organization) return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '所属组织不存在或已停用' }
    const roleId = roleByName.get(roleName.toLowerCase())
    if (!roleId) return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: '角色不存在或当前账号不可授予' }
    const passwordError = validateInitialPassword(initialPassword)
    if (passwordError) return { rowNumber: row.rowNumber, key, detail, status: 'INVALID', message: passwordError }
    payload.push({ rowNumber: row.rowNumber, employeeNo, realName, email, departmentId: organization.id, roleId, initialPassword })
    return { rowNumber: row.rowNumber, key, detail, status: 'READY' }
  })
  return { payload, preview }
}

/** 按当前筛选导出全部账号（不含密码），返回导出行数。 */
export async function exportUsersWorkbook(
  query: { keyword?: string; departmentId?: number; status?: string },
  departments: DeptNode[],
  sheets: ExcelWorkbookSheet[],
): Promise<number> {
  const allUsers = await fetchAllUsers(query, true)
  const sectionsById = new Map(departmentSections(departments).map(item => [item.id, item.name]))
  const rows = allUsers.map(user => [
    user.employeeNo, user.realName, user.email,
    user.departmentId ? sectionsById.get(user.departmentId) ?? user.departmentName ?? '' : '',
    user.roleName ?? '', '', user.status, user.mustChangePassword ? '是' : '否', user.lastLoginAt ?? '',
  ])
  await downloadExcelWorkbook('公司内部账号.xlsx', [
    { name: '数据', headers: [...USER_IMPORT_HEADERS, ...USER_EXPORT_HEADERS], rows },
    ...sheets.slice(1),
  ])
  return rows.length
}
