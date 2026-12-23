import type { CSSProperties, ReactNode } from 'react'

export type ActionSlot = ReactNode | false | null | undefined

export type ActionSlotsVariant =
  | 'project'
  | 'project-group'
  | 'account'
  | 'user'
  | 'role'
  | 'file'
  | 'oem-file'
  | 'outsource-customer'
  | 'outsource-field'
  | 'outsource-mail'
  | 'outsource-handoff'
  | 'storage'
  | 'single'

/** widths：逐个槽位指定宽度（px）。槽位组合随查看者权限变化的表格用它，不能按位置写 CSS。 */
export function actionSlots(slots: ActionSlot[], variant: ActionSlotsVariant, widths?: number[]) {
  return (
    <div className={`action-slots action-slots--${variant}`}>
      {slots.map((slot, index) => (
        <span
          // Keep action order stable; CSS removes empty slots from the layout.
          // oxlint-disable-next-line react/no-array-index-key -- The index identifies a fixed action slot; slots are never filtered or reordered.
          key={index}
          className={slot ? 'action-slot' : 'action-slot action-slot--empty'}
          aria-hidden={slot ? undefined : true}
          style={widths ? { '--action-slot-width': `${widths[index]}px` } as CSSProperties : undefined}
        >
          {slot || null}
        </span>
      ))}
    </div>
  )
}
