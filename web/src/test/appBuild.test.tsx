import { act, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, useNavigate } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { newerServerBuild, noteServerBuild, reloadIntoNewerBuild, resetAppBuildForTests } from '../api/appBuild'
import AppUpdateNotice from '../components/AppUpdateNotice'
import { documentNavigation } from '../components/documentNavigation'
import { resetUnsavedChangesForTests, retainUnsavedChanges } from '../components/unsavedChanges'
import { retainActiveUpload } from '../components/uploadActivity'

function stampPage(build: string | null) {
  document.head.querySelectorAll('meta[name="yf-build"]').forEach(meta => meta.remove())
  if (build === null) return
  const meta = document.createElement('meta')
  meta.name = 'yf-build'
  meta.content = build
  document.head.append(meta)
}

function Navigator() {
  const navigate = useNavigate()
  return <button type="button" onClick={() => navigate('/other')}>换页</button>
}

describe('app build check', () => {
  let reload: ReturnType<typeof vi.spyOn>

  beforeEach(() => {
    resetAppBuildForTests()
    resetUnsavedChangesForTests()
    sessionStorage.clear()
    reload = vi.spyOn(documentNavigation, 'reload').mockImplementation(() => undefined)
  })

  afterEach(() => {
    vi.restoreAllMocks()
    stampPage(null)
  })

  it('ignores the header when the page has no build stamp (dev server)', () => {
    stampPage(null)
    noteServerBuild({ 'x-yf-build': 'new' })
    expect(newerServerBuild()).toBeNull()
  })

  it('ignores responses without the header or with the running build', () => {
    stampPage('old')
    noteServerBuild({})
    noteServerBuild(undefined)
    noteServerBuild({ 'x-yf-build': 'old' })
    expect(newerServerBuild()).toBeNull()
  })

  it('remembers a newer server build and reloads into it only once', () => {
    stampPage('old')
    noteServerBuild({ 'x-yf-build': 'new' })
    expect(newerServerBuild()).toBe('new')
    expect(reloadIntoNewerBuild()).toBe(true)
    expect(reload).toHaveBeenCalledTimes(1)
    // A proxy still serving the old page must not cause a reload loop.
    expect(reloadIntoNewerBuild()).toBe(false)
    expect(reload).toHaveBeenCalledTimes(1)
  })

  it('does not reload while there are unsaved changes or an active upload', () => {
    stampPage('old')
    noteServerBuild({ 'x-yf-build': 'new' })
    const releaseDraft = retainUnsavedChanges()
    expect(reloadIntoNewerBuild()).toBe(false)
    releaseDraft()
    const releaseUpload = retainActiveUpload()
    expect(reloadIntoNewerBuild()).toBe(false)
    releaseUpload()
    expect(reload).not.toHaveBeenCalled()
    expect(reloadIntoNewerBuild()).toBe(true)
  })

  it('shows the notice, refreshes on demand and reloads on the next page change', async () => {
    const user = userEvent.setup()
    stampPage('old')
    render(<MemoryRouter initialEntries={['/items']}><Navigator /><AppUpdateNotice /></MemoryRouter>)
    expect(screen.queryByText('系统已更新')).not.toBeInTheDocument()

    act(() => noteServerBuild({ 'x-yf-build': 'new' }))
    expect(screen.getByText('系统已更新')).toBeInTheDocument()
    expect(reload).not.toHaveBeenCalled()

    await user.click(screen.getByRole('button', { name: '立即刷新' }))
    expect(reload).toHaveBeenCalledTimes(1)

    sessionStorage.clear()
    await user.click(screen.getByRole('button', { name: '换页' }))
    expect(reload).toHaveBeenCalledTimes(2)
  })
})
