import React from 'react'
import ReactDOM from 'react-dom/client'
import { createBrowserRouter } from 'react-router-dom'
import { ConfigProvider } from '@arco-design/web-react'
import { IconClose } from '@arco-design/web-react/icon'
import './styles/arco-components'
import './index.css'
import App from './App'
import AppRouter from './AppRouter'
import { QueryClientProvider } from '@tanstack/react-query'
import { bindQuerySessionLifecycle, queryClient } from './api/queryClient'
import { TABLE_PAGINATION } from './components/tablePagination'
import { focusReturnProps, installFocusReturn } from './utils/focusReturn'

installFocusReturn()

// 数据路由：useBlocker 才能拦住浏览器的后退/前进（上传中离开确认）。整个应用仍由 App 内部的 <Routes> 分发。
const router = createBrowserRouter([{ path: '*', element: <QueryClientProvider client={queryClient}><App /></QueryClientProvider> }])
const unbindQuerySession = bindQuerySessionLifecycle()
if (import.meta.hot) import.meta.hot.dispose(unbindQuerySession)

ReactDOM.createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    <ConfigProvider componentConfig={{
      Drawer: {
        ...focusReturnProps,
        closeIcon: <button type="button" className="drawer-close-button" aria-label="关闭抽屉"><IconClose /></button>,
      },
      Modal: {
        ...focusReturnProps,
        // Keep popups inside the dialog focus scope, outside its scrolling content.
        getChildrenPopupContainer: (node) => node.closest('.arco-modal-content')?.parentElement || document.body,
        closeIcon: <button type="button" className="drawer-close-button" aria-label="关闭弹窗"><IconClose /></button>,
      },
      Table: { borderCell: true, pagination: TABLE_PAGINATION },
      Pagination: TABLE_PAGINATION,
      Trigger: { updateOnScroll: true, escToClose: true },
      Popconfirm: {
        position: 'tr',
        triggerProps: {
          autoFitPosition: true,
          boundaryDistance: { left: 16, top: 16 },
          updateOnScroll: true,
        },
      },
    }}>
      <AppRouter router={router} />
    </ConfigProvider>
  </React.StrictMode>
)
