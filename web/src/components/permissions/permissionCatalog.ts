/**
 * 权限配置界面按系统里的页面组织，这里是「权限归哪一页」的唯一登记处。新增权限点必须在这里安排位置
 * （permission-pages.test.ts 按后端种子目录核对）。
 *
 * requires 只写真正的前提：没有它这项操作办不了。不要因为「顺手一起勾上」而添加，否则勾选会悄悄扩大授权
 * （例如 IPMS 的查看与连接设置是分开授权的，厂商目录的查看不随维护权限自动授予）。
 */
export type PermissionLevel = 'see' | 'do' | 'risk'
export type ScopeDomain = 'project' | 'oem_transfer' | 'announcement'

export interface PermissionItem { code: string; label: string; level: PermissionLevel; tip: string; requires?: string; additionallyRequires?: string }
export interface PermissionPage { id: string; name: string; items: PermissionItem[]; scope?: ScopeDomain; note?: string }
export interface PermissionArea { name: string; pages: PermissionPage[] }

export const LEVEL_TITLES: Record<PermissionLevel, string> = { see: '查看', do: '可做的操作', risk: '重要操作' }

type Extra = Pick<PermissionItem, 'requires' | 'additionallyRequires'>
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
      see('project:view', '查看项目', '查看工作台、可见项目、留言及阅读明细。另授「资料确认与重开」后，项目负责人可确认、退回资料和重开项目。'),
      act('project:create', '创建项目', '新建项目后直接开始。复制现有项目及文件需另行授权。', PROJECT),
      risk('project:copy', '复制项目及文件', '复制可见项目及可用文件，沿用原供应商，由复制人负责新项目。', { requires: 'project:create' }),
      act('project:review', '资料确认与重开', '负责人可确认完成或退回供应商资料，也可重开已完成项目。', PROJECT),
      act('project:update', '编辑项目', '只能编辑自己负责的在办项目。', PROJECT),
      act('project:status', '终止与重启', '负责人可终止在办项目或重启已终止项目。重开已完成项目需另行授权。', PROJECT),
      act('project:transfer', '转交负责人', '还需是该项目负责人、组织主管或系统管理员。', PROJECT),
      act('message:create', '发表留言', '内部账号限本人负责的在办项目，可终止项目内未完成的上传。供应商限本公司可操作项目，可按规则限时撤回本人留言。', PROJECT),
      act('file:upload', '上传文件', '内部账号限本人负责的在办项目，可终止项目内未完成的上传。供应商限本公司可操作项目，可按规则限时撤回本人的上传。', PROJECT),
      act('file:preview', '预览文件', '在浏览器中预览可见项目的文件。下载需另行授权。', PROJECT),
      act('file:download', '下载文件', '下载可见项目的文件，含批量下载。', PROJECT),
      risk('project:delete', '删除项目', '只可删除符合条件的已终止项目，同时删除项目内文件、留言和履历。组织主管也须持有此权限。', PROJECT),
      risk('file:delete', '删除文件', '只能删自己负责项目里的文件。', PROJECT),
      risk('message:delete_any', '删除留言', '只能删除本人负责的在办项目中的留言。', PROJECT),
    ] },
    { id: 'supplier', name: '供应商管理', items: [
      see('supplier:view', '查看供应商', '仅查看供应商基本资料，不含账号和联络人。'),
      act('supplier:manage', '维护供应商', '新增、编辑、启停供应商与联络人。停用供应商会撤销关联账号的刷新会话。'),
      act('supplier:account', '维护账号', '新增、启停供应商登录账号，创建时可选供应商角色。'),
      risk('supplier:account_import', '导入账号', '批量创建供应商账号，角色须符合供应商账号限制。', { requires: 'supplier:account' }),
      risk('supplier:contact_import', '导入联络人', '批量导入供应商联络人资料。', { requires: 'supplier:manage' }),
      risk('supplier:reset_password', '重置账号密码', '查看供应商目录、账号列表并重置可管理账号的密码。'),
      risk('supplier:account_export', '导出账号', '查看供应商目录，按筛选范围跨供应商导出登录账号资料，不含密码。'),
      risk('supplier:contact_export', '导出联络人', '查看供应商目录，按筛选范围跨供应商导出联络人资料。'),
      risk('supplier:delete', '删除供应商', '有项目、料号或账号引用时不能删除。删除供应商会同时移除其联络人。', { requires: 'supplier:manage' }),
      risk('supplier:account_delete', '删除账号', '删除没有关联历史记录的供应商登录账号。', { requires: 'supplier:account' }),
    ] },
  ] },
  { name: '工令协作', pages: [
    { id: 'outsource', name: '外发工令', items: [
      see('outsource:view', '查看工令', '查看厂商范围内的工令列表。未限制厂商时可跨厂商查询。履历、档案、规范书和联络表各自授权。'),
      see('outsource:history', '查看工令履历', '查看可见工令的栏位变更、操作人及历史值。', ITEMS),
      risk('outsource:spec_download', '下载功能规范书', '下载可见工令的功能规范书和附件，与预览分开授权。', ITEMS),
      see('outsource:spec_view', '预览功能规范书', '查看工令的 IPMS 功能规范书和附件，支持的格式可在线预览。', ITEMS),
      act('outsource:fill', '填写栏位', '填写允许内部填写的栏位。指定填写人的栏位还需符合角色或人员名单。', ITEMS),
      act('outsource:import', '导入工令', '导入新增工令。已有分工的类型限负责人和系统管理员。更新已有记录需另行授权。', ITEMS),
      risk('outsource:import_update', '导入时更新已有工令', '批量更新已有记录，仍受类型分工、栏位和日期授权限制。', { requires: 'outsource:import' }),
      act('outsource:date_import', '导入 BOM 与发图', '按导入分工从 Excel 更新 BOM 与发图日期，与普通工令导入分开授权。', ITEMS),
      risk('outsource:export', '导出工令', '按厂商范围和当前筛选条件导出工令，不含联络表导出。', ITEMS),
      see('outsource:sync_view', '查看 IPMS 同步明细', '只读查看外发工令同步进度、结果与失败原因。限定厂商时隐藏全局明细。同步操作和连接设置分别授权。'),
      act('outsource:sync', '同步 IPMS', '在工令列表同步所选工令。同步全部未完成工令须另授「全量同步 IPMS」。重试失败工令还需全量同步和明细查看权。'),
      risk('outsource:sync_all', '全量同步 IPMS', '从工令列表或 IPMS 连接设置发起全部未完成工令同步，不受列表筛选限制。', { requires: 'outsource:sync' }),
      act('outsource:file_view', '预览工令档案', '查看和预览工令绑定的已放行档案。下载、功能规范书与传递单列表另行授权。', ITEMS),
      risk('outsource:file_download', '下载工令档案', '下载可预览的工令绑定档案。', { requires: 'outsource:file_view' }),
      risk('outsource:send', '发送邮件', '从工令列表发给厂商，遵循发送分工。发出后无法撤回。查看发送记录和重发需另行授权。', ITEMS),
      risk('outsource:skip_notice', '标记无需通知', '按发送分工将选中工令标为无需通知，厂商不会收到本次邮件。', { requires: 'outsource:send' }),
      risk('outsource:revert_to_sent', '回退到上次发送', '把已发送过的工令（含各栏位、自定义栏位与功能规范书）还原到上次发送时的内容，发送状态回到已发送，不通知厂商。', ITEMS),
      risk('outsource:delete', '删除工令', '可能包含已发送或已出机的工令。已有往来文件的工令不能删除。删除后无法恢复，不会自动通知厂商。', ITEMS),
    ] },
    { id: 'transfer', name: '文件传递单', scope: 'oem_transfer', items: [
      see('oem:transfer_view', '查看传递单', '按方向、审批、收件与数据范围查看传递单。草稿仅本人可见。'),
      risk('oem:transfer_create', '发给厂商', '进入传递单列表，创建并发送本人草稿。删除草稿、撤回及编辑另行授权。'),
      act('oem:transfer_update', '编辑传递单', '仅可编辑本人草稿。'),
      act('oem:file_preview', '预览附件', '预览可见传递单的附件。发送人、经手审批人、厂商及工令档案另按业务规则判断。'),
      risk('oem:file_download', '下载附件', '下载可见传递单的附件。发送人、经手审批人、厂商及工令档案另按业务规则判断。'),
      risk('oem:transfer_delete', '删除本人草稿', '只可删除本人未发送的草稿。'),
      risk('oem:transfer_withdraw', '撤回本人传递单', '本人发出且尚无人审批通过时可撤回，撤回会清理附件。', { requires: 'oem:transfer_create' }),
      risk('oem:receive', '接收厂商传递单', '符合条件的内部账号可进入各厂商的可选收件人名单。系统管理员和被移除者除外。', { requires: 'oem:transfer_view', additionallyRequires: 'oem:file_download' }),
    ] },
    { id: 'approval', name: '审批', items: [
      act('oem:flow_approve', '处理审批', '通过或驳回指派给自己的任务。经手审批人可按业务流程读取相应资料。'),
      act('oem:flow_template_manage', '审批模板', '调整审批流程模板，影响后续发送时的审批路线。'),
      risk('oem:retention_template_manage', '删除策略', '调整保留期会重算存量附件的到期时间，缩短保留期可能触发清理。'),
      act('oem:file_policy_manage', '文件策略', '维护允许的格式、文件大小、容量和下载限制。'),
      act('oem:notify_manage', 'ODM/OEMA 邮件规则', '在审批页的邮件提醒中设置工令协作邮件。能进入系统参数时，也可从邮件提醒规则设置。'),
      risk('oem:approval_recover', '审批异常处置', '可终止符合条件的异常审批流程。'),
    ] },
    { id: 'contact-sheet', name: '对接联络表', note: '有厂商目录入口时从「厂商与账号」打开。', items: [
      see('outsource:contact_view', '查看联络表', '查看厂商范围内的对接联络表，独立于查看工令。'),
      act('outsource:contact_manage', '维护联络表', '导入或编辑本部门资料。整表操作仅限系统管理员。', { requires: 'outsource:contact_view' }),
      risk('outsource:contact_export', '导出联络表', '按厂商导出可见的对接联络表为 Excel。', { requires: 'outsource:contact_view' }),
    ] },
    { id: 'vendor', name: '厂商与账号', items: [
      see('oem:directory_view', '查看厂商与账号', '厂商与共享账号只读，不含厂商联络人或对接联络表。'),
      act('oem:company_manage', '维护厂商', '新增、编辑、启停厂商，调整转电控开关。'),
      act('oem:contact_manage', '维护联络人', '新增、修改、启停和删除厂商联络人。设置外协收件或更改已指定的收件地址另需业务设定和维护邮件收件人权限。'),
      act('oem:account_manage', '维护账号', '维护厂商登录账号。启停、重置密码与批量导入导出另行授权。'),
      risk('oem:account_reset', '重置厂商账号密码', '为厂商登录账号重置密码。', { requires: 'oem:account_manage' }),
      risk('oem:account_status', '启停厂商账号', '启用或停用厂商登录账号。', { requires: 'oem:account_manage' }),
      risk('oem:company_import', '导入厂商', '批量导入厂商目录。', { requires: 'oem:company_manage' }),
      risk('oem:company_export', '导出厂商', '按筛选条件导出厂商目录。', { requires: 'oem:company_manage' }),
      risk('oem:account_import', '导入厂商账号', '批量导入厂商登录账号。', { requires: 'oem:account_manage' }),
      risk('oem:account_export', '导出厂商账号', '按筛选条件跨厂商导出账号资料。', { requires: 'oem:account_manage' }),
      risk('oem:contact_import', '导入厂商联络人', '批量导入厂商联络人。', { requires: 'oem:contact_manage' }),
      risk('oem:contact_export', '导出厂商联络人', '按筛选条件跨厂商导出联络人资料。', { requires: 'oem:contact_manage' }),
      risk('oem:recipient_manage', '维护厂商可选收件人', '从各厂商共用的可选内部收件人名单移除或恢复符合条件的人员。', { requires: 'oem:company_manage' }),
      risk('oem:company_delete', '删除厂商', '有业务记录的厂商不能删除。', { requires: 'oem:company_manage' }),
      risk('oem:account_delete', '删除账号', '仅可删除符合历史记录和启用账号保留要求的厂商登录账号。', { requires: 'oem:account_manage' }),
    ] },
    { id: 'outsource-settings', name: '外发工令设定', items: [
      act('outsource:settings', '业务设定', '维护外发类型和客户简称。邮件收件人与抄送设置另行授权。'),
      act('outsource:field_settings', '栏位设定', '维护栏位和显示顺序。填写人、厂商可见范围和变更通知需另行授权。'),
      risk('outsource:field_access', '栏位权限与通知', '调整填写人、厂商可见性和变更通知。关闭通知可能将部分待通知工令改为已发送。', { requires: 'outsource:field_settings' }),
      risk('outsource:recipient_settings', '维护邮件收件人', '维护默认抄送。另有维护联络人权限时，可在厂商联络人中指定外协收件，影响后续外发和电控交接邮件。', { requires: 'outsource:settings' }),
    ] },
    { id: 'ipms', name: 'IPMS 资料', note: '连接设置从「外发工令设定」进入，查看资料和同步工令各自授权。', items: [
      see('outsource:ipms_view', '查看 IPMS 资料', '查看 IPMS 工令资料与抓取进度。'),
      risk('outsource:ipms_settings', 'IPMS 连接设置', '在外发工令设定中修改连接、凭据与同步计划，发起和确认抓取。'),
    ] },
    { id: 'announcement', name: '公告', scope: 'announcement', note: '阅读与管理分别授权。管理范围决定可管理的公告，阅读按接收对象判断。', items: [
      see('announcement:view', '阅读公告', '阅读发给全员或所在部门的已发布公告及其附件。'),
      risk('announcement:publish', '发布公告', '管理本人草稿，向内部员工发布公告。对厂商发布需另行授权。'),
      risk('announcement:external', '对厂商发布公告', '可向指定厂商或全部厂商发布公告及附件。', { requires: 'announcement:publish' }),
      act('announcement:withdraw', '下架公告', '仅可下架本人发布的公告。'),
      risk('announcement:delete', '删除公告', '永久删除已下架公告和阅读明细。仅发布人或授权范围内的系统管理员可操作。'),
      act('announcement:pin', '置顶与排序', '管理范围内已发布公告的置顶、普通排序和置顶排序。'),
      act('announcement:reads', '阅读明细', '查看管理范围内非草稿公告的阅读人员及时间。'),
    ] },
    { id: 'records', name: '记录', items: [
      see('oem:audit_view', '查看审计记录', '查看工令协作审计和组织主管变更记录，规范书阅读和下载日志分别授权。'),
      see('outsource:spec_read_log', '查看规范书阅读日志', '查看功能规范书和附件的阅读记录，不授予文件下载权限。'),
      see('outsource:spec_download_log', '查看规范书下载日志', '查看功能规范书和附件的下载记录，不授予文件下载权限。'),
      see('outsource:mail_view', '查看发送记录', '查看厂商范围内的工令发送记录和收件人，附件下载另行授权。'),
      risk('outsource:mail_attachment', '下载邮件附件', '下载可见工令邮件的留存附件。', { requires: 'outsource:mail_view' }),
      risk('outsource:mail_retry', '重新发送', '按原收件人和内容重新发送失败邮件，受发送分工限制，与新邮件发送权独立。', { requires: 'outsource:mail_view' }),
    ] },
  ] },
  { name: '系统管理', pages: [
    { id: 'user', name: '用户管理', items: [
      see('user:view', '查看用户', '查看内部账号列表。权限来源、范围和分工等授权详情另行授权。'),
      see('user:access_view', '查看授权详情', '配合查看或维护账号读取授权详情。已可分配权限者无需重复授予。'),
      act('user:create', '新增账号', '进入内部账号列表，创建账号并在委派范围内选择初始角色。后续换角色需分配权限。'),
      act('user:manage', '维护账号', '查看内部账号，编辑姓名、邮箱、所属组织及登录网络。组织调整可能改变可见数据。'),
      act('user:import', '导入账号', '从 Excel 批量建立内部账号。', { requires: 'user:create' }),
      act('outsource:type_owner_manage', '外发分工', '按类型分别指定导入与发送人员。未设置负责人时，所有持有对应动作权限的人员均可操作该类型。', USER),
      risk('outsource:vendor_scope', '分配工令厂商范围', '设置用户可访问的外发厂商，未限制时覆盖全部厂商。', { requires: 'user:grant' }),
      risk('user:status', '启停账号', '进入账号列表并启停内部账号。停用会撤销该账号的刷新会话。'),
      risk('user:reset_password', '重置密码', '进入账号列表，重置委派范围内内部账号的登录密码。'),
      risk('user:export', '导出用户', '进入内部账号列表并按筛选导出用户资料。'),
      risk('user:grant', '分配权限', '在委派范围内调整角色、个人权限和数据范围。更换角色会保留个人额外授予、扣减和范围设置。', USER),
      risk('user:delete', '删除账号', '仍任主管或有业务记录的账号不能删除。', USER),
    ] },
    { id: 'dept', name: '组织架构', items: [
      see('dept:view', '查看组织', '查看组织管理页面。业务表单的组织选择器另按业务需要提供。'),
      act('dept:manage', '维护组织', '新增、编辑或启停组织。层级和状态变化可能影响主管覆盖范围。'),
      risk('dept:leader_manage', '设定主管', '主管调整影响后续审批及项目、传递单的默认组织范围。主管删除项目也需明确授权。'),
      risk('dept:delete', '删除组织', '有下级组织时不能删除。', { requires: 'dept:manage' }),
    ] },
    { id: 'role', name: '角色与权限', items: [
      see('role:view', '查看角色', '查看角色权限和默认范围。绑定账号的实际权限还取决于个人调整及业务条件。'),
      act('role:manage', '维护角色', '新增、编辑、启停角色。分配角色权限还须单独授权。'),
      risk('role:grant', '分配角色权限', '调整绑定用户的角色权限和范围。即使撤销角色授权，个人额外授予仍可能生效。', ROLE),
      risk('role:delete', '删除角色', '有绑定用户时不能删除。', ROLE),
    ] },
    { id: 'log', name: '操作日志', items: [
      see('log:view', '查看日志', '查看系统与仿真协作操作日志。工令协作审计另行授权。'),
    ] },
    { id: 'system', name: '系统参数', items: [
      act('config:manage', '系统参数', '设置上传限制、登录网络等。Robot 邮件规则还需「邮件服务器」。'),
      act('mail:manage', '邮件服务器', '管理 SMTP、测试和发送记录。Robot 邮件规则还需「系统参数」，工令邮件状态与日志还需 ODM/OEMA 邮件规则权限。'),
      risk('mail:retry', '全局重试通知邮件', '提前重试共享队列中等待重试的通知邮件，影响多个业务。外发工令邮件重发另行授权。', { requires: 'mail:manage' }),
      see('storage:view', '查看存储位置', '查看文件存储位置和迁移状态。'),
      risk('storage:manage', '迁移存储位置', '发起、取消或重试文件存储迁移。', { requires: 'storage:view' }),
      see('backup:view', '查看数据库备份', '查看数据库备份计划、保存位置和运行状态。'),
      risk('backup:manage', '配置数据库备份', '调整数据库备份计划和保存位置。立即执行另行授权。', { requires: 'backup:view' }),
      risk('backup:run', '立即执行备份', '立即发起一次数据库备份。', { requires: 'backup:view' }),
    ] },
    { id: 'dict', name: '数据字典', items: [
      see('dict:view', '查看字典', '查看字典管理页和料号选项。项目表单另按业务权限读取所需选项。'),
      act('dict:create', '新增字典项', '进入字典页并新增项目与机型等字典项，不含编辑现有项。'),
      act('dict:manage', '维护字典', '查看、编辑和启停字典项。新增和删除分别授权。'),
      risk('dict:delete', '删除字典项', '已被项目引用的只能停用。', { requires: 'dict:manage' }),
    ] },
  ] },
]

export const PERMISSION_PAGES = PERMISSION_AREAS.flatMap((area) => area.pages)

const byCode = new Map(PERMISSION_PAGES.flatMap((page) => page.items.map((item) => [item.code, { page, item }] as const)))

export const permissionItem = (code: string) => byCode.get(code)?.item

// 即使只是补选查看，也可能开放一个业务区或一批数据。所有前提均需显式选择。
export const canAutoGrant = (_code: string) => false

/** 完整的固定前提链供角色撤销、个人预览和缺项提示共用。 */
export function requiredPermissions(code: string): string[] {
  const required = new Set<string>()
  const visit = (current: string) => {
    const item = permissionItem(current)
    for (const next of [item?.requires, item?.additionallyRequires]) {
      if (next && !required.has(next)) {
        required.add(next)
        visit(next)
      }
    }
  }
  visit(code)
  return [...required]
}

/** 任一入口满足即可，不自动授予其中任何一个。 */
export function conditionalRequirement(code: string, selected: ReadonlySet<string>) {
  if (code === 'outsource:sync' && !selected.has('outsource:view') && !selected.has('outsource:ipms_settings')) {
    return '同步 IPMS 还需要「查看工令」或「IPMS 连接设置」'
  }
  if (code === 'user:access_view' && !selected.has('user:view') && !selected.has('user:manage')) {
    return '查看授权详情还需要「查看用户」或「维护账号」'
  }
  if (['oem:transfer_update', 'oem:transfer_delete', 'oem:file_preview', 'oem:file_download'].includes(code)
    && !selected.has('oem:transfer_view') && !selected.has('oem:transfer_create')) {
    return '从传递单列表使用「' + permissionItem(code)?.label + '」还需要「查看传递单」或「发给厂商」'
  }
}

/** 「页面 · 操作」，用于变更摘要。 */
export const permissionTitle = (code: string, fallback = code) => {
  const found = byCode.get(code)
  return found ? `${found.page.name} · ${found.item.label}` : fallback
}

/** 按完整选择判断，避免个人预览把缺前提的组合标为可用。 */
export function missingCondition(code: string, selected: ReadonlySet<string>): string | undefined {
  const required = requiredPermissions(code)
  const missing = required.filter((value) => !selected.has(value))
  if (missing.length) return '还需要「' + missing.map((value) => permissionTitle(value)).join('」「') + '」'
  for (const item of [code, ...required]) {
    const reason = conditionalRequirement(item, selected)
    if (reason) return reason
  }
}

/** 已选权限里缺少的固定前提，返回去重后的权限码。 */
export function missingRequirements(selected: ReadonlySet<string>) {
  const missing = new Set<string>()
  for (const code of selected) {
    for (const requires of requiredPermissions(code)) {
      if (!selected.has(requires)) missing.add(requires)
    }
  }
  return [...missing]
}
