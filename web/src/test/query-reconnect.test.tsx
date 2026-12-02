import { describe, expect, it } from 'vitest'
import { act, render, waitFor } from '@testing-library/react'
import { useQuery } from '@tanstack/react-query'
import { createAppQueryClient } from '../api/queryClient'

// 浏览器验收（auth-edges O08）靠 offline→online 事件让工作台重新请求；这里钉住这个机制。
describe('app query client reconnect', () => {
  it('refetches active queries after the browser goes offline and back online', async () => {
    const client = createAppQueryClient()
    client.mount()
    let calls = 0
    function Probe() {
      useQuery({ queryKey: ['probe'], queryFn: async () => { calls += 1; return calls } }, client)
      return null
    }
    render(<Probe />)
    await waitFor(() => expect(calls).toBe(1))
    act(() => {
      window.dispatchEvent(new Event('offline'))
      window.dispatchEvent(new Event('online'))
    })
    await waitFor(() => expect(calls).toBe(2))
  })
})
