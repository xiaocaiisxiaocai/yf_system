import { RouterProvider, type RouterProviderProps } from 'react-router-dom'

/**
 * 路由更新不放进 `startTransition`（React Router 7 默认会放）。
 *
 * React 18 在 transition 分片渲染的间隙收到类组件的 `setState` 时，若同一次渲染随后又处理到该组件，这条更新会永久丢失
 * （`processUpdateQueue` 只在队列原本非空时才登记插入的更新，React 19 已修）。Arco 的弹层靠 200 ms 定时器里的
 * `setState` 从“进入中”变为可点击，丢了就一直停在 `pointer-events: none`：看得见、点不动。
 * 筛选条件写进网址的页面每次选择都会导航，正好撞上。升级到 React 19 之前不要去掉这个开关。
 */
export default function AppRouter({ router }: Pick<RouterProviderProps, 'router'>) {
  return <RouterProvider router={router} useTransitions={false} />
}
