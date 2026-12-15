import { describe, expect, it } from 'vitest'
import { blockAt, blockTextEdits, expandRange, isCovered, mergeBlockEdits, splitBlockEdits, type BlockGrid } from '../../outsource/contactSheet/sheetBlocks'

const empty = (text = '') => ({ text, mergeUp: false, mergeLeft: false })
const grid = (rows: number, cols: number): BlockGrid => Array.from({ length: rows }, () => Array.from({ length: cols }, () => empty()))

/** 把 mergeBlockEdits 的结果套回表格，用来检查合并后的形状。 */
const apply = (base: BlockGrid, edits: { r: number; c: number; text: string; merge?: boolean; mergeLeft?: boolean }[]) => {
  const next = base.map((row) => row.map((cell) => cell && { ...cell }))
  for (const edit of edits) {
    const cell = next[edit.r][edit.c]!
    cell.text = edit.text
    if (edit.merge !== undefined) cell.mergeUp = edit.merge
    if (edit.mergeLeft !== undefined) cell.mergeLeft = edit.mergeLeft
  }
  return next
}

describe('联络表矩形合并', () => {
  it('2×3 的选区合成一块，锚点在左上角，其余格子被盖住', () => {
    const base = grid(4, 4)
    base[1][1]!.text = '大块'
    const merged = apply(base, mergeBlockEdits(base, { r0: 1, r1: 2, c0: 1, c1: 3 }))
    expect(blockAt(merged, 1, 1)).toEqual({ r: 1, c: 1, rows: 2, cols: 3 })
    for (const [r, c] of [[1, 2], [1, 3], [2, 1], [2, 2], [2, 3]]) {
      expect(blockAt(merged, r, c)).toEqual({ r: 1, c: 1, rows: 2, cols: 3 })
      expect(isCovered(merged, r, c)).toBe(true)
      expect(merged[r][c]!.text).toBe('大块')
    }
    expect(isCovered(merged, 1, 1)).toBe(false)
    expect(blockAt(merged, 0, 0)).toEqual({ r: 0, c: 0, rows: 1, cols: 1 })
  })

  it('只有纵向合并时不写 mergeLeft，和原来的数据完全一样', () => {
    const base = grid(3, 2)
    const edits = mergeBlockEdits(base, { r0: 0, r1: 2, c0: 1, c1: 1 })
    expect(edits.every((edit) => edit.mergeLeft === undefined)).toBe(true)
    expect(blockAt(apply(base, edits), 2, 1)).toEqual({ r: 0, c: 1, rows: 3, cols: 1 })
  })

  it('选区碰到已有的合并块会扩到整块', () => {
    const base = grid(4, 4)
    const merged = apply(base, mergeBlockEdits(base, { r0: 0, r1: 1, c0: 0, c1: 1 }))
    expect(expandRange(merged, { r0: 1, r1: 2, c0: 1, c1: 2 })).toEqual({ r0: 0, r1: 2, c0: 0, c1: 2 })
  })

  it('拆分后所有标记清除、文字保留', () => {
    const base = grid(3, 3)
    base[0][0]!.text = '甲'
    const merged = apply(base, mergeBlockEdits(base, { r0: 0, r1: 1, c0: 0, c1: 2 }))
    const split = apply(merged, splitBlockEdits(merged, { r0: 0, r1: 1, c0: 0, c1: 2 }))
    for (const line of split) for (const cell of line) { expect(cell!.mergeUp).toBe(false); expect(cell!.mergeLeft).toBe(false) }
    expect(split[1][2]!.text).toBe('甲')
  })

  it('给合并块写文字：块里每个格子同文字并带上位置标记', () => {
    const base = grid(2, 3)
    const merged = apply(base, mergeBlockEdits(base, { r0: 0, r1: 1, c0: 1, c1: 2 }))
    const edits = blockTextEdits(merged, 1, 2, '新')
    expect(edits).toHaveLength(4)
    expect(edits.find((edit) => edit.r === 0 && edit.c === 1)).toEqual({ r: 0, c: 1, text: '新', merge: false, mergeLeft: false })
    expect(edits.find((edit) => edit.r === 1 && edit.c === 2)).toEqual({ r: 1, c: 2, text: '新', merge: true, mergeLeft: true })
    expect(blockTextEdits(base, 0, 0, 'x')).toEqual([{ r: 0, c: 0, text: 'x' }])
  })
})
