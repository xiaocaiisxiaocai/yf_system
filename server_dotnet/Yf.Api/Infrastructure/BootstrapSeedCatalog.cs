using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;
using Yf.Api.Modules.Oem.Data;

namespace Yf.Api.Infrastructure;

internal static class BootstrapSeedCatalog
{
    internal const ulong AdministratorRoleId = 1;
    internal static readonly string[] IdentityRevisionTriggers =
    [
        "trg_identity_users_insert", "trg_identity_users_update", "trg_identity_users_delete",
        "trg_identity_suppliers_insert", "trg_identity_suppliers_update", "trg_identity_suppliers_delete",
        "trg_identity_refresh_tokens_insert", "trg_identity_refresh_tokens_update", "trg_identity_refresh_tokens_delete",
    ];

    private static readonly (ulong Id, string Code, string Name, string Type, ulong? ParentId, int SortNo)[] Permissions =
    [
        (1, "dashboard", "工作台", "MENU", null, 0),
        (2, "project:view", "查看项目", "ACTION", null, 1),
        (3, "supplier:list", "供应商管理", "MENU", null, 2),
        (4, "org:user", "用户管理", "MENU", null, 3),
        (5, "dept:view", "查看组织架构", "ACTION", null, 4),
        (6, "rbac:role", "角色权限", "MENU", null, 5),
        (7, "log:audit", "操作日志", "MENU", null, 6),
        (8, "system:config", "系统参数", "MENU", null, 7),
        (9, "project:create", "创建项目", "ACTION", 2, 0),
        (10, "project:update", "编辑项目", "ACTION", 2, 1),
        (11, "project:delete", "删除项目", "ACTION", 2, 2),
        (12, "project:status", "项目状态变更", "ACTION", 2, 3),
        (18, "file:upload", "上传文件", "ACTION", 2, 9),
        (19, "file:download", "下载文件", "ACTION", 2, 10),
        (20, "file:preview", "预览文件", "ACTION", 2, 11),
        (21, "file:delete", "删除文件", "ACTION", 2, 12),
        (22, "message:create", "发表留言", "ACTION", 2, 13),
        (23, "message:delete_any", "删除留言", "ACTION", 2, 14),
        (24, "supplier:manage", "供应商管理", "ACTION", 3, 15),
        (25, "supplier:delete", "删除供应商", "ACTION", 3, 16),
        (26, "supplier:account", "供应商账号管理", "ACTION", 3, 17),
        (27, "supplier:account_delete", "删除供应商账号", "ACTION", 3, 18),
        (28, "user:manage", "编辑用户", "ACTION", 4, 19),
        (29, "user:delete", "删除用户", "ACTION", 4, 20),
        (30, "dept:manage", "组织架构管理", "ACTION", 5, 21),
        (31, "dept:delete", "删除组织节点", "ACTION", 5, 22),
        (32, "role:manage", "维护角色", "ACTION", 6, 23),
        (33, "role:delete", "删除角色", "ACTION", 6, 24),
        (34, "log:view", "日志查看", "ACTION", 7, 25),
        (36, "config:manage", "系统参数管理", "ACTION", 8, 27),
        (48, "system:dict", "数据字典", "MENU", null, 8),
        (49, "dict:manage", "编辑数据字典", "ACTION", 48, 28),
        (50, "project:transfer", "变更项目负责人", "ACTION", 2, 43),
        // 100..113 belonged to the historical OEM migration and may have been
        // reused after DropOemPlatform. Fresh databases use a new reserved range;
        // upgrades insert by code and let MySQL allocate IDs.
        (200, "oem", "ODM/OEMA 文件传递", "MENU", null, 9),
        (201, "oem:transfer_create", "创建公司出站传递", "ACTION", 200, 50),
        (202, "oem:transfer_view", "查看 ODM/OEMA 传递单", "ACTION", 200, 51),
        (203, "oem:file_download", "下载 ODM/OEMA 文件", "ACTION", 200, 52),
        (204, "oem:flow_approve", "处理 ODM/OEMA 审批", "ACTION", 200, 53),
        (205, "oem:approval_recover", "ODM/OEMA 审批异常处置", "ACTION", 200, 54),
        (206, "oem:company_manage", "ODM/OEMA 厂商管理", "ACTION", 200, 55),
        (207, "oem:account_manage", "ODM/OEMA 账号管理", "ACTION", 200, 56),
        (208, "oem:flow_template_manage", "ODM/OEMA 审批模板管理", "ACTION", 200, 57),
        (209, "oem:retention_template_manage", "ODM/OEMA 删除策略管理", "ACTION", 200, 58),
        (210, "oem:file_policy_manage", "ODM/OEMA 文件策略管理", "ACTION", 200, 59),
        (211, "oem:notify_manage", "ODM/OEMA 邮件提醒管理", "ACTION", 200, 60),
        (212, "oem:audit_view", "ODM/OEMA 审计查看", "ACTION", 200, 61),
        (213, "dept:leader_manage", "维护组织主管", "ACTION", 5, 62),
        (214, "oem:company_delete", "删除 ODM/OEMA 厂商", "ACTION", 200, 63),
        (215, "oem:account_delete", "删除 ODM/OEMA 账号", "ACTION", 200, 64),
        (216, "storage:manage", "存储位置管理", "ACTION", 8, 65),
        (217, "outsource", "外协清单", "MENU", null, 10),
        // 218 outsource:view, 219 outsource:import and 231 outsource:field_settings were retired by SimplifyOutsourcePermissions.
        (220, "outsource:fill", "填写外发工令栏位", "ACTION", 217, 68),
        (221, "outsource:settings", "外协清单设定", "ACTION", 217, 69),
        (224, "user:view", "查看用户", "ACTION", 4, 71),
        (225, "supplier:view", "查看供应商", "ACTION", 3, 72),
        (226, "role:view", "查看角色", "ACTION", 6, 73),
        (227, "oem:transfer_update", "编辑 ODM/OEMA 传递单", "ACTION", 200, 74),
        (228, "oem:transfer_delete", "删除 ODM/OEMA 传递单", "ACTION", 200, 75),
        (229, "oem:directory_view", "查看 ODM/OEMA 厂商与账号", "ACTION", 200, 76),
        (230, "dict:delete", "删除数据字典项", "ACTION", 48, 77),
        (232, "outsource:send", "发送外协清单邮件", "ACTION", 217, 79),
        (233, "outsource:date_import", "导入BOM时间与发图", "ACTION", 217, 80),
        (234, "outsource:file_view", "外协档案", "ACTION", 217, 81),
        (235, "announcement", "公告管理", "MENU", null, 11),
        (236, "announcement:publish", "发布公告", "ACTION", 235, 82),
        (237, "announcement:withdraw", "公告下架", "ACTION", 235, 83),
        (238, "announcement:pin", "公告置顶管理", "ACTION", 235, 84),
        (239, "announcement:reads", "查看公告阅读明细", "ACTION", 235, 85),
        (240, "outsource:contact_manage", "管理对接联络表", "ACTION", 217, 86),
        (242, "outsource:view", "查看外发工令", "ACTION", 217, 82),
        (243, "outsource:export", "导出外发工令", "ACTION", 217, 83),
        (244, "outsource:import", "导入外发工令", "ACTION", 217, 84),
        (245, "outsource:delete", "删除外发工令", "ACTION", 217, 85),
        (246, "backup:manage", "数据库备份管理", "ACTION", 8, 87),
        (247, "outsource:type_owner_manage", "管理外发类型负责人", "ACTION", 217, 88),
        (248, "user:grant", "分配角色、个人权限与数据范围", "ACTION", 4, 89),
        (249, "user:import", "导入账号", "ACTION", 4, 90),
        (250, "mail:manage", "邮件服务器与发送管理", "ACTION", 8, 91),
        (251, "oem:contact_manage", "ODM/OEMA 联络人管理", "ACTION", 200, 92),
        // 252 outsource:complete was retired by RetireOutsourceCompletePermission: IPMS 出机状态 closes work orders now.
        (253, "outsource:sync", "同步所选 IPMS 工令", "ACTION", 217, 94),
        (254, "outsource:field_settings", "外发工令栏位设定", "ACTION", 217, 95),
        (255, "outsource:ipms_settings", "IPMS 连接设置", "ACTION", 217, 96),
        (256, "outsource:ipms_view", "查看 IPMS 资料", "ACTION", 217, 97),
        (257, "user:create", "新增用户", "ACTION", 4, 98),
        (258, "user:status", "启停用户", "ACTION", 4, 99),
        (259, "user:reset_password", "重置用户密码", "ACTION", 4, 100),
        (260, "user:export", "导出用户", "ACTION", 4, 101),
        (261, "role:grant", "分配角色权限", "ACTION", 6, 102),
        (262, "supplier:reset_password", "重置供应商账号密码", "ACTION", 3, 103),
        (263, "supplier:account_export", "导出供应商账号", "ACTION", 3, 104),
        (264, "supplier:contact_export", "导出供应商联络人", "ACTION", 3, 105),
        (265, "dict:view", "查看数据字典", "ACTION", 48, 106),
        (266, "dict:create", "新增数据字典项", "ACTION", 48, 107),
        (267, "outsource:mail_view", "查看外发邮件记录", "ACTION", 217, 108),
        (268, "outsource:mail_retry", "重试发送外发邮件", "ACTION", 217, 109),
        (269, "announcement:delete", "删除已下架公告", "ACTION", 235, 110),
        (270, "oem:file_preview", "预览 ODM/OEMA 文件", "ACTION", 200, 111),
        (271, "project:review", "确认、退回资料与重开项目", "ACTION", 2, 112),
        (272, "project:copy", "复制项目及文件", "ACTION", 2, 113),
        (273, "supplier:account_import", "导入供应商账号", "ACTION", 3, 114),
        (274, "supplier:contact_import", "导入供应商联络人", "ACTION", 3, 115),
        (275, "outsource:history", "查看工令变更履历", "ACTION", 217, 116),
        (276, "outsource:spec_view", "预览工令功能规范书", "ACTION", 217, 117),
        (277, "outsource:file_download", "下载工令档案", "ACTION", 217, 118),
        (278, "outsource:sync_all", "同步全部未完成工令", "ACTION", 217, 119),
        (279, "outsource:skip_notice", "标记工令无需通知", "ACTION", 217, 120),
        (280, "outsource:import_update", "导入更新已有工令", "ACTION", 217, 121),
        (281, "outsource:field_access", "设置工令栏位权限与通知", "ACTION", 217, 122),
        (282, "outsource:contact_view", "查看对接联络表", "ACTION", 217, 123),
        (283, "outsource:contact_export", "导出对接联络表", "ACTION", 217, 124),
        (284, "outsource:mail_attachment", "下载工令邮件附件", "ACTION", 217, 125),
        (285, "outsource:vendor_scope", "分配工令厂商范围", "ACTION", 217, 126),
        (286, "outsource:recipient_settings", "维护工令邮件收件人", "ACTION", 217, 127),
        (287, "oem:account_reset", "重置厂商账号密码", "ACTION", 200, 128),
        (288, "oem:account_status", "启停厂商账号", "ACTION", 200, 129),
        (289, "oem:account_import", "导入厂商账号", "ACTION", 200, 130),
        (290, "oem:company_import", "导入厂商", "ACTION", 200, 131),
        (291, "oem:contact_import", "导入厂商联络人", "ACTION", 200, 132),
        (292, "oem:account_export", "导出厂商账号", "ACTION", 200, 133),
        (293, "oem:company_export", "导出厂商", "ACTION", 200, 134),
        (294, "oem:contact_export", "导出厂商联络人", "ACTION", 200, 135),
        (295, "oem:recipient_manage", "维护厂商可选内部收件人", "ACTION", 200, 136),
        (296, "oem:receive", "接收厂商传递单", "ACTION", 200, 137),
        (297, "oem:transfer_withdraw", "撤回本人传递单", "ACTION", 200, 138),
        (298, "storage:view", "查看存储位置", "ACTION", 8, 139),
        (299, "backup:view", "查看数据库备份", "ACTION", 8, 140),
        (300, "backup:run", "立即执行数据库备份", "ACTION", 8, 141),
        (301, "mail:retry", "全局重试通知邮件", "ACTION", 8, 142),
        (302, "user:access_view", "查看用户授权详情", "ACTION", 4, 143),
        (303, "announcement:view", "阅读公告", "ACTION", 235, 144),
        (305, "outsource:sync_view", "查看 IPMS 同步明细", "ACTION", 217, 146),
        (304, "announcement:external", "对厂商发布公告", "ACTION", 235, 145),
        (306, "outsource:spec_download", "下载功能规范书", "ACTION", 217, 147),
        (307, "outsource:spec_read_log", "查看规范书阅读日志", "ACTION", 217, 148),
        (308, "outsource:spec_download_log", "查看规范书下载日志", "ACTION", 217, 149),
        (309, "outsource:revert_to_sent", "回退工令到上次发送", "ACTION", 217, 150),
    ];

    private static readonly (string Key, string Value, string Description)[] Configs =
    [
        ("notify.enabled", "true", "邮件通知总开关"),
        ("notify.internal.enabled", "true", "是否向公司内部员工发送邮件提醒"),
        ("notify.supplier.enabled", "true", "是否向外部企业（供应商）发送邮件提醒"),
        ("notify.event.message_created", "true", "新留言邮件提醒"),
        ("notify.event.file_uploaded", "true", "新文件邮件提醒"),
        ("security.management_lock", "1", "权限与高风险操作事务锁"),
        ("upload.allowed_exts", "step,stp,iges,igs,stl,obj,fbx,dwg,dxf,pdf,doc,docx,xls,xlsx,xlsm,xlsb,ppt,pptx,png,jpg,jpeg,gif,webp,bmp,zip,rar,7z,mp4,webm,ogv,3dxml,3mf,ai,amf,eprt,glb,gltf,hcg,hsf,ifc,prt,prtdot,ply,psd,sat,sldftp,sldlfp,sldprt,tif,vda,wrl,x_b,x_t,xaml", "允许上传的扩展名白名单"),
        ("upload.chunk_size", "10485760", "分片大小（字节，默认 10MB）"),
        ("upload.max_file_size", "2147483648", "单文件大小上限（字节，默认 2GB）"),
        ("oem.upload.allowed_exts.internal_to_oem", "3dxml,3mf,7z,ai,amf,doc,docx,dwg,dxf,eprt,glb,gltf,hcg,hsf,ifc,iges,igs,jpeg,jpg,obj,pdf,ply,png,ppt,pptx,prt,prtdot,psd,rar,sat,sldftp,sldlfp,sldprt,step,stl,stp,tif,vda,wrl,x_b,x_t,xaml,xls,xlsx,zip", "ODM/OEMA 公司出站允许的扩展名"),
        ("oem.upload.allowed_exts.oem_to_internal", "3dxml,3mf,7z,ai,amf,doc,docx,dwg,dxf,eprt,glb,gltf,hcg,hsf,ifc,iges,igs,jpeg,jpg,obj,pdf,ply,png,ppt,pptx,prt,prtdot,psd,rar,sat,sldftp,sldlfp,sldprt,step,stl,stp,tif,vda,wrl,x_b,x_t,xaml,xls,xlsx,zip", "ODM/OEMA 入站允许的扩展名"),
        ("oem.upload.max_file_size", "2147483648", "ODM/OEMA 单文件大小上限（字节）"),
        ("oem.upload.max_transfer_size", "10737418240", "ODM/OEMA 单传递单总大小上限（字节）"),
        ("oem.upload.chunk_size", "16777216", "ODM/OEMA 分片大小（字节）"),
        ("oem.upload.max_concurrent_per_company", "4", "每个 ODM/OEMA 厂商同时进行的上传数"),
        ("oem.upload.max_storage_per_company", "107374182400", "每个 ODM/OEMA 厂商在线占用上限（字节）"),
        ("oem.upload.session_ttl_hours", "24", "ODM/OEMA 上传会话有效期（小时）"),
        ("oem.validation.max_retries", "5", "文件校验错误最大重试次数"),
        ("oem.validation.blocked_retention_hours", "72", "校验未通过文件暂存保留时间（小时）"),
        ("oem.transfer.draft_ttl_hours", "720", "未发送草稿保留期限（小时）"),
        ("oem.download.max_ranges_per_session", "256", "单个下载会话合并后区间数上限"),
        ("oem.download.max_parallel_per_session", "8", "单个下载会话并行请求上限"),
        ("oem.download.max_requests_per_minute", "600", "每账号每分钟下载请求上限"),
        ("oem.download.session_ttl_minutes", "1440", "下载会话绝对寿命（分钟）"),
        ("oem.download.idle_timeout_seconds", "300", "下载无进展取消期限（秒）"),
        ("oem.download.max_duration_minutes", "720", "单个下载请求最长时长（分钟）"),
        ("oem.download.purge_drain_minutes", "30", "到期后活动下载排空期限（分钟）"),
        ("oem.notify.enabled", "true", "ODM/OEMA 邮件提醒总开关"),
        ("oem.notify.event.approval_pending", "true", "ODM/OEMA 待审批邮件"),
        ("oem.notify.event.transfer_released", "true", "ODM/OEMA 发布通知接收人邮件"),
        ("oem.notify.event.sender_result", "true", "ODM/OEMA 发送结果通知发送人邮件"),
        ("oem.notify.event.receipt", "false", "ODM/OEMA 接收与删除进度通知发送人邮件"),
        ("oem.storage.reconcile_required", "", "ODM/OEMA 存储恢复核对标记（系统维护）"),
    ];

    internal static async Task SeedEmptyAsync(YfDbContext db, string passwordHash, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted, ct);
        db.Roles.Add(new Role
        {
            Id = AdministratorRoleId,
            Name = BuiltInRoleNames.SystemAdministrator,
            IsBuiltIn = true,
            Status = AccountStatuses.Active,
        });
        db.Permissions.AddRange(Permissions.Select(row => new Permission
        {
            Id = row.Id,
            Code = row.Code,
            Name = row.Name,
            Type = row.Type,
            ParentId = row.ParentId,
            SortNo = row.SortNo,
        }));
        db.SystemConfigs.AddRange(Configs.Select(row => new SystemConfig
        {
            CfgKey = row.Key,
            CfgValue = row.Value,
            Description = row.Description,
        }));
        db.ProjectDictionaries.AddRange(
            new ProjectDictionary { Type = "PRIORITY", Name = "高", SortNo = 10, Status = AccountStatuses.Active },
            new ProjectDictionary { Type = "PRIORITY", Name = "普通", SortNo = 20, Status = AccountStatuses.Active },
            new ProjectDictionary { Type = "PRIORITY", Name = "低", SortNo = 30, Status = AccountStatuses.Active });
        var now = DateTime.UtcNow;
        db.OemFlowTemplates.Add(new OemFlowTemplate
        {
            Id = 1,
            Name = "默认审批模板",
            IsDefault = true,
            Status = AccountStatuses.Active,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.OemFlowTemplateNodes.Add(new OemFlowTemplateNode
        {
            TemplateId = 1,
            SortNo = 1,
            Name = "上级主管审批",
            ApproverSource = "DIRECT_LEADER",
            ApprovalMode = "SINGLE",
            SelfPolicy = "SKIP",
            Enabled = true,
        });
        db.OemRetentionTemplates.Add(new OemRetentionTemplate
        {
            Id = 1,
            Name = "不自动删除",
            Mode = "KEEP",
            Status = AccountStatuses.Active,
            CreatedAt = now,
            UpdatedAt = now,
        });
        var administrator = new User
        {
            EmployeeNo = "admin",
            PasswordHash = passwordHash,
            RealName = "系统管理员",
            Email = string.Empty,
            UserType = UserTypes.Internal,
            Status = AccountStatuses.Active,
            MustChangePassword = true,
            FailedLoginAttempts = 0,
        };
        db.Users.Add(administrator);
        await db.SaveChangesAsync(ct);

        // Module headings (type MENU) group the catalog and are never granted.
        var allPermissionIds = await db.Permissions.Where(permission => permission.Type != "MENU")
            .Select(permission => permission.Id).ToArrayAsync(ct);
        db.RolePermissions.AddRange(allPermissionIds.Select(permissionId => new RolePermission
        {
            RoleId = AdministratorRoleId,
            PermissionId = permissionId,
        }));
        // The built-in administrator always sees every record; other roles start at SELF and are widened by the
        // administrator through the user/role data-range settings.
        db.RoleDataScopes.AddRange(DataScopeDomains.All.Select(domain => new RoleDataScope
        {
            RoleId = AdministratorRoleId,
            Domain = domain,
            Scope = DataScopeValues.All,
        }));
        db.UserRoles.Add(new UserRole { UserId = administrator.Id, RoleId = AdministratorRoleId });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    internal static async Task ValidateRuntimeSeedAsync(YfDbContext db, CancellationToken ct)
    {
        if (await db.SystemConfigs.CountAsync(config => config.CfgKey == "security.management_lock", ct) != 1)
            throw new InvalidOperationException("Database permission gate missing.");
        var revision = await db.SystemConfigs.Where(config => config.CfgKey == "security.identity_revision")
            .Select(config => config.CfgValue).SingleOrDefaultAsync(ct);
        if (revision is null || !ulong.TryParse(revision, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _))
            throw new InvalidOperationException("Database identity revision missing or invalid.");
        var triggers = await db.Database.SqlQuery<string>($"""
                SELECT TRIGGER_NAME AS Value
                FROM information_schema.TRIGGERS
                WHERE TRIGGER_SCHEMA=DATABASE() AND TRIGGER_NAME LIKE 'trg_identity_%'
                """)
            .ToArrayAsync(ct);
        if (!IdentityRevisionTriggers.ToHashSet(StringComparer.Ordinal).SetEquals(triggers))
            throw new InvalidOperationException("Database identity revision triggers missing or unexpected.");
    }
}
