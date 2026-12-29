import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { Message } from '@arco-design/web-react'
import { MemoryRouter } from 'react-router-dom'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({ get: vi.fn(), put: vi.fn(), post: vi.fn() }))

vi.mock('../../../api/client', () => ({ default: { get: mocks.get, put: mocks.put, post: mocks.post } }))

import SysConfig from '../../../pages/system/SysConfig'
import { useAuth } from '../../../store/auth'

const notificationPolicy = {
  globalEnabled: true,
  internalEnabled: true,
  supplierEnabled: true,
  events: {
    messageCreated: true,
    fileUploaded: true,
    projectStarted: true,
    projectTerminated: true,
    projectRestarted: true,
    projectReopened: true,
    projectMaterialReviewed: true,
    projectDueSoon: true,
    projectOverdue: true,
  },
  due: { internalEnabled: true, supplierEnabled: true, remindDaysBefore: 3 },
}

const baseMail = {
  configured: true,
  notificationsEnabled: true,
  notificationPolicy,
  queue: { pending: 0, sending: 0, sent: 0, failed: 0, cancelled: 0 },
  missingEmailCount: 0,
  missingEmailAccounts: [],
  recent: [],
}

const baseSmtp = {
  host: 'smtp.example.invalid',
  port: 465,
  username: 'sender@example.invalid',
  from: 'notice@example.invalid',
  security: 'Auto',
  hasPassword: true,
  configured: true,
  passwordNeedsUpdate: false,
}

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (reason?: unknown) => void
  const promise = new Promise<T>((ok, fail) => { resolve = ok; reject = fail })
  return { promise, resolve, reject }
}

function renderConfig() {
  return render(<MemoryRouter><SysConfig /></MemoryRouter>)
}

async function openSmtp(user: ReturnType<typeof userEvent.setup>) {
  await screen.findByRole('tab', { name: 'SMTP 配置' })
  await user.click(screen.getByRole('tab', { name: 'SMTP 配置' }))
  return screen.findByText('邮件发送')
}

async function openRules(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('tab', { name: '邮件提醒规则' }))
  return screen.findByRole('button', { name: '保存邮件提醒' })
}

describe('系统参数与 SMTP 生产界面', () => {
  beforeEach(() => {
    useAuth.setState({ permissions: ['config:manage', 'mail:manage'] })
    mocks.get.mockReset()
    mocks.get.mockImplementation(async (url: string) => ({
      data: url.endsWith('/mail-settings') ? baseSmtp : url.endsWith('/mail-status') ? baseMail : [],
    }))
    mocks.put.mockResolvedValue({ data: baseSmtp })
  })

  it.each([
    { permission: 'config:manage', tab: '系统参数', requests: ['/admin/system/configs'] },
    { permission: 'mail:manage', tab: 'SMTP 配置', requests: ['/admin/system/mail-status', '/admin/system/mail-settings', '/admin/system/mail-logs'] },
    { permission: 'backup:view', tab: '数据库备份', requests: [] },
  ])('opens with only $permission and asks only for what that permission may read', async ({ permission, tab, requests }) => {
    useAuth.setState({ permissions: [permission] })
    // The server refuses every other system read, exactly as it would for this account.
    mocks.get.mockImplementation(async (url: string) => {
      if (url.startsWith('/admin/system/') && !requests.includes(url)) throw new Error('403')
      return { data: url.endsWith('/mail-settings') ? baseSmtp : url.endsWith('/mail-status') ? baseMail : [] }
    })
    renderConfig()

    expect(await screen.findByRole('tab', { name: tab })).toHaveAttribute('aria-selected', 'true')
    expect(screen.getAllByRole('tab')).toHaveLength(1)
    // The mail log is requested by an effect that runs after the render that shows the tab, so it may not be sent yet.
    await waitFor(() => {
      const system = mocks.get.mock.calls.map(([url]) => url as string).filter((url) => url.startsWith('/admin/system/'))
      expect(system.sort()).toEqual([...requests].sort())
    })
  })

  it('edits internal networks and external hosts as one item per line', async () => {
    let stored = [
      { key: 'security.internal_networks', value: '10.0.0.0/8,172.16.0.0/12,::1' },
      { key: 'security.external_hosts', value: 'external.example.invalid:8090,203.0.113.10:8090' },
    ]
    mocks.get.mockImplementation(async (url: string) => ({
      data: url.endsWith('/configs') ? stored : url.endsWith('/mail-settings') ? baseSmtp : baseMail,
    }))
    mocks.put.mockImplementation(async (_url: string, { items }: { items: typeof stored }) => {
      stored = items.map(({ key, value }) => ({ key, value: value.replaceAll('\n', ',') }))
      return { data: {} }
    })
    const user = userEvent.setup()
    renderConfig()

    const networks = await screen.findByRole('textbox', { name: '内网网段' })
    const hosts = screen.getByRole('textbox', { name: '外网访问地址' })
    expect(networks).toHaveValue('10.0.0.0/8\n172.16.0.0/12\n::1')
    expect(hosts).toHaveValue('external.example.invalid:8090\n203.0.113.10:8090')
    expect(screen.getByRole('button', { name: '保存' })).toBeDisabled()

    const newNetworks = '10.0.0.0/8\nfd00::/8'
    const newHosts = 'external.example.invalid:8443\n[2001:db8::2]:8090'
    fireEvent.change(networks, { target: { value: newNetworks } })
    fireEvent.change(hosts, { target: { value: newHosts } })
    await user.click(screen.getByRole('button', { name: '保存' }))

    expect(mocks.put).toHaveBeenCalledWith('/admin/system/configs', { items: [
      { key: 'security.internal_networks', value: newNetworks },
      { key: 'security.external_hosts', value: newHosts },
    ] })
    await waitFor(() => expect(networks).toBeEnabled())
    expect(networks).toHaveValue(newNetworks)
    expect(hosts).toHaveValue(newHosts)
    expect(screen.getByRole('button', { name: '保存' })).toBeDisabled()
  })

  it('system config exposes mail configuration, queue outcomes and missing mailbox hints', async () => {
    mocks.get.mockImplementation(async (url: string) => {
      if (url === '/admin/system/configs') return { data: [{ key: 'storage.warn_percent', value: '85' }] }
      if (url === '/admin/system/mail-settings') return { data: { ...baseSmtp, configured: false, hasPassword: false } }
      // The server stops counting at 10,001; the pager shows that sentinel as 10000+.
      if (url === '/admin/system/mail-logs') return { data: { page: 1, pageSize: 20, total: 10_001, list: [
        { id: 11, action: 'EMAIL_FAILED', targetType: 'email_outbox', targetId: '11', detail: { error: 'SMTP 连接失败' }, createdAt: '2026-09-09T02:00:00Z' },
        { id: 12, action: 'EMAIL_CANCELLED_STALE', targetType: 'email_outbox', targetId: '12', detail: { reason: '项目状态已变化' }, createdAt: '2026-09-09T03:00:00Z' },
        { id: 13, action: 'EMAIL_FUTURE_ACTION', targetType: 'email_outbox', targetId: '13', detail: {}, createdAt: '2026-09-09T04:00:00Z' },
      ] } }
      return { data: {
        ...baseMail,
        configured: false,
        queue: { pending: 2, sending: 1, sent: 8, failed: 3, cancelled: 4 },
        latestSentAt: '2026-09-09T01:00:00Z',
        latestFailedAt: '2026-09-09T02:00:00Z',
        missingEmailCount: 1,
        missingEmailAccounts: [{ userId: 7, employeeNo: 'E7', realName: '未填邮箱', userType: 'INTERNAL', status: 'ACTIVE' }],
      } }
    })
    const user = userEvent.setup()
    renderConfig()

    expect(await screen.findByRole('tab', { name: '系统参数' })).toHaveAttribute('aria-selected', 'true')
    expect(screen.queryByText('邮件发送')).not.toBeInTheDocument()
    await openSmtp(user)
    expect(within(document.querySelector<HTMLElement>('.system-mail-editor')!).getByLabelText('SMTP 服务器')).toBeVisible()
    expect(within(document.querySelector<HTMLElement>('.system-mail-log')!).getByText('邮件日志')).toBeVisible()
    expect(screen.queryByRole('switch', { name: '邮件通知总开关' })).not.toBeInTheDocument()
    expect(screen.getAllByText('SMTP 未配置')).toHaveLength(2)
    expect(screen.getByText(/待发送/)).toHaveTextContent('2')
    expect(screen.getAllByText((_text, element) => element?.textContent === '失败 3')).toHaveLength(2)
    const missingEmailNotice = screen.getByText(/1 个启用内部账号未填写邮箱/)
    expect(missingEmailNotice).toHaveTextContent('未填邮箱（E7）')
    expect(missingEmailNotice).toHaveStyle({ color: 'var(--app-warning-text)' })
    expect(missingEmailNotice).not.toHaveClass('arco-typography-warning')
    expect(await screen.findByText('发送失败')).toBeVisible()
    expect(screen.getByText('已取消：事件失效')).toBeVisible()
    expect(screen.getByText('未知动作：EMAIL_FUTURE_ACTION')).toBeVisible()
    expect(within(document.querySelector<HTMLElement>('.system-mail-log')!).getByText('10000+ 条')).toBeVisible()
    expect(screen.queryByText('共 10001 条')).not.toBeInTheDocument()
  })

  it('mail log explains the current SMTP failure, filters by result and pages through older records', async () => {
    const retry = {
      id: 31, action: 'EMAIL_RETRY', targetType: 'email_outbox', targetId: '9', createdAt: '2026-11-08T02:37:10Z',
      detail: { error: 'SMTP 连接失败', failedStep: '连接与加密', diagnosis: '服务器中途断开连接（ConnectionReset）', reason: 'SMTP_UNAVAILABLE', recipient: 'u***@example.invalid', retryCount: 0, nextAttemptAt: '2026-11-08T03:07:10Z' },
    }
    const logCalls: Array<Record<string, unknown>> = []
    mocks.get.mockImplementation(async (url: string, config?: { params?: Record<string, unknown> }) => {
      if (url === '/admin/system/mail-settings') return { data: baseSmtp }
      if (url === '/admin/system/mail-status') return { data: {
        ...baseMail,
        queue: { pending: 11, sending: 0, sent: 208, failed: 0, cancelled: 22 },
        latestSentAt: '2026-11-06T00:04:39Z',
        latestFailedAt: retry.createdAt,
        latestFailure: retry,
      } }
      if (url === '/admin/system/mail-logs') {
        logCalls.push(config?.params ?? {})
        const page = Number(config?.params?.page ?? 1)
        return { data: { page, pageSize: config?.params?.pageSize, total: 145, list: [
          { ...retry, id: 30 + page },
          { id: 90 + page, action: 'EMAIL_TEST_DIAGNOSE', targetType: 'system', targetId: 'smtp', createdAt: '2026-11-08T03:46:44Z', detail: { reason: '连接、加密和登录均正常（未发送邮件）' } },
          { id: 95 + page, action: 'EMAIL_TEST_DIAGNOSE', targetType: 'system', targetId: 'smtp', createdAt: '2026-11-08T02:55:35Z', detail: { failedStep: '加密', reason: '服务器中途断开连接（ConnectionReset）' } },
        ] } }
      }
      return { data: [] }
    })
    const user = userEvent.setup()
    renderConfig()
    await openSmtp(user)

    const log = document.querySelector<HTMLElement>('.system-mail-log')!
    expect(await within(log).findByText(/发送失败：连接与加密：服务器中途断开连接（ConnectionReset）。11 封待发送/)).toBeVisible()
    expect(await within(log).findByText(/^连接与加密：服务器中途断开连接（ConnectionReset）；暂停发送，不计入重试次数；下次 .+；收件人 u\*\*\*@example\.invalid$/)).toBeVisible()
    expect(logCalls.at(-1)).toEqual({ scope: 'collaboration', result: 'all', page: 1, pageSize: 100 })
    expect(within(log).getByText('共 145 条')).toBeVisible()
    expect(within(log).getByText('连接检测：正常').closest('.arco-tag')).toHaveClass('arco-tag-green')
    expect(within(log).getByText('连接检测：失败').closest('.arco-tag')).toHaveClass('arco-tag-red')

    await user.click(within(log).getByRole('combobox', { name: '邮件日志结果' }))
    fireEvent.click(await screen.findByRole('option', { name: '失败与重试' }))
    await waitFor(() => expect(logCalls.at(-1)).toEqual({ scope: 'collaboration', result: 'problem', page: 1, pageSize: 100 }))

    fireEvent.click(log.querySelector<HTMLElement>('.arco-pagination-item-next')!)
    await waitFor(() => expect(logCalls.at(-1)).toEqual({ scope: 'collaboration', result: 'problem', page: 2, pageSize: 100 }))
    await user.click(await within(log).findByText('100 条/页'))
    expect(within(log).getAllByRole('option', { name: /条\/页$/ }).map(option => option.textContent)).toEqual(['50 条/页', '100 条/页', '200 条/页', '500 条/页'])
    fireEvent.click(screen.getByRole('option', { name: '500 条/页' }))
    await waitFor(() => expect(logCalls.at(-1)).toEqual({ scope: 'collaboration', result: 'problem', page: 1, pageSize: 500 }))
    expect(await within(log).findByText('500 条/页')).toBeVisible()
  })

  it('retry now resumes paused delivery from the failure alert and refreshes the queue', async () => {
    mocks.post.mockClear()
    const failure = {
      id: 31, action: 'EMAIL_RETRY', targetType: 'email_outbox', targetId: '9', createdAt: '2026-11-08T02:37:10Z',
      detail: { failedStep: '连接与加密', diagnosis: '服务器中途断开连接（ConnectionReset）', reason: 'SMTP_UNAVAILABLE', reconnects: 2 },
    }
    let recovered = false
    mocks.get.mockImplementation(async (url: string) => {
      if (url === '/admin/system/mail-settings') return { data: baseSmtp }
      if (url === '/admin/system/mail-status') return { data: recovered
        ? { ...baseMail, queue: { ...baseMail.queue, sent: 11 }, latestSentAt: '2026-11-08T03:00:00Z', latestFailedAt: failure.createdAt, latestFailure: failure }
        : { ...baseMail, queue: { ...baseMail.queue, pending: 11 }, latestFailedAt: failure.createdAt, latestFailure: failure } }
      if (url === '/admin/system/mail-logs') return { data: { page: 1, pageSize: 20, total: 1, list: [failure] } }
      return { data: [] }
    })
    mocks.post.mockImplementation(async () => { recovered = true; return { data: { rescheduled: 11 } } })
    const success = vi.spyOn(Message, 'success').mockImplementation(() => () => undefined)
    const user = userEvent.setup()
    renderConfig()
    await openSmtp(user)

    const log = document.querySelector<HTMLElement>('.system-mail-log')!
    expect(await within(log).findByText(/11 封待发送/)).toBeVisible()
    expect(within(log).queryByRole('button', { name: '立即重试' })).toBeNull()
    act(() => useAuth.setState({ permissions: ['config:manage', 'mail:manage', 'mail:retry'] }))
    await user.click(await within(log).findByRole('button', { name: '立即重试' }))
    expect(await screen.findByText(/Robot 和 ODM\/OEMA 全部业务/)).toBeVisible()
    expect(mocks.post).not.toHaveBeenCalled()
    fireEvent.click(await screen.findByRole('button', { name: '确认重试' }))

    expect(mocks.post).toHaveBeenCalledWith('/admin/system/mail-retry')
    await waitFor(() => expect(success).toHaveBeenCalledWith('已恢复发送，11 封邮件正在重新发送'))
    await waitFor(() => expect(within(log).queryByRole('button', { name: '立即重试' })).not.toBeInTheDocument())
    success.mockRestore()
  })

  it('SMTP editor preserves authorization codes, retries failed saves, and keeps unrelated edits', async () => {
    let stored = { ...baseSmtp }
    let configValue = 'pdf'
    let fail = true
    const writes: Array<{ url: string; body: Record<string, unknown> }> = []
    mocks.get.mockImplementation(async (url: string) => ({
      data: url.endsWith('/mail-settings') ? stored
        : url.endsWith('/configs') ? [{ key: 'upload.allowed_exts', value: configValue }]
          : baseMail,
    }))
    mocks.put.mockImplementation(async (url: string, body: Record<string, unknown>) => {
      writes.push({ url, body })
      if (fail) throw new Error('simulated save failure')
      if (url.endsWith('/configs')) {
        configValue = (body.items as Array<{ key: string; value: string }>).find((item) => item.key === 'upload.allowed_exts')?.value ?? configValue
        return { data: {} }
      }
      const { password: _password, ...fields } = body
      stored = { ...stored, ...fields, hasPassword: true } as typeof stored
      return { data: stored }
    })
    const user = userEvent.setup()
    renderConfig()
    await openSmtp(user)

    await user.click(screen.getByRole('combobox', { name: 'SMTP 连接加密' }))
    fireEvent.click(await screen.findByText('STARTTLS（通常为 587）'))
    const port = screen.getByRole('spinbutton', { name: 'SMTP 端口' })
    await user.clear(port)
    await user.type(port, '587')
    await openRules(user)
    await user.click(screen.getByRole('switch', { name: '内部员工邮件通知' }))
    await openSmtp(user)
    await user.click(screen.getByRole('button', { name: '保存邮箱设置' }))
    await waitFor(() => expect(screen.getByRole('button', { name: '保存邮箱设置' })).not.toHaveClass('arco-btn-loading'))
    expect(port).toHaveValue('587')

    fail = false
    await user.click(screen.getByRole('button', { name: '保存邮箱设置' }))
    await waitFor(() => expect(writes.at(-1)).toMatchObject({
      url: '/admin/system/mail-settings',
      body: { password: null, security: 'StartTls', port: 587 },
    }))
    await openRules(user)
    expect(screen.getByRole('switch', { name: '内部员工邮件通知' })).not.toBeChecked()
    await openSmtp(user)

    const password = screen.getByLabelText('邮箱密码或授权码')
    fireEvent.change(password, { target: { value: 'new-fixture-code' } })
    await user.click(screen.getByRole('button', { name: '保存邮箱设置' }))
    await waitFor(() => expect(writes.at(-1)?.body.password).toBe('new-fixture-code'))
    expect(password).toHaveValue('')

    const beforeIdentityChange = writes.length
    const host = screen.getByLabelText('SMTP 服务器')
    fireEvent.change(host, { target: { value: 'other.example.invalid' } })
    await user.click(screen.getByRole('button', { name: '保存邮箱设置' }))
    expect(writes).toHaveLength(beforeIdentityChange)
    fireEvent.change(password, { target: { value: 'replacement-fixture-code' } })
    await user.click(screen.getByRole('button', { name: '保存邮箱设置' }))
    await waitFor(() => expect(writes.at(-1)).toMatchObject({ body: { host: 'other.example.invalid', password: 'replacement-fixture-code' } }))

    fireEvent.change(password, { target: { value: 'unsaved-mail-code' } })
    await user.click(screen.getByRole('tab', { name: '系统参数' }))
    const allowed = screen.getByLabelText('允许上传类型')
    fireEvent.change(allowed, { target: { value: 'pdf,cfgtest' } })
    const systemCard = screen.getByText('允许上传类型').closest('.arco-card')
    expect(systemCard).not.toBeNull()
    await user.click(within(systemCard as HTMLElement).getByRole('button', { name: '保存' }))
    await waitFor(() => expect(configValue).toBe('pdf,cfgtest'))
    await openSmtp(user)
    expect(screen.getByLabelText('邮箱密码或授权码')).toHaveValue('unsaved-mail-code')
  }, 15_000)

  it('unreadable SMTP authorization code cannot be retained by an empty save', async () => {
    const settings = { ...baseSmtp, from: 'sender@example.invalid', configured: false, passwordNeedsUpdate: true }
    const writes: Array<{ url: string; body: Record<string, unknown> }> = []
    let initialStatusRead = false
    mocks.get.mockImplementation(async (url: string) => {
      if (url.endsWith('/mail-settings')) return { data: settings }
      if (url.endsWith('/configs')) return { data: [] }
      if (!initialStatusRead) {
        initialStatusRead = true
        return { data: baseMail }
      }
      throw new Error('status refresh failed')
    })
    mocks.put.mockImplementation(async (url: string, body: Record<string, unknown>) => {
      writes.push({ url, body })
      return { data: { ...settings, ...body, passwordNeedsUpdate: false, configured: true } }
    })
    const warning = vi.spyOn(Message, 'warning')
    const user = userEvent.setup()
    renderConfig()
    await openSmtp(user)

    expect(screen.getByLabelText('邮箱密码或授权码')).toHaveAttribute('placeholder', '请输入邮箱密码或授权码')
    const port = screen.getByRole('spinbutton', { name: 'SMTP 端口' })
    await user.clear(port)
    await user.type(port, '587')
    await user.click(screen.getByRole('button', { name: '保存邮箱设置' }))
    expect(writes).toHaveLength(0)
    expect(warning).toHaveBeenCalledWith('已保存的授权码无法读取，请重新填写并保存')

    fireEvent.change(screen.getByLabelText('邮箱密码或授权码'), { target: { value: 'replacement-fixture-code' } })
    await user.click(screen.getByRole('button', { name: '保存邮箱设置' }))
    await waitFor(() => expect(writes).toHaveLength(1))
    expect(writes[0].body.password).toBe('replacement-fixture-code')
    expect(warning).toHaveBeenCalledWith('邮箱设置已保存，但邮件状态刷新失败，请稍后刷新页面')
    expect(screen.getByLabelText('邮箱密码或授权码')).toHaveValue('')
    expect(screen.getByLabelText('邮箱密码或授权码')).toHaveAttribute('placeholder', '已设置，留空保持原值')
  })

  it('system config freezes edits during save and keeps the committed value when refresh fails', async () => {
    const write = deferred<{ data: unknown }>()
    const refresh = deferred<{ data: unknown }>()
    let statusGets = 0
    mocks.get.mockImplementation(async (url: string) => {
      if (url.endsWith('/configs')) return { data: [] }
      if (url.endsWith('/mail-settings')) return { data: { ...baseSmtp, host: '', username: '', from: '', hasPassword: false, configured: false } }
      statusGets += 1
      if (statusGets === 1) return { data: baseMail }
      return refresh.promise
    })
    mocks.put.mockImplementation(async (url: string, body: { items: Array<{ key: string; value: string }> }) => {
      expect(url).toBe('/admin/system/configs')
      expect(body.items).toContainEqual({ key: 'notify.internal.enabled', value: 'false' })
      return write.promise
    })
    const warning = vi.spyOn(Message, 'warning')
    const user = userEvent.setup()
    renderConfig()
    await openRules(user)

    const notification = screen.getByRole('switch', { name: '内部员工邮件通知' })
    await user.click(notification)
    await user.click(screen.getByRole('button', { name: '保存邮件提醒' }))
    expect(notification).toBeDisabled()
    expect(screen.getByRole('button', { name: '保存邮件提醒' })).toBeDisabled()
    fireEvent.click(notification)
    expect(notification).not.toBeChecked()

    await act(async () => write.resolve({ data: {} }))
    await waitFor(() => expect(statusGets).toBe(2))
    await act(async () => refresh.reject(new Error('simulated refresh failure after commit')))
    await waitFor(() => expect(notification).toBeEnabled())
    expect(notification).not.toBeChecked()
    expect(screen.getByRole('button', { name: '保存邮件提醒' })).toBeDisabled()
    expect(warning).toHaveBeenCalledWith('邮件提醒设置已保存，但状态刷新失败，请稍后刷新页面')
  })

  it('email rules save the status-change switches and the due reminder settings', async () => {
    const writes: Array<Array<{ key: string; value: string }>> = []
    mocks.get.mockImplementation(async (url: string) => {
      if (url.endsWith('/configs')) return { data: [] }
      if (url.endsWith('/mail-settings')) return { data: baseSmtp }
      return { data: baseMail }
    })
    mocks.put.mockImplementation(async (_url: string, body: { items: Array<{ key: string; value: string }> }) => {
      writes.push(body.items)
      return { data: {} }
    })
    const user = userEvent.setup()
    renderConfig()
    await openRules(user)

    expect(screen.queryByRole('switch', { name: '提交验收邮件提醒' })).not.toBeInTheDocument()
    await user.click(screen.getByRole('switch', { name: '终止项目邮件提醒' }))
    await user.click(screen.getByRole('switch', { name: '到期提醒发给厂商' }))
    const days = screen.getByRole('spinbutton', { name: '到期提前提醒天数' })
    await user.clear(days)
    await user.type(days, '7')
    fireEvent.blur(days)
    await user.click(screen.getByRole('button', { name: '保存邮件提醒' }))

    await waitFor(() => expect(writes).toHaveLength(1))
    expect(writes[0]).toContainEqual({ key: 'notify.event.project_terminated', value: 'false' })
    expect(writes[0]).toContainEqual({ key: 'notify.event.project_started', value: 'true' })
    expect(writes[0]).toContainEqual({ key: 'notify.due.supplier.enabled', value: 'false' })
    expect(writes[0]).toContainEqual({ key: 'notify.due.remind_days_before', value: '7' })
    expect(writes[0].some((item) => item.key === 'notify.event.project_submitted')).toBe(false)
  })

  it('retention and upload quota parameters are edited in days, items and GB but saved in stored units', async () => {
    const writes: Array<Array<{ key: string; value: string }>> = []
    mocks.get.mockImplementation(async (url: string) => {
      if (url.endsWith('/configs')) {
        return { data: [
          { key: 'retention.audit_days', value: '30', description: '操作日志保留天数', updatedAt: '2026-10-31T00:00:00Z' },
          { key: 'upload.max_pending_bytes_per_user', value: String(20 * 1024 ** 3), description: '每人未完成上传总量', updatedAt: '2026-10-31T00:00:00Z' },
        ] }
      }
      if (url.endsWith('/mail-settings')) return { data: baseSmtp }
      return { data: baseMail }
    })
    mocks.put.mockImplementation(async (_url: string, body: { items: Array<{ key: string; value: string }> }) => {
      writes.push(body.items)
      return { data: {} }
    })
    const user = userEvent.setup()
    renderConfig()

    const days = await screen.findByRole('spinbutton', { name: '操作日志保留天数' })
    const quota = screen.getByRole('spinbutton', { name: '每人未完成上传总量' })
    expect(days).toHaveValue('30')
    expect(quota).toHaveValue('20')
    await user.clear(days)
    await user.type(days, '90')
    fireEvent.blur(days)
    await user.clear(quota)
    await user.type(quota, '2')
    fireEvent.blur(quota)
    await user.click(screen.getByRole('button', { name: '保存' }))

    await waitFor(() => expect(writes).toHaveLength(1))
    expect(writes[0]).toContainEqual({ key: 'retention.audit_days', value: '90' })
    expect(writes[0]).toContainEqual({ key: 'upload.max_pending_bytes_per_user', value: String(2 * 1024 ** 3) })
  })
})
