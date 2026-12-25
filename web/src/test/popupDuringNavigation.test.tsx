import { Select } from '@arco-design/web-react'
import { createRoot, type Root } from 'react-dom/client'
import { createMemoryRouter, useSearchParams } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import AppRouter from '../AppRouter'

/** 每行占用 5 ms，正好用完 React 的一个时间片：可中断的渲染会在每行之后让出主线程，排队的定时器得以插入。 */
const SLOW_ROWS = 30
const POPUP_ANIMATION_MS = 200
const PATIENT = { timeout: 15_000, interval: 5 }

let host: HTMLElement
let root: Root
/** 被扣住的弹层动画定时器；渲染到中途时放行，不依赖机器快慢。 */
let releaseAnimation: () => number
let releasedDuringRender = 0

/** 模拟一行表格的渲染开销；渲染到三分之一处放行弹层动画。 */
function spendRowBudget(index: number) {
  const until = performance.now() + 5
  while (performance.now() < until) { /* 占用一个时间片 */ }
  if (index === SLOW_ROWS / 3) releasedDuringRender += releaseAnimation()
}

function SlowRow({ index, filter }: { index: number; filter: string }) {
  if (filter) spendRowBudget(index)
  return <i />
}

function FilterPage() {
  const [params, setParams] = useSearchParams()
  const filter = params.get('f') ?? ''
  return (
    <>
      <button type="button" onClick={() => setParams({ f: 'x' })}>筛选</button>
      <output>{filter}</output>
      {Array.from({ length: SLOW_ROWS }, (_, index) => <SlowRow key={index} index={index} filter={filter} />)}
      <Select placeholder="对象类型"><Select.Option value="project">项目</Select.Option></Select>
    </>
  )
}

const actFlag = globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }
let previousActFlag: boolean | undefined

beforeEach(() => {
  // act（Testing Library 的 fireEvent 也会包一层）会同步清空队列，绕过分片渲染；这里要的正是真实调度。
  previousActFlag = actFlag.IS_REACT_ACT_ENVIRONMENT
  actFlag.IS_REACT_ACT_ENVIRONMENT = false

  const realSetTimeout = globalThis.setTimeout
  const held: Array<() => void> = []
  vi.spyOn(globalThis, 'setTimeout').mockImplementation(((callback: () => void, delay?: number) => {
    if (delay !== POPUP_ANIMATION_MS) return realSetTimeout(callback, delay)
    held.push(callback)
    return 0
  }) as unknown as typeof setTimeout)
  releasedDuringRender = 0
  releaseAnimation = () => {
    const due = held.splice(0)
    due.forEach((callback) => realSetTimeout(() => {
      // 浏览器的定时器里 window.event 是 undefined；jsdom 会残留上一次 click，让 React 误判为最高优先级的更新。
      vi.stubGlobal('event', undefined)
      callback()
    }, 0))
    return due.length
  }

  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})

afterEach(() => {
  root.unmount()
  host.remove()
  actFlag.IS_REACT_ACT_ENVIRONMENT = previousActFlag
})

it('弹层打开动画在导航重绘途中结束时，弹层仍变为可点击', async () => {
  // jsdom 没有布局，Arco 不写 trigger-placement，只能按类名找弹层。
  const popup = () => document.querySelector<HTMLElement>('.arco-trigger')
  root.render(<AppRouter router={createMemoryRouter([{ path: '*', element: <FilterPage /> }])} />)
  await expect.poll(() => host.querySelector('.arco-select'), PATIENT).toBeTruthy()

  host.querySelector<HTMLElement>('.arco-select')!.click()
  await expect.poll(() => popup()?.className, PATIENT).toContain('slideDynamicOrigin-appear-active')
  expect(popup()!.style.pointerEvents).toBe('none')

  host.querySelector('button')!.click()
  await expect.poll(() => host.querySelector('output')?.textContent, PATIENT).toBe('x')
  expect(releasedDuringRender).toBeGreaterThan(0)
  await expect.poll(() => popup()?.style.pointerEvents, { timeout: 3_000 }).toBe('auto')
})
