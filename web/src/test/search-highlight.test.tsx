import { render } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import SearchHighlight from '../components/SearchHighlight'

describe('搜索高亮', () => {
  it('每个词不分大小写都标出，正则字符按字面匹配', () => {
    const { container } = render(<p><SearchHighlight text="Box 包装要求 (box) a+b" keyword="  box 包装 a+b " /></p>)
    expect([...container.querySelectorAll('mark')].map(mark => mark.textContent)).toEqual(['Box', '包装', 'box', 'a+b'])
    expect(container.textContent).toBe('Box 包装要求 (box) a+b')
  })

  it('没有关键词时原样显示', () => {
    const { container } = render(<p><SearchHighlight text="包装要求" keyword=" " /></p>)
    expect(container.querySelector('mark')).toBeNull()
    expect(container.textContent).toBe('包装要求')
  })
})
