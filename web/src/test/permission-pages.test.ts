import { readFileSync } from 'node:fs'
import { describe, expect, it } from 'vitest'
import { missingCondition, canAutoGrant, conditionalRequirement, missingRequirements, PERMISSION_PAGES, permissionItem } from '../components/permissions/permissionCatalog'
import { pageEntry } from '../components/permissions/pageEntry'

// 新库的权限目录以后端种子为准；界面登记表漏掉或多出任何一项都在这里失败。
const seed = readFileSync('../server_dotnet/Yf.Api/Infrastructure/BootstrapSeedCatalog.cs', 'utf8')
const catalog = [...seed.matchAll(/\((\d+), "([^"]+)", "[^"]+", "(ACTION|MENU)", (\d+|null), \d+\)/g)]
  .map(([, id, code, type, parent]) => ({ id, code, type, parent }))
const actions = catalog.filter((row) => row.type === 'ACTION')

describe('权限按页面登记', () => {
  it('前提提示按完整依赖链判断，角色选择不自动扩大授权', () => {
    expect(actions.every(action => !canAutoGrant(action.code))).toBe(true)
    expect(missingCondition('outsource:sync_all', new Set(['outsource:sync']))).toContain('或')
    expect(missingCondition('outsource:sync_all', new Set(['outsource:sync','outsource:view']))).toBeUndefined()
    expect(missingCondition('outsource:file_download', new Set(['outsource:view']))).toContain('预览工令档案')
    expect(missingRequirements(new Set(['outsource:sync_view']))).toEqual([])
    expect(pageEntry('outsource', new Set(['outsource:sync_view']))).toBe('仅同步明细')
    expect(pageEntry('contact-sheet', new Set(['outsource:view']))).toBe('无入口')
    expect(pageEntry('announcement', new Set(['outsource:view']))).toBe('无入口')
  })

  it('每个权限点恰好出现在一个页面上', () => {
    const placed = PERMISSION_PAGES.flatMap((page) => page.items.map((item) => item.code))
    expect(actions.length).toBeGreaterThan(60)
    expect(placed.filter((code, index) => placed.indexOf(code) !== index)).toEqual([])
    expect([...placed].sort()).toEqual(actions.map((row) => row.code).sort())
  })

  it('按操作实际需要的权限提示，不能把目录父节点当成前提或自动补维护权限', () => {
    const selected = new Set(['user:import', 'user:grant', 'dept:delete', 'role:grant', 'outsource:mail_retry',
      'oem:company_delete', 'oem:account_delete', 'supplier:account_delete', 'supplier:delete', 'dict:delete'])
    expect(missingRequirements(selected)).toEqual(['user:create', 'user:manage', 'dept:manage', 'role:manage', 'outsource:mail_view',
      'oem:company_manage', 'oem:account_manage', 'supplier:account', 'supplier:manage', 'dict:manage'])
    expect(missingRequirements(selected).some(canAutoGrant)).toBe(false)
    expect(missingRequirements(new Set(['dept:leader_manage', 'dept:manage', 'user:status', 'supplier:account_export']))).toEqual([])
    expect(missingRequirements(new Set(['project:delete', 'outsource:send']))).toEqual(['project:view', 'outsource:view'])
  })

  it('同步可从工令或设置进入，查看和设置不能互相授予', () => {
    expect(conditionalRequirement('outsource:sync', new Set())).toContain('或')
    for (const code of ['outsource:ipms_settings', 'outsource:view']) {
      expect(conditionalRequirement('outsource:sync', new Set([code]))).toBeUndefined()
    }
    expect(pageEntry('ipms', new Set(['outsource:ipms_settings']))).toBe('无入口')
    expect(pageEntry('outsource-settings', new Set(['outsource:ipms_settings']))).toBe('可进入')
  })

  it('页面入口按真实导航计算，不单看查看码', () => {
    for (const [page, code] of [['user', 'user:manage'], ['supplier', 'supplier:account_export'], ['dict', 'dict:create'],
      ['role', 'role:manage'], ['transfer', 'oem:transfer_create'], ['approval', 'oem:notify_manage'], ['records', 'outsource:mail_view']]) {
      expect(pageEntry(page, new Set([code]))).toBe('可进入')
    }
    expect(pageEntry('records', new Set(['outsource:spec_read_log']))).toBe('可进入')
    expect(pageEntry('records', new Set(['outsource:spec_download_log']))).toBe('可进入')
    expect(missingCondition('outsource:spec_download', new Set(['outsource:view']))).toBeUndefined()
    expect(pageEntry('records', new Set(['outsource:send']))).toBe('无入口')
    expect(pageEntry('role', new Set(['role:grant']))).toBe('无入口')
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
