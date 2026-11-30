import { Message } from '@arco-design/web-react'
import axios from 'axios'
import { isQuietRequestError } from './quietRequest'

const NETWORK_MESSAGE = '网络连接失败，请稍后重试'
const TIMEOUT_MESSAGE = '请求超时，请稍后重试'

/**
 * User-facing text for a failed API call. A server message wins. Axios's own English
 * text (status lines, "canceled") never does: transport failures use the fixed Chinese
 * network/timeout copy, and every other Axios error uses the caller's fallback.
 * Non-Axios errors may still surface their own message.
 */
export function requestErrorMessage(error: unknown, fallback: string): string {
  const message = (error as { response?: { data?: { message?: unknown } } } | null)?.response?.data?.message
  if (typeof message === 'string' && message.trim()) return message
  if (axios.isAxiosError(error)) {
    if (error.code === 'ERR_NETWORK') return NETWORK_MESSAGE
    if (error.code === 'ECONNABORTED') return TIMEOUT_MESSAGE
    return fallback
  }
  if (error instanceof Error && error.message.trim()) return error.message
  return fallback
}

/**
 * 在 catch 里补充提示：全局拦截器已经为（未设置静默的）Axios 错误弹过一次，这里不再重复弹；
 * 静默请求和非 Axios 错误（如解析失败、会话变化）没有被拦截器提示过，才由这里展示。
 */
export function reportRequestError(error: unknown, fallback: string, message: (text: string) => void = Message.error) {
  if (isReportedByInterceptor(error)) return
  message(requestErrorMessage(error, fallback))
}

/** 全局拦截器是否已经为这个错误弹过提示（未设置静默的 Axios 错误）。 */
export function isReportedByInterceptor(error: unknown): boolean {
  return axios.isAxiosError(error) && !isQuietRequestError(error)
}
