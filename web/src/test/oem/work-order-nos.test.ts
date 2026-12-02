import { describe, expect, it } from 'vitest'
import { pasteWorkOrders, splitWorkOrderNos } from '../../oem/workOrderNos'

describe('splitWorkOrderNos', () => {
  it('splits on Chinese and English commas and newlines, dropping blanks and duplicates', () => {
    expect(splitWorkOrderNos('A1，a2, A1 ,,\nB3\r\n')).toEqual(['A1', 'a2', 'B3'])
    expect(splitWorkOrderNos('  ')).toEqual([])
  })
})

describe('pasteWorkOrders', () => {
  it('leaves ordinary one-line text to the browser', () => {
    expect(pasteWorkOrders('', 0, 0, '21095241')).toBeNull()
    expect(pasteWorkOrders('', 0, 0, '21095241，21095251')).toBeNull()
  })

  it('turns a pasted Excel column into a comma-separated list', () => {
    expect(pasteWorkOrders('', 0, 0, '21095241\r\n21095251\r\n21095261\r\n')).toBe('21095241，21095251，21095261')
    expect(pasteWorkOrders('', 0, 0, '21095241\t21095251')).toBe('21095241，21095251')
  })

  it('joins with what is already typed before and after the cursor', () => {
    expect(pasteWorkOrders('A1', 2, 2, 'B2\nC3')).toBe('A1，B2，C3')
    expect(pasteWorkOrders('A1，Z9', 3, 3, 'B2\nC3')).toBe('A1，B2，C3，Z9')
    expect(pasteWorkOrders('old', 0, 3, 'B2\nC3')).toBe('B2，C3')
  })
})
