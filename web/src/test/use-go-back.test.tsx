import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { BrowserRouter, Route, Routes, useLocation, useNavigate } from 'react-router-dom'
import { describe, expect, it } from 'vitest'
import { useGoBack } from '../hooks/useGoBack'

function Detail() {
  const goBack = useGoBack('/fallback')
  return <button type="button" onClick={goBack}>返回</button>
}
function List() {
  const navigate = useNavigate()
  const location = useLocation()
  return <><p>{location.search}</p><button type="button" onClick={() => navigate('/detail')}>打开详情</button></>
}
const routes = (
  <Routes>
    <Route path="/list" element={<List />} />
    <Route path="/detail" element={<Detail />} />
    <Route path="/fallback" element={<p>兜底页</p>} />
  </Routes>
)

describe('详情页返回', () => {
  it('从列表进入时原路退回，列表的筛选参数保持不变', async () => {
    const user = userEvent.setup()
    // 路由器用浏览器历史记录；这里和真实页面一样从一个已有的地址开始。
    window.history.replaceState(null, '', '/list?status=SEALED&page=2')
    render(<BrowserRouter>{routes}</BrowserRouter>)
    await user.click(screen.getByText('打开详情'))
    await user.click(screen.getByText('返回'))
    expect(await screen.findByText('?status=SEALED&page=2')).toBeInTheDocument()
  })

  it('直接打开详情地址时去兜底页面', async () => {
    const user = userEvent.setup()
    window.history.replaceState(null, '', '/detail')
    render(<BrowserRouter>{routes}</BrowserRouter>)
    await user.click(screen.getByText('返回'))
    expect(await screen.findByText('兜底页')).toBeInTheDocument()
  })
})
