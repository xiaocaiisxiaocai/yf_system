import { readFileSync } from 'node:fs'
import { describe, expect, it } from 'vitest'
import { missingRequirements, PERMISSION_PAGES, permissionItem } from '../components/permissions/permissionCatalog'

// 新库的权限目录以后端种子为准；界面登记表漏掉或多出任何一项都在这里失败。
const seed = readFileSync('../server_dotnet/Yf.Api/Infrastructure/BootstrapSeedCatalog.cs', 'utf8')
const catalog = [...seed.matchAll(/\((\d+), "([^"]+)", "[^"]+", "(ACTION|MENU)", (\d+|null), \d+\)/g)]
  .map(([, id, code, type, parent]) => ({ id, code, type, parent }))
const actions = catalog.filter((row) => row.type === 'ACTION')

describe('权限按页面登记', () => {
  it('每个权限点恰好出现在一个页面上', () => {
    const placed = PERMISSION_PAGES.flatMap((page) => page.items.map((item) => item.code))
    expect(actions.length).toBeGreaterThan(60)
    expect(placed.filter((code, index) => placed.indexOf(code) !== index)).toEqual([])
    expect([...placed].sort()).toEqual(actions.map((row) => row.code).sort())
  })

  it('目录里挂在某项权限下面的，界面上以它为前提', () => {
    const byId = new Map(catalog.map((row) => [row.id, row]))
    for (const row of actions) {
      const parent = byId.get(row.parent)
      if (parent?.type === 'ACTION') expect([row.code, permissionItem(row.code)?.requires]).toEqual([row.code, parent.code])
    }
  })

  it('前提都是真实存在的权限，且分开授权的项目不互为前提', () => {
    for (const page of PERMISSION_PAGES) for (const item of page.items) {
      if (item.requires) expect(permissionItem(item.requires)).toBeDefined()
    }
    expect(permissionItem('outsource:ipms_settings')?.requires).toBeUndefined()
    expect(permissionItem('oem:company_manage')?.requires).toBeUndefined()
    expect(missingRequirements(new Set(['outsource:export', 'outsource:ipms_settings']))).toEqual(['outsource:view'])
  })
})
