import { afterEach, describe, expect, it, vi } from 'vitest'
import { http } from '../api/client'
import { announcementUploads } from '../announcements/announcementUpload'
import { hasActiveUpload, resetUploadActivityForTests } from '../components/uploadActivity'

describe('公告附件上传登记为进行中上传', () => {
  afterEach(() => { vi.restoreAllMocks(); resetUploadActivityForTests() })

  it('上传期间离开守卫生效，完成或失败后释放', async () => {
    let finish!: (value: unknown) => void
    vi.spyOn(http, 'post').mockImplementationOnce(() => new Promise((resolve) => { finish = resolve }))
    const file = new File(['x'], 'a.pdf', { type: 'application/pdf' })
    const pending = announcementUploads.send(1, 'ATTACHMENT', file, 'k1', new AbortController().signal, () => {})
    await vi.waitFor(() => expect(hasActiveUpload()).toBe(true))
    finish({ data: { id: 1 } })
    await pending
    expect(hasActiveUpload()).toBe(false)

    vi.spyOn(http, 'post').mockRejectedValueOnce(new Error('boom'))
    await expect(announcementUploads.send(1, 'ATTACHMENT', file, 'k2', new AbortController().signal, () => {})).rejects.toThrow('boom')
    expect(hasActiveUpload()).toBe(false)
  })
})
