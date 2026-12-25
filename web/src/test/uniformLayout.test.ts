import { readdirSync, readFileSync, statSync } from 'node:fs'
import { join, relative } from 'node:path'
import { describe, expect, it } from 'vitest'

const SRC = join(__dirname, '..')

function sourceFiles(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const path = join(dir, name)
    if (statSync(path).isDirectory()) return name === 'test' || name === 'generated' ? [] : sourceFiles(path)
    return /\.tsx?$/.test(name) ? [path] : []
  })
}

const files = sourceFiles(SRC).map((path) => ({ path: relative(SRC, path).replaceAll('\\', '/'), text: readFileSync(path, 'utf8') }))
const count = (text: string, pattern: RegExp) => text.match(pattern)?.length ?? 0

describe('全站统一的表格与侧边栏', () => {
  it('每张表格都能拖动列宽：用 ResizableTable，或页面自己接上 useAdjustableColumns', () => {
    const offenders = files.filter(({ path, text }) => {
      if (path === 'components/ResizableTable.tsx') return false
      const bare = count(text, /<Table(?=[<\s])/g)
      return bare > count(text, /useAdjustableColumns\(/g)
    }).map(({ path }) => path)
    expect(offenders).toEqual([])
  })

  it('自己接 useAdjustableColumns 的表格同样有表头「显示列」和统一分页', () => {
    const offenders = files.filter(({ path, text }) => path !== 'components/ResizableTable.tsx' && (
      /<ColumnResizeProvider(?![^>]*\bpicker=)[^>]*>/.test(text)
      || (/useAdjustableColumns\(/.test(text) && /pagination=\{\{/.test(text) && !/pagination=\{\{ \.\.\.TABLE_PAGINATION/.test(text))
    )).map(({ path }) => path)
    expect(offenders).toEqual([])
  })

  it('状态措辞统一为「启用 / 停用」，界面文字不再出现「禁用」', () => {
    const offenders = files.flatMap(({ path, text }) => text.split('\n')
      .filter((line) => line.includes('禁用') && !/^\s*(\/\/|\/\*|\*)/.test(line))
      .map((line) => `${path}: ${line.trim()}`))
    expect(offenders).toEqual([])
  })

  it('路由只经 AppRouter 渲染，含弹层的代码不引入可中断的渲染（React 18 会丢更新，弹层点不动）', () => {
    const offenders = files.filter(({ path, text }) => (path !== 'AppRouter.tsx' && /<RouterProvider\b/.test(text))
      || /\bstartTransition\(|\buseTransition\(/.test(text)).map(({ path }) => path)
    expect(offenders).toEqual([])
  })

  it('二级侧边栏都用可折叠的 NavSider，不另写 Sider', () => {
    const offenders = files.filter(({ path, text }) => path !== 'layouts/NavSider.tsx' && /<Sider\b|Layout\.Sider/.test(text))
      .map(({ path }) => path)
    expect(offenders).toEqual([])
  })

  it('删除、停用、终止、移除等破坏性气泡确认都用 DangerPopconfirm（红底危险确认按钮）', () => {
    const destructive = /删除|移除|终止|停用|丢弃|取消迁移/
    const offenders = files.flatMap(({ path, text }) => {
      if (path === 'components/DangerPopconfirm.tsx') return []
      const matches = text.match(/<Popconfirm\b[\s\S]*?<\/Popconfirm>/g) ?? []
      return matches
        .filter((block) => destructive.test(block) || /status=["']danger["']/.test(block))
        .map(() => path)
    })
    expect(offenders).toEqual([])
  })

  it('Tooltip 包裹禁用按钮时直接放 Button，不手写中间 span（由 Arco Trigger 自动处理）', () => {
    const wrappedButton = /<span\b[^>]*>\s*(?:<[Bb]utton\b|\{[^}]*(?:Button|Btn|\bbutton\b|\bbtn\b)\b)/
    const offenders = files.flatMap(({ path, text }) => {
      const matches = text.match(/<Tooltip\b[\s\S]*?<\/Tooltip>/g) ?? []
      return matches.filter((block) => wrappedButton.test(block)).map(() => path)
    })
    expect(offenders).toEqual([])
  })
})

describe('表单校验提示', () => {
  it('校验规则必须带中文 message，否则会向用户暴露英文字段名', () => {
    const offenders = files.flatMap(({ path, text }) => [...text.matchAll(/\{\s*(?:required: true|type: 'email'|maxLength: \d+|minLength: \d+)\s*\}/g)].map(() => path))
    expect(offenders).toEqual([])
  })
})
