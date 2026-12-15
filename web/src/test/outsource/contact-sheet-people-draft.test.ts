import { describe, expect, it } from 'vitest'
import { draftToText, peopleToDraft } from '../../outsource/contactSheet/peopleDraft'
import { parsePeople } from '../../outsource/contactSheet/sheetMerge'

describe('人员编辑框的数据转换', () => {
  it('已有文字拆成姓名和右侧各行，写回后格式不变', () => {
    const text = '王小明\n电话：1\n邮箱：a@b.c\n微信：wx\nQQ：123\n\n李飞\n电话：2'
    const draft = peopleToDraft(text)
    expect(draft[0]).toEqual({ name: '王小明', lines: [
      { label: '电话', value: '1' }, { label: '邮箱', value: 'a@b.c' }, { label: '微信', value: 'wx' }, { label: 'QQ', value: '123' },
    ] })
    expect(draftToText(draft)).toBe(text)
  })

  it('同一种联系方式可以写多行，不互相覆盖', () => {
    const text = draftToText([{ name: '王小明', lines: [{ label: '电话', value: '1' }, { label: '电话', value: '2' }, { label: '邮箱', value: 'a@b.c' }] }])
    expect(text).toBe('王小明\n电话：1\n邮箱：a@b.c\n电话：2')
    expect(peopleToDraft(text)[0].lines.map((line) => `${line.label}:${line.value}`)).toEqual(['电话:1', '邮箱:a@b.c', '电话:2'])
    expect(parsePeople(text)[0].phone).toBe('1')
  })

  it('空行和空人员不写出，空格子给一张带电话/邮箱的空白卡', () => {
    expect(draftToText([{ name: '', lines: [{ label: '电话', value: '' }] }, { name: '李飞', lines: [{ label: '电话', value: '' }, { label: '备注', value: '课长' }] }])).toBe('李飞\n课长')
    expect(peopleToDraft('')).toEqual([{ name: '', lines: [{ label: '电话', value: '' }, { label: '邮箱', value: '' }] }])
  })

  it('第一行带冒号时一律是姓名，保存后不被挪到右侧', () => {
    const text = draftToText([{ name: '运营总监：万庆', lines: [{ label: '邮箱', value: 'qing.wan@jsszyk.com' }] }])
    expect(text).toBe('运营总监：万庆\n邮箱：qing.wan@jsszyk.com')
    expect(peopleToDraft(text)).toEqual([{ name: '运营总监：万庆', lines: [{ label: '邮箱', value: 'qing.wan@jsszyk.com' }] }])
    expect(peopleToDraft('QQ：123')[0].name).toBe('QQ：123')
  })
})

describe('pasted Excel cell text', () => {
  it('keeps a first line with a colon as the name and fills the rows from the following lines', () => {
    expect(peopleToDraft('运营总监：万庆\n邮箱：qing.wan@jsszyk.com\n电话：123\n\n研发经理：杨杰\n邮箱：yangjie@jsszyk.com')).toEqual([
      { name: '运营总监：万庆', lines: [{ label: '电话', value: '123' }, { label: '邮箱', value: 'qing.wan@jsszyk.com' }] },
      { name: '研发经理：杨杰', lines: [{ label: '邮箱', value: 'yangjie@jsszyk.com' }] },
    ])
  })
})
