import { Spin } from '@arco-design/web-react'

/** 页面分包加载时的占位。布局内和最外层的 Suspense 共用。 */
export default function PageLoader() {
  return (
    <div className="page-loader">
      <Spin size={36} tip="正在加载页面…" />
    </div>
  )
}
