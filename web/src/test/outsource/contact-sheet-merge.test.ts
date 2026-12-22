import { describe, expect, it } from 'vitest'
import { normalizePeopleText, parseClipboardText, parsePeople, stripExcelQuotes, toClipboardText } from '../../outsource/contactSheet/sheetMerge'

describe('people text', () => {
  it('splits people into name and detail lines and writes the canonical format back', () => {
    expect(parsePeople('王小明\n电话：1\n邮箱：a@b.c\n\n电控课')).toEqual([
      { name: '王小明', notes: [], phone: '1', email: 'a@b.c', wechat: '', others: [] },
      { name: '电控课', notes: [], phone: '', email: '', wechat: '', others: [] },
    ])
    expect(normalizePeopleText('王小明\n电话：1\n邮箱：a@b.c\n\n电控课')).toBe('王小明\n电话：1\n邮箱：a@b.c\n\n电控课')
  })

  it('keeps other contact methods (QQ, landline…) with the person instead of starting a new one', () => {
    const text = ['王小明', '电话：1', '微信：wx', 'QQ：12345', '座机：0755-1234'].join('\n')
    expect(parsePeople(text)).toEqual([{ name: '王小明', notes: [], phone: '1', email: '', wechat: 'wx', others: ['QQ：12345', '座机：0755-1234'] }])
    expect(normalizePeopleText(text)).toBe(text)
  })

  it('accepts cells pasted straight from Excel (name and phone on one line, no blank line between people, empty detail lines)', () => {
    const pasted = '黄玉兰\t电话：15928334696\n\t邮箱：yulan@example.com\n\t微信：\n李飞\t电话：1832784327\n\t邮箱：\n\t微信：'
    expect(normalizePeopleText(pasted)).toBe('黄玉兰\n电话：15928334696\n邮箱：yulan@example.com\n\n李飞\n电话：1832784327')
  })

  it('strips the quotes Excel wraps around multi-line cells, and only those', () => {
    expect(stripExcelQuotes('"甲\n乙"')).toBe('甲\n乙')
    expect(stripExcelQuotes('"单行"')).toBe('"单行"')
    expect(stripExcelQuotes('"甲\n"乙"\n丙"')).toBe('"甲\n"乙"\n丙"')
  })
})

describe('clipboard text', () => {
  it('round-trips cells with tabs, quotes and line breaks', () => {
    const matrix = [['项目', '多行\n文字', '带"引号"'], ['', 'a\tb', '末尾']]
    expect(parseClipboardText(toClipboardText(matrix))).toEqual(matrix)
  })

  it('reads what Excel puts on the clipboard', () => {
    expect(parseClipboardText('a\tb\r\nc\td\r\n')).toEqual([['a', 'b'], ['c', 'd']])
    expect(parseClipboardText('"x\r\ny"\tz')).toEqual([['x\ny', 'z']])
    expect(parseClipboardText('单个')).toEqual([['单个']])
    expect(parseClipboardText('')).toEqual([])
  })
})
