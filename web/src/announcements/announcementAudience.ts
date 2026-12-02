import type { DraftValues, ManageOptions } from './managementApi'

export type LastAudience = Pick<DraftValues, 'internalScope' | 'externalScope' | 'departmentIds' | 'companyIds'>

const key = (userId: number | string | undefined) => `yf:announcement-audience:${userId ?? 'anonymous'}`

/** The audience this operator published to last time, cut down to departments and companies that still exist. */
export function loadLastAudience(userId: number | string | undefined, options: ManageOptions): LastAudience | null {
  try {
    const raw = window.localStorage.getItem(key(userId))
    if (!raw) return null
    const value = JSON.parse(raw) as Partial<LastAudience>
    const internalScope = ['OWN', 'ALL', 'SELECTED'].includes(value.internalScope ?? '') ? value.internalScope! : 'OWN'
    const externalScope = ['ALL', 'SELECTED'].includes(value.externalScope ?? '') ? value.externalScope! : null
    const departmentIds = (value.departmentIds ?? []).filter(id => options.departments.some(item => item.id === id))
    const companyIds = (value.companyIds ?? []).filter(id => options.companies.some(item => item.id === id))
    return { internalScope, externalScope, departmentIds, companyIds }
  } catch {
    return null
  }
}

export function saveLastAudience(userId: number | string | undefined, values: LastAudience) {
  try {
    const { internalScope, externalScope, departmentIds, companyIds } = values
    window.localStorage.setItem(key(userId), JSON.stringify({ internalScope, externalScope, departmentIds, companyIds }))
  } catch { /* 浏览器不允许存储时每次重新选择 */ }
}
