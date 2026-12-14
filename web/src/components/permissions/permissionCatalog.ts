/**
 * 权限配置界面按系统里的页面组织，这里是「权限归哪一页」的唯一登记处。新增权限点必须在这里安排位置
 * （permission-pages.test.ts 按后端种子目录核对）。
 *
 * requires 只写真正的前提：没有它这项操作办不了。不要因为「顺手一起勾上」而添加，否则勾选会悄悄扩大授权
 * （例如 IPMS 的查看与连接设置是分开授权的，厂商目录的查看不随维护权限自动授予）。
 */
export type PermissionLevel = 'see' | 'do' | 'risk'
export type ScopeDomain = 'project' | 'oem_transfer' | 'announcement'

export interface PermissionItem { code: string; label: string; level: PermissionLevel; tip: string; requires?: string }
export interface PermissionPage { id: string; name: string; items: PermissionItem[]; scope?: ScopeDomain; note?: string }
export interface PermissionArea { name: string; pages: PermissionPage[] }

export const LEVEL_TITLES: Record<PermissionLevel, string> = { see: '查看', do: '可做的操作', risk: '重要操作' }

type Extra = Pick<PermissionItem, 'requires'>
const see = (code: string, label: string, tip: string, extra: Extra = {}): PermissionItem => ({ code, label, tip, level: 'see', ...extra })
const act = (code: string, label: string, tip: string, extra: Extra = {}): PermissionItem => ({ code, label, tip, level: 'do', ...extra })
const risk = (code: string, label: string, tip: string, extra: Extra = {}): PermissionItem => ({ code, label, tip, level: 'risk', ...extra })

const PROJECT = { requires: 'project:view' }
const ITEMS = { requires: 'outsource:view' }
const USER = { requires: 'user:manage' }
const ROLE = { requires: 'role:manage' }

export const PERMISSION_AREAS: PermissionArea[] = [
  { name: '仿真协作', pages: [
    { id: 'project', name: 'Robot 项目', scope: 'project', note: '工作台没有单独权限，随「查看项目」出现。', items: [
      see('project:view', '查看项目', '进入工作台与项目页面。项目负责人可确认、退回资料和重开项目，不需要另外勾选。'),
      act('project:create', '创建项目', '新建后直接开始，没有草稿状态。', PROJECT),
      act('project:update', '编辑项目', '只能编辑自己负责的项目。', PROJECT),
      act('project:status', '终止与重启', '只能操作自己负责的项目。', PROJECT),
      act('project:transfer', '转交负责人', '还需是该项目负责人、组织主管或系统管理员。', PROJECT),
      act('message:create', '发表留言', '内部账号只能在自己负责的项目留言。', PROJECT),
      act('file:upload', '上传文件', '内部账号只能传到自己负责的项目。', PROJECT),
      act('file:preview', '预览文件', '在浏览器里打开文件。', PROJECT),
      act('file:download', '下载文件', '下载到本机，含批量下载。', PROJECT),
      risk('project:delete', '删除项目', '只能删已终止的项目。组织主管即使没有勾选，也可删除所辖课别的。', PROJECT),
      risk('file:delete', '删除文件', '只能删自己负责项目里的文件。', PROJECT),
      risk('message:delete_any', '删除留言', '只能删自己负责项目里的留言。', PROJECT),
    ] },
    { id: 'supplier', name: '供应商管理', items: [
      see('supplier:view', '查看供应商', '仅查看供应商基本资料，不含账号和联络人。'),
      act('supplier:manage', '维护供应商', '新增、编辑、启停供应商与联络人。'),
      act('supplier:account', '维护账号', '新增、启停供应商登录账号。'),
      risk('supplier:reset_password', '重置账号密码', '重置供应商登录账号的密码。'),
      risk('supplier:account_export', '导出账号', '导出供应商登录账号资料。'),
      risk('supplier:contact_export', '导出联络人', '导出供应商联络人资料。'),
      risk('supplier:delete', '删除供应商', '仍有关联项目的供应商不能删除。', { requires: 'supplier:manage' }),
      risk('supplier:account_delete', '删除账号', '删除供应商登录账号。', { requires: 'supplier:account' }),
    ] },
  ] },
  { name: '工令协作', pages: [
    { id: 'outsource', name: '外发工令', items: [
      see('outsource:view', '查看工令', '进入外发工令列表，查看对接联络表。'),
      act('outsource:fill', '填写栏位', '填写「所有人可填」的栏位；指定角色或人员的栏位按栏位设定判断。', ITEMS),
      act('outsource:import', '导入工令', '已有导入分工的类型仅负责人和系统管理员可导入。', ITEMS),
      act('outsource:date_import', '导入 BOM 与发图', '从 Excel 导入两个日期栏位。', ITEMS),
      act('outsource:export', '导出工令', '导出列表为 Excel。', ITEMS),
      act('outsource:complete', '完成与重开', '手动标记工令已完成。', ITEMS),
      act('outsource:sync', '同步 IPMS', '查看工令后可同步所选工令。有 IPMS 连接设置权限时也可从设定页同步全部未完成工令。'),
      act('outsource:file_view', '打开档案', '预览、下载工令绑定的文件；没有此项只看得到文件名。', ITEMS),
      risk('outsource:send', '发送邮件', '从工令列表发给厂商，遵循发送分工。发出后无法撤回。查看发送记录和重发需另行授权。', ITEMS),
      risk('outsource:delete', '删除工令', '删除后不可恢复。', ITEMS),
    ] },
    { id: 'transfer', name: '文件传递单', scope: 'oem_transfer', items: [
      see('oem:transfer_view', '查看传递单', '进入传递单列表。'),
      risk('oem:transfer_create', '发给厂商', '进入传递单列表，创建、发送和删除本人草稿。'),
      act('oem:transfer_update', '编辑传递单', '仅可编辑本人草稿。'),
      act('oem:file_preview', '预览附件', '预览可见传递单的附件。发送人、经手审批人、厂商及工令档案另按业务规则判断。'),
      risk('oem:file_download', '下载附件', '下载可见传递单的附件。发送人、经手审批人、厂商及工令档案另按业务规则判断。'),
      risk('oem:transfer_delete', '删除本人草稿', '只可删除本人未发送的草稿。「发给厂商」已包含这项操作。'),
    ] },
    { id: 'approval', name: '审批', items: [
      act('oem:flow_approve', '处理审批', '通过或驳回指派给自己的任务。'),
      act('oem:flow_template_manage', '审批模板', '维护审批流程模板。'),
      act('oem:retention_template_manage', '删除策略', '附件保留与清理策略。'),
      act('oem:file_policy_manage', '文件策略', '允许的格式与大小。'),
      act('oem:notify_manage', 'ODM/OEMA 邮件规则', '在审批页的邮件提醒中设置工令协作邮件。能进入系统参数时，也可从邮件提醒规则设置。'),
      risk('oem:approval_recover', '审批异常处置', '处理卡住的审批。'),
    ] },
    { id: 'contact-sheet', name: '对接联络表', note: '有厂商目录入口时从「厂商与账号」打开。', items: [
      act('outsource:contact_manage', '维护联络表', '导入、编辑对接联络表。'),
    ] },
    { id: 'vendor', name: '厂商与账号', items: [
      see('oem:directory_view', '查看厂商与账号', '厂商与共享账号只读，不含联络人。'),
      act('oem:company_manage', '维护厂商', '新增、编辑、启停厂商。'),
      act('oem:contact_manage', '维护联络人', '邮件通知收件人。'),
      act('oem:account_manage', '维护账号', '厂商登录账号。'),
      risk('oem:company_delete', '删除厂商', '有业务记录的厂商不能删除。', { requires: 'oem:company_manage' }),
      risk('oem:account_delete', '删除账号', '删除厂商登录账号。', { requires: 'oem:account_manage' }),
    ] },
    { id: 'outsource-settings', name: '外发工令设定', items: [
      act('outsource:settings', '业务设定', '外发类型、默认抄送、客户简称、厂商邮箱。'),
      act('outsource:field_settings', '栏位设定', '栏位顺序、厂商可见范围与填写人。'),
    ] },
    { id: 'ipms', name: 'IPMS 资料', note: '查看与连接设置各自授权。', items: [
      see('outsource:ipms_view', '查看 IPMS 资料', '查看 IPMS 工令资料与抓取进度。'),
      risk('outsource:ipms_settings', 'IPMS 连接设置', '在外发工令设定中修改连接、凭据与同步计划，发起和确认抓取。'),
    ] },
    { id: 'announcement', name: '公告', scope: 'announcement', note: '所有人都能阅读发给自己的公告。', items: [
      risk('announcement:publish', '发布公告', '对内或对厂商发布。'),
      act('announcement:withdraw', '下架公告', '仅可下架本人发布的公告。'),
      risk('announcement:delete', '删除公告', '永久删除已下架公告和阅读明细。仅发布人或授权范围内的系统管理员可操作。'),
      act('announcement:pin', '置顶管理', '管理置顶顺序。'),
      act('announcement:reads', '阅读明细', '查看谁读过。'),
    ] },
    { id: 'records', name: '记录', items: [
      see('oem:audit_view', '查看审计记录', '查看工令协作的操作记录。'),
      see('outsource:mail_view', '查看发送记录', '查看外发工令邮件记录和下载附件。'),
      risk('outsource:mail_retry', '重新发送', '按原内容重发失败邮件，仍受发送分工限制。', { requires: 'outsource:mail_view' }),
    ] },
  ] },
  { name: '系统管理', pages: [
    { id: 'user', name: '用户管理', items: [
      see('user:view', '查看用户', '账号列表只读。'),
      act('user:create', '新增账号', '创建内部账号并选择可分配的角色。'),
      act('user:manage', '维护账号', '编辑姓名、邮箱、所属组织及登录网络。'),
      act('user:import', '导入账号', '从 Excel 批量建立内部账号。', { requires: 'user:create' }),
      act('outsource:type_owner_manage', '外发分工', '指定谁导入、谁发送哪些外发类型。', USER),
      risk('user:status', '启停账号', '启用或停用内部账号。'),
      risk('user:reset_password', '重置密码', '为内部账号重置登录密码。'),
      risk('user:export', '导出用户', '导出内部账号资料。'),
      risk('user:grant', '分配权限', '改角色、个人权限与数据范围，只能在委派范围内授权。', USER),
      risk('user:delete', '删除账号', '仍任主管或有业务记录的账号不能删除。', USER),
    ] },
    { id: 'dept', name: '组织架构', items: [
      see('dept:view', '查看组织', '组织树只读。'),
      act('dept:manage', '维护组织', '新增、编辑、启停组织。'),
      risk('dept:leader_manage', '设定主管', '未单独设置项目或传递单范围时，主管默认可查看所辖组织的数据。'),
      risk('dept:delete', '删除组织', '有下级组织时不能删除。', { requires: 'dept:manage' }),
    ] },
    { id: 'role', name: '角色与权限', items: [
      see('role:view', '查看角色', '角色与权限只读。'),
      act('role:manage', '维护角色', '新增、编辑、启停角色。分配角色权限还须单独授权。'),
      risk('role:grant', '分配角色权限', '修改角色的操作权限和数据范围，会影响绑定用户。', ROLE),
      risk('role:delete', '删除角色', '有绑定用户时不能删除。', ROLE),
    ] },
    { id: 'log', name: '操作日志', items: [
      see('log:view', '查看日志', '查看全部操作日志。'),
    ] },
    { id: 'system', name: '系统参数', items: [
      act('config:manage', '系统参数', '上传限制、登录网络等。'),
      act('mail:manage', '邮件服务器', 'SMTP、测试、发送记录。Robot 邮件规则需要它加「系统参数」。'),
      risk('storage:manage', '存储位置', '迁移文件存储路径。'),
      risk('backup:manage', '数据库备份', '备份计划与保存位置。'),
    ] },
    { id: 'dict', name: '数据字典', items: [
      see('dict:view', '查看字典', '查看项目与机型等字典项。'),
      act('dict:create', '新增字典项', '新增项目与机型等字典项。'),
      act('dict:manage', '维护字典', '编辑、启停字典项。'),
      risk('dict:delete', '删除字典项', '已被项目引用的只能停用。', { requires: 'dict:manage' }),
    ] },
  ] },
]

export const PERMISSION_PAGES = PERMISSION_AREAS.flatMap((area) => area.pages)

const byCode = new Map(PERMISSION_PAGES.flatMap((page) => page.items.map((item) => [item.code, { page, item }] as const)))

export const permissionItem = (code: string) => byCode.get(code)?.item

// 仅补齐必需的列表查看。维护、创建和带有附件下载等能力的前提都需明确选择。
export const canAutoGrant = (code: string) => code === 'project:view' || code === 'outsource:view'

/** 这些操作有多个入口。任一入口满足即可，不自动授予其中任何一个。 */
export function conditionalRequirement(code: string, selected: ReadonlySet<string>) {
  if (code === 'outsource:sync' && !selected.has('outsource:view') && !selected.has('outsource:ipms_settings')) {
    return '同步 IPMS 还需要「查看工令」或「IPMS 连接设置」'
  }
}

/** 「页面 · 操作」，用于变更摘要。 */
export const permissionTitle = (code: string, fallback = code) => {
  const found = byCode.get(code)
  return found ? `${found.page.name} · ${found.item.label}` : fallback
}

/** 已选权限里缺少的前提，返回缺的权限码。 */
export function missingRequirements(selected: ReadonlySet<string>) {
  const missing = new Set<string>()
  for (const code of selected) {
    const requires = byCode.get(code)?.item.requires
    if (requires && !selected.has(requires)) missing.add(requires)
  }
  return [...missing]
}
