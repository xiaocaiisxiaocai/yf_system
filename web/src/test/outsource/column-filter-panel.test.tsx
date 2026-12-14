import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import ColumnFilterPanel from '../../outsource/components/ColumnFilterPanel'

describe('编码栏位的表头筛选', () => {
  it('直接勾选选项（不套下拉框），按钮一直可点', async () => {
    const user = userEvent.setup()
    const apply = vi.fn()
    render(<ColumnFilterPanel label="出机状态" value="1" words={{ '0': '未出机', '1': '已出机' }} onApply={apply} />)
    expect(screen.queryByRole('combobox')).not.toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: '已出机' })).toBeChecked()
    await user.click(screen.getByRole('checkbox', { name: '未出机' }))
    await user.click(screen.getByRole('button', { name: '筛选' }))
    expect(apply).toHaveBeenLastCalledWith('1 0')
    await user.click(screen.getByRole('button', { name: '重置' }))
    expect(apply).toHaveBeenLastCalledWith('')
    expect(screen.getByRole('checkbox', { name: '已出机' })).not.toBeChecked()
  })
})
