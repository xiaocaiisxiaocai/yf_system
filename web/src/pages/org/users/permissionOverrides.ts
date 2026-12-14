import type { ApiResponses } from '../../../api/types'

export type UserAccess = ApiResponses['GET /admin/users/{id}/access']
export type OverrideValues = Record<number, 'GRANT' | 'DENY'>

export const overridesOf = (access: UserAccess): OverrideValues => Object.fromEntries(
  access.permissions.filter((item) => item.override).map((item) => [item.id, item.override as 'GRANT' | 'DENY']))

export const sameOverrides = (a: OverrideValues, b: OverrideValues) => {
  const keys = new Set([...Object.keys(a), ...Object.keys(b)].map(Number))
  return [...keys].every((key) => a[key] === b[key])
}
