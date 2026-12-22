export interface Supplier {
  id: number
  name: string
  remark?: string
  /** 名称与备注的版本；保存时带回，别人先改过则拒绝。 */
  version?: string
  status: 'ACTIVE' | 'DISABLED'
  createdAt: string
}

export interface Account {
  id: number
  employeeNo: string
  status: 'ACTIVE' | 'DISABLED'
  roleId?: number | null
  roleName?: string | null
  lastLoginAt?: string | null
  createdAt: string
}

export interface RoleOption {
  id: number
  name: string
}

export interface SupplierFormValues {
  name: string
  remark?: string
}
