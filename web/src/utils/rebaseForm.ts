import type { FormInstance } from '@arco-design/web-react'

export const REBASED_MESSAGE = '数据已被他人修改，已载入最新内容并保留你改过的项，请核对后再保存'

/**
 * 保存遇到版本冲突后，以最新记录为新基线：没改过的项换成新值，改过的保留用户输入。
 * 只换版本号会让下一次保存把别人改过、用户没碰过的项改回旧值。
 */
export function rebaseForm(form: FormInstance, before: Record<string, unknown>, after: Record<string, unknown>) {
  const untouched = Object.keys(after).filter((key) => (form.getFieldValue(key) ?? undefined) === (before[key] ?? undefined))
  form.setFieldsValue(Object.fromEntries(untouched.map((key) => [key, after[key] ?? undefined])))
}
