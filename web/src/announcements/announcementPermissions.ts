export const ANNOUNCEMENT_PERMISSIONS = {
  view: 'announcement:view',
  external: 'announcement:external',
  publish: 'announcement:publish',
  withdraw: 'announcement:withdraw',
  delete: 'announcement:delete',
  pin: 'announcement:pin',
  reads: 'announcement:reads',
} as const

// An external audience is an additional constraint on publication and never opens a page by itself.
export const ANNOUNCEMENT_MANAGEMENT_PERMISSIONS = [
  ANNOUNCEMENT_PERMISSIONS.publish, ANNOUNCEMENT_PERMISSIONS.withdraw, ANNOUNCEMENT_PERMISSIONS.delete,
  ANNOUNCEMENT_PERMISSIONS.pin, ANNOUNCEMENT_PERMISSIONS.reads,
]
export const ANNOUNCEMENT_CENTER_PERMISSIONS = [ANNOUNCEMENT_PERMISSIONS.view, ...ANNOUNCEMENT_MANAGEMENT_PERMISSIONS]
