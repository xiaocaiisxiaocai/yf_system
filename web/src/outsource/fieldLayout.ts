/** Older servers may still include the retired vendor handoff column in their layout. */
export function isCurrentOutsourceField(field: { key: string }) {
  return field.key !== 'electricalHandoff'
}
