/**
 * 上传、下载按账号每分钟限次（429）。一次要发起很多个时，超出的部分等窗口过去再发，而不是整批失败。
 */
export const RATE_LIMIT_RETRY_MS = 10_000
/** 合计 70 秒，长于服务端一分钟的窗口。 */
const RATE_LIMIT_RETRIES = 7

const delay = (ms: number) => new Promise<void>((resolve) => { setTimeout(resolve, ms) })

export async function waitOutRateLimit<T>(
  start: () => Promise<T>, onWait?: () => void, pause: (ms: number) => Promise<void> = delay,
): Promise<T> {
  for (let attempt = 0; ; attempt++) {
    try {
      return await start()
    } catch (error) {
      if (attempt >= RATE_LIMIT_RETRIES || (error as { response?: { status?: number } })?.response?.status !== 429) throw error
      onWait?.()
      await pause(RATE_LIMIT_RETRY_MS)
    }
  }
}
