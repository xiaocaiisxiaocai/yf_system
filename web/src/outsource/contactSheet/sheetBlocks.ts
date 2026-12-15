/**
 * 联络表一侧的合并方格（Excel 式矩形合并）。每个格子带两个标记：mergeUp = 与上面的格子合并，mergeLeft = 与左边的格子合并。
 * 一个合并块的左上角是锚点（没有标记）；块内其余格子按位置打标记：首列的下面各行只有 mergeUp，首行的其余各列只有 mergeLeft，
 * 里面的格子两个都有。只有纵向合并时就是原来的 mergeUp，数据不用迁移。
 */
export interface BlockCell { text: string; mergeUp: boolean; mergeLeft: boolean }
export type BlockGrid = (BlockCell | undefined)[][]
export interface Block { r: number; c: number; rows: number; cols: number }
export interface GridRange { r0: number; r1: number; c0: number; c1: number }
export interface BlockEdit { r: number; c: number; text: string; merge?: boolean; mergeLeft?: boolean }

const cellAt = (grid: BlockGrid, r: number, c: number) => grid[r]?.[c]

/** (r, c) 所在的合并块：先沿 mergeUp 找到最上面，再沿 mergeLeft 找到最左边的锚点，再数出它占几行几列。 */
export function blockAt(grid: BlockGrid, r: number, c: number): Block {
  let top = r
  while (top > 0 && cellAt(grid, top, c)?.mergeUp) top -= 1
  let left = c
  while (left > 0 && cellAt(grid, top, left)?.mergeLeft) left -= 1
  let rows = 1
  while (top + rows < grid.length) {
    const below = cellAt(grid, top + rows, left)
    if (!below?.mergeUp || below.mergeLeft) break
    rows += 1
  }
  const width = grid[top]?.length ?? 0
  let cols = 1
  while (left + cols < width) {
    const right = cellAt(grid, top, left + cols)
    if (!right?.mergeLeft || right.mergeUp) break
    cols += 1
  }
  return { r: top, c: left, rows, cols }
}

/** 这个格子被别的格子盖住（不单独显示）。 */
export const isCovered = (grid: BlockGrid, r: number, c: number) => {
  const cell = cellAt(grid, r, c)
  return cell !== undefined && (cell.mergeUp || cell.mergeLeft)
}

/** 选区碰到合并块就扩到整块，像 Excel 一样；扩到稳定为止。 */
export function expandRange(grid: BlockGrid, range: GridRange): GridRange {
  let next = { ...range }
  for (;;) {
    let changed = false
    for (let r = next.r0; r <= next.r1; r += 1) {
      for (let c = next.c0; c <= next.c1; c += 1) {
        const block = blockAt(grid, r, c)
        const bounds = { r0: Math.min(next.r0, block.r), r1: Math.max(next.r1, block.r + block.rows - 1), c0: Math.min(next.c0, block.c), c1: Math.max(next.c1, block.c + block.cols - 1) }
        if (bounds.r0 !== next.r0 || bounds.r1 !== next.r1 || bounds.c0 !== next.c0 || bounds.c1 !== next.c1) { next = bounds; changed = true }
      }
    }
    if (!changed) return next
  }
}

/** 选区是否正好是一个合并块（或单个格子）：这时「合并」没有意义。 */
export function isSingleBlock(grid: BlockGrid, range: GridRange) {
  const block = blockAt(grid, range.r0, range.c0)
  return block.r === range.r0 && block.c === range.c0 && block.r + block.rows - 1 === range.r1 && block.c + block.cols - 1 === range.c1
}

/** 把（已扩成整块的）选区合并成一块：保留左上角的文字，其余格子写成同样的文字并打上位置标记。 */
export function mergeBlockEdits(grid: BlockGrid, range: GridRange): BlockEdit[] {
  const expanded = expandRange(grid, range)
  if (isSingleBlock(grid, expanded)) return []
  const text = cellAt(grid, expanded.r0, expanded.c0)?.text ?? ''
  const horizontal = expanded.c1 > expanded.c0
  const edits: BlockEdit[] = []
  for (let r = expanded.r0; r <= expanded.r1; r += 1) {
    for (let c = expanded.c0; c <= expanded.c1; c += 1) {
      const cell = cellAt(grid, r, c)
      const merge = r > expanded.r0
      const mergeLeft = c > expanded.c0
      // 已经是这个状态的格子（比如锚点）不用再写
      if (cell && cell.text === text && cell.mergeUp === merge && (!horizontal || cell.mergeLeft === mergeLeft)) continue
      edits.push({ r, c, text, merge, ...(horizontal ? { mergeLeft } : {}) })
    }
  }
  return edits
}

/** 拆开选区里碰到的所有合并块：去掉标记，文字原样保留。 */
export function splitBlockEdits(grid: BlockGrid, range: GridRange): BlockEdit[] {
  const edits: BlockEdit[] = []
  for (let r = range.r0; r <= range.r1; r += 1) {
    for (let c = range.c0; c <= range.c1; c += 1) {
      const block = blockAt(grid, r, c)
      if (block.r !== r || block.c !== c || (block.rows === 1 && block.cols === 1)) continue
      for (let rr = block.r; rr < block.r + block.rows; rr += 1) {
        for (let cc = block.c; cc < block.c + block.cols; cc += 1) {
          const cell = cellAt(grid, rr, cc)
          if (!cell || (!cell.mergeUp && !cell.mergeLeft)) continue
          edits.push({ r: rr, c: cc, text: cell.text, merge: false, ...(cell.mergeLeft ? { mergeLeft: false } : {}) })
        }
      }
    }
  }
  return edits
}

/** 给一个合并块（或单个格子）写文字：块里每个格子都写同样的文字，多格的块同时带上位置标记。 */
export function blockTextEdits(grid: BlockGrid, r: number, c: number, text: string): BlockEdit[] {
  const block = blockAt(grid, r, c)
  const edits: BlockEdit[] = []
  const multi = block.rows > 1 || block.cols > 1
  for (let rr = block.r; rr < block.r + block.rows; rr += 1) {
    for (let cc = block.c; cc < block.c + block.cols; cc += 1) {
      edits.push({ r: rr, c: cc, text, ...(multi ? { merge: rr > block.r } : {}), ...(block.cols > 1 ? { mergeLeft: cc > block.c } : {}) })
    }
  }
  return edits
}
