# ASP.NET Core + React IIS 正式安装

本包在**目标 Windows 服务器**使用，不需要 Rust、Node.js 或源码。程序使用 .NET 8 x64 framework-dependent 发布；需要先安装 IIS、IIS Application Initialization、.NET 8 Hosting Bundle 和 MySQL。正式对外使用应配置 HTTPS 证书；现有开发站点若暂用 HTTP，发布配置中的 `WebBaseUrl` 必须与实际地址一致且 `CookieSecure=false`；非回环 HTTP 地址在 Production 下还必须显式设置 `App.AllowInsecureCookies=true`，否则应用拒绝启动（见下文“升级注意”）。

实时协作使用 SignalR，建议在目标服务器的 IIS 角色服务中启用 **WebSocket Protocol**（Windows Server 功能名 `Web-WebSockets`）。反向代理也需允许 WebSocket Upgrade；Hub 路径为 `/api/v1/collaboration/live`，前后端保持同源。未启用 WebSocket 时 SignalR 可尝试其他传输，连接失败时前端恢复轮询。不要记录 Hub 的 `access_token` 查询参数，IIS 日志应移除 URI Query（`cs-uri-query`）字段或配置等效的脱敏日志；它用于浏览器的 WebSocket/SSE 握手，包含短期访问令牌。

当前版本只支持**一个 API 进程、一个部署副本**。SignalR 连接注册表、实时事件队列/去重和原生下载 grant 都在进程内存中：IIS 应用池必须保持 `processModel.maxProcesses=1`，不得启用 web garden，也不得让同一业务环境同时运行第二个 IIS 站点、Windows 服务、容器或服务器副本。负载均衡粘性会话不能补齐跨实例事件传播，也不能让另一进程读取本进程签发的下载 grant，因此不足以支持多副本。进程回收、升级和重启会使尚未兑换的下载 grant、已兑换的短时下载 session 失效，并断开 SignalR；客户端应重新连接并重新申请下载。扩容前必须同时实现 SignalR backplane、跨实例业务事件传播/去重，以及下载 grant/session 的共享原子存储，完成故障切换与撤销回归后才能增加 worker 或副本。

项目复制由持久化 `ProjectCopyWorker` 执行，`App.CopyWorkerEnabled` 默认值为 `true`，并独立于维护任务的 `App.WorkerEnabled`。worker 用数据库命名锁保证同一数据库只有一个领取者，并在 `project_copy_worker_state` 递增 epoch 以阻止失去租约的旧 worker 提交；任务和进度保存在 `project_copy_jobs`。重启时，遗留的 `running` 任务会恢复为 `pending`，旧 execution token 的暂存目录会清理，再以新 token 和 epoch 执行。若显式关闭 `CopyWorkerEnabled`，复制提交返回 503，不能形成无人处理的排队任务。

## 准备

1. 将 `deloy` 下生成的整个版本文件夹复制到服务器的独立临时目录，保留其中 `manifest.json`，安装脚本会据此检查全部文件。默认不生成 ZIP；如果打包时显式使用了 `-CreateArchive`，则将 ZIP 与 `.sha256` 一并复制到服务器，核对哈希后解压。
2. 默认发布仍将本机私有默认值写入 `appsettings.Production.json`，包括数据库连接、JWT、实际访问地址、存储目录及本次包独立生成的初始管理员密码；`appsettings.json` 仅保留日志等基础设置。发布脚本默认拒绝脏工作区、HTTP/不安全 Cookie 和 root 数据库账号，始终执行 `npm ci`，并对输出目录以及 ZIP/校验边车设置仅当前账号、SYSTEM、Administrators 可读写的 ACL。隔离环境确有需要时必须显式传 `-AllowDirty` 或 `-AllowInsecurePrivateConfiguration`，对应选择会记录在 manifest。`-AllowInsecurePrivateConfiguration` 且 `WebBaseUrl` 为非回环 HTTP、`CookieSecure=false` 时，发布脚本自动写入 `App.AllowInsecureCookies=true` 并在 manifest 记录 `configuration.insecureCookies=true`；HTTPS 包和外部配置模板一律为 `false`，`verify-release.py` 与安装/维护脚本会拒绝 HTTPS 配置中的 `true`。将默认发布包作为含凭据的私有制品保管，不要放入公开下载位置或给应用池写权限。直接把包作为现有 IIS 站点物理目录时，程序会读取包内配置；若使用正式安装脚本，则把配置复制到网站外复核后作为 `-ConfigPath` 传入。已有站点升级须保留原 JWT 和数据库配置。SMTP 在系统「系统参数」页面保存到数据库，尚未设置时不发送邮件。
   若不允许制品携带环境机密，发布时传 `-ExternalConfigurationTemplate`。该模式保留空的连接串、JWT 和初始密码，仅能配合下文正式安装脚本及一份已在服务器外部准备好的完整 `ConfigPath` 使用，不能直接绑定启动。
3. `appsettings.example.json` 和外部配置模板默认 `App.AutoInitializeDatabase=false`，避免库名写错或库被删后静默新建空库并用初始密码创建 `admin`；仅默认的含凭据私有包（`bundled-private`）由发布脚本显式写入 `true` 以便直接绑定站点首次启动。首次初始化时才临时设为 `true`（初始化成功、`/health` 正常后改回 `false`），或不开启而改用 `dotnet .\Yf.Api.dll --initialize-database`。开启时，第一次启动如果配置的数据库不存在，会自动创建；如果是空库，会执行 EF Core 迁移建表并创建 `admin`。项目复制 worker 默认开启。MySQL 账号需要目标库的创建、建表及数据读写权限；协作文件和复制任务暂存目录使用网站外的 `StorageRoot`，应用池身份需要该目录的修改权限。OEM 默认保持 `OemStorageRoot=""`，不影响协作站点启动；配置 OEM 时必须使用独立的 OEM 根。应用不内置病毒库或恶意软件扫描服务。
4. 初始登录账号为 `admin`，初始密码查看私有包 `appsettings.Production.json` 中的 `App.BootstrapPassword`。发布脚本为每个私有包独立随机生成，不写回本机默认值，也不输出到日志；首次登录必须修改。已初始化的数据库在重启或升级时不会重建、重新播种或重置管理员密码；初始化完成后应从实际部署配置中移除初始密码。外部配置模板模式由管理员在服务器外部配置中另行生成并保管该密码。

自动初始化只处理不存在或完全为空的数据库，并以数据库锁协调并发启动。非空数据库只检查 EF 迁移历史和必要种子，绝不自动执行升级迁移。历史不匹配、旧版待迁移或初始化中断留下的部分表都会停止并报错，不会删除现有数据或自动重试 DDL。已有数据库升级仍需先备份，再显式运行 `dotnet .\Yf.Api.dll --migrate-database`。

未开启 `App.AutoInitializeDatabase`（外部配置模板的默认状态）时，先手动创建空库，设置进程环境变量 `YF_BOOTSTRAP_PASSWORD`，再执行 `dotnet .\Yf.Api.dll --initialize-database`；也可只在首次安装的外部配置中临时设置 `AutoInitializeDatabase=true`，安装脚本据此在启动后检查 `/health` 并提示改回 `false`。启动后已存在的数据库不会要求保留初始密码。

本版本迁移链包含恢复后的 OEM 表、权限和专属配置。对已有数据库执行 `--migrate-database` 前必须完成可验证的备份，并逐条核对实际待执行迁移；只复制新程序而不迁移时，启动校验会拒绝旧的迁移状态。独立 `OemStorageRoot` 不进入本脚本的协作备份，不能用数据库/协作存储备份替代 OEM 文件保留方案。

### OEM 与独立存储

完整 OEM 配置、文件校验和验收边界见 [OEM 当前集成与部署](../docs/OEM当前集成与部署-2026-10-05.md)。`OemStorageRoot` 必须预先创建为本地独立目录；安装脚本核对它与包、站点、配置、`StorageRoot` 和日志目录双向不重叠（安装不涉及备份目录；备份目录与 OEM 根的隔离由 `maintain-iis.ps1` 在维护时核对），并将 ACL 限制为 SYSTEM、Administrators 与应用池身份。上传内容只进行完整性与文件格式检查（2026-11-13 起不再打开压缩包），该检查不等同于恶意软件扫描。

发布包不包含病毒库、扫描服务安装/更新脚本或病毒扫描验证步骤。

每个版本包含的 EF 迁移以发布包内程序集为准（`Yf.Api/Infrastructure/Migrations`，按时间戳排序）；升级前把目标库 `__EFMigrationsHistory` 的最后一条与新版本的最新迁移对照，确认本次需要执行哪些迁移。例如 `20260923141854_AddProjectCopyJobs` 创建持久化 `project_copy_jobs` 队列、`project_copy_worker_state` epoch 状态及相关索引，其后的版本仍可能追加新迁移。已有非空数据库不会在普通启动时自动升级；只要新版本比目标库多出任何迁移，就必须在停写、备份后执行 `dotnet .\Yf.Api.dll --migrate-database`，再启动新版本。迁移未完成时不能先开放依赖新表的前端入口（如复制）。

## 绑定现有开发 IIS 站点

若站点已经创建，网站物理目录可直接指向本包根目录；`appsettings.Production.json` 已写入发布时的配置，`web.config` 无需再设置 `YF_CONFIG_PATH`。应用池使用“无托管代码”、64 位，且 `processModel.maxProcesses=1`，并给其身份对程序目录只读、对独立存储目录修改权限。还要设置应用池 `startMode=AlwaysRunning`、`processModel.idleTimeout=0`、`recycling.periodicRestart.time=0`，并开启站点预加载（`preloadEnabled=true`），否则没有人访问时进程会退出，邮件、到期提醒、定时备份等后台任务随之停止；`maintain-iis.ps1` 执行时会对这些设置给出警告和修改命令。包内 `web.config` 已把 IIS 请求体上限设为 64 MiB（与应用一致；IIS 默认约 28.6 MiB，更大的图片和导入会直接返回 413）。首次回收应用池会自动初始化新库，之后检查 `/health`。不要把包根目录开放为下载目录，也不要给应用池写入 `appsettings.Production.json` 的权限。本方式只解决当前开发站点直接绑定问题；下述安装和维护脚本仍使用站点外的生产配置。

## 安装新站点

在目标服务器管理员 PowerShell 中，从发布包根执行：

```powershell
.\install-iis.ps1 `
  -HostName 'yf.example.com' `
  -CertificateThumbprint '替换为LocalMachine-My证书指纹' `
  -ConfigPath 'D:\YfConfig\appsettings.Production.json' `
  -SiteRoot 'C:\inetpub\yf_system_dotnet'
```

脚本核对包文件 SHA-256、程序包/站点/配置/存储独立路径、证书、Hosting Bundle 和运行时，然后创建新应用池、新 HTTPS 站点。应用池会被明确设置并回读验证为 `processModel.maxProcesses=1`；无法保持单 worker 时安装停止。安装同时关闭 IIS 默认每 29 小时一次的定时回收（`recycling.periodicRestart.time=00:00:00`，回读验证）：应用池禁止新旧进程重叠，每次回收都是一次短暂停机，会断开实时连接、作废下载授权、中断进行中的传输，并重跑启动时的文件校验。已有站点执行 Upgrade/Restore 时，若仍开启定时回收会给出警告和关闭命令，脚本不自动修改。复制包后会清空站点内 `appsettings.json` 和 `appsettings.Production.json` 的凭据回退，正式站点只使用 `YF_CONFIG_PATH` 指向的外部配置；升级和恢复也执行同样处理。清空凭据回退时只清除 `App` 下的连接串、JWT、存储/日志路径、初始密码和 SMTP 密码并关闭自动初始化，`Logging`、`Serilog`、`AllowedHosts` 等非敏感设置保持发布包原值；`web.config` 中的 `YF_CONFIG_PATH`、`ASPNETCORE_ENVIRONMENT`、`DOTNET_ENVIRONMENT` 按名称替换为唯一一项（重复键会让 IIS 整站报 500.19）。它关闭配置文件 ACL 继承，只保留当前管理员、SYSTEM、Administrators 完全控制和应用池身份只读；程序目录关闭继承并递归清除包内显式访问项，只保留 SYSTEM、Administrators 完全控制和应用池 `ReadAndExecute`，不会保留父目录的 `Users`/`Authenticated Users` 写权限。前后端同站点、同来源，不需要 ARR、URL Rewrite 或 Rust Windows 服务。

业务存储目录（`App.StorageRoot`）、OEM 文件目录（非空 `App.OemStorageRoot`）和日志目录（`App.LogDirectory`，见下文“日志”）使用显式 ACL：关闭继承并丢弃根目录原有的继承/显式项，只保留 `SYSTEM` 与 `BUILTIN\Administrators` 完全控制（管理员不会被锁在目录外）以及 `IIS AppPool\<应用池名>` 修改权限。新建或空目录会自动规范；非空既有目录在安装或 Upgrade/Restore 停池前递归检查根目录的有效 ACE 和全部子项显式 ACE，只允许上述三类身份。发现 `Users`、`Authenticated Users`、旧服务账号或其他主体的读写权限时，脚本在不修改任何 ACL 的情况下列出路径和 SID 并停止；管理员须先确认这些权限是否仍有业务依据，再移除或改为受控的独立备份流程后重试。脚本不会为求通过而静默删除可能属于运维流程的子项 ACE。

启动站点后，脚本从配置的 HTTPS 来源（`https://<HostName>[:端口]`）检查 `/health`，要求 `status=ok, db=up`（`/health` 同时返回 `storage=up|down`，数据库和存储目录（含已配置的 ODM/OEMA 目录）读写探测都正常时才为 200/`status=ok`，否则 503/`status=degraded`），默认最多等待 180 秒（`-HealthCheckWaitSeconds`、`-HealthRequestTimeoutSeconds` 可调）；PowerShell 5.1 会显式启用 TLS 1.2，超时报错会附带最后一次失败原因。检查失败按下述规则整体回滚，因此配置错误、数据库不可达或应用启动失败（HTTP 500.30）不会留下半安装站点。探测需要在服务器本机能按 `HostName` 解析到本站；DNS 尚未切换时可在 hosts 中临时指向本机，或传 `-SkipHealthCheck` 并在切换后人工检查。外部配置 `App.AutoInitializeDatabase` 不为 `true`（示例默认）时空库需另行显式初始化，脚本跳过该检查并给出警告，初始化后必须人工检查 `/health`；为 `true` 且检查通过后，脚本提示把它改回 `false`。

脚本拒绝已存在站点/应用池和非空目标目录，不覆盖其他部署。所有预检完成后才开始写入；复制、ACL、应用池、站点、证书绑定、启动或 `/health` 检查失败时，脚本先等工作进程退出（最多 60 秒），再删除本次创建的站点/池和复制内容以及本次新建且仍为空的日志目录，并恢复配置、存储、已有日志目录及原有空站点目录的 ACL，随后可用原命令重跑。若警告回滚不完整，保持现场并先处理列出的准确资源。它不自动开放防火墙、不修改 DNS，也不停止现有后端服务。请按实际网络环境配置 DNS、443/TCP 与 HTTPS 证书，并在停写窗口切换入口。

### 日志

在外部配置中设置 `App.LogDirectory`（站点、程序包、配置和存储目录之外的本地绝对路径，见 `appsettings.example.json`）后，应用除写入 IIS/事件日志外，还会在该目录按天滚动写入纯文本应用日志（每行一条，记事本即可打开）；文件名 `yf-api-YYYYMMDD.log`，每天一个，单文件超过 100 MiB 时按大小续写新文件。应用在启动时和之后每 6 小时删除 `App.LogRetentionDays`（默认 30 天）内未再写入的日志文件，无需计划任务；旧版本留下的 `yf-api-*.clef` 也一并按天数清理，目录中其他文件不会被删除。请求日志只记录方法、路径、状态码和耗时，**从不记录查询字符串**（SignalR 握手的 `access_token` 在查询字符串中）；IIS 日志字段同样由安装脚本去掉 `cs-uri-query`。未设置 `App.LogDirectory` 时不写文件日志。

安装时 `-LogRoot` 可省略，默认取外部配置中的 `App.LogDirectory`；安装脚本不改写外部配置，因此显式传入 `-LogRoot` 时必须与配置中的值一致，否则拒绝安装。目录不存在时会创建，并与业务存储使用同样的显式 ACL。Upgrade/Restore 对已有非空日志目录也在停池前执行递归 ACL 检查，通过后再规范根 ACL；不会只追加应用池权限并保留未知主体。日志可能包含账号、IP 和业务对象 ID，按内部运维数据保管，不要放在网站目录或共享给普通用户。

### 存储路径（系统参数页面配置，2026-10-31）

`App.StorageRoot`、`App.OemStorageRoot`、`App.LogDirectory` 只在数据库第一次启动时写入 `storage_locations` 作为初始值；之后以“系统参数 → 存储位置”页面为准（权限点 `storage:manage`，默认授予系统管理员），配置文件里的值不再生效（不一致时启动日志给出提示）。详见 [存储路径页面配置与在线迁移方案](../docs/存储路径页面配置与在线迁移方案-2026-10-31.md)。

- 更换路径前，管理员须先创建新目录（或其父目录）并给 `IIS AppPool\<应用池名>` 修改权限；页面会以网站账号写入探测文件，失败即拒绝。程序不会修改 ACL，迁移完成后请按上文为新目录设置同样的显式 ACL（下次 Upgrade/Restore 会检查）。
- 协作 / OEM 存储在线迁移不停服：新内容立即写入新目录，读取兼容旧目录；后台按“系统参数 → 存储迁移速度上限”（默认 50 MB/秒）复制并逐个校验 SHA-256，等旧目录中开始的上传结束后，再校验一次并删除旧目录中已迁移的文件（内容不一致或无法删除的文件保留并在页面提示）。迁移期间文件垃圾回收、孤儿扫描、blob 校验和 OEM 核对暂停，完成后自动恢复。
- 日志目录切换立即生效，旧日志文件随后移动到新目录。首次设置 OEM 存储需重启站点后生效。
- `maintain-iis.ps1` 用 `mysql.exe` 读取数据库中的生效路径进行备份、授权和检查；存储迁移未完成时拒绝维护。Restore 导入数据库后把 `storage_locations` 改为本次恢复配置中的目录。
- 恢复到路径不同的服务器、未经 Restore 脚本时，在站点停止状态下执行 `dotnet .\Yf.Api.dll --set-storage-path <COLLAB|OEM|LOG> <已存在的绝对路径>`：只改数据库记录，不移动文件。

### 改为页面配置的参数与升级时的迁移（2026-10-31）

以下参数改由页面维护，外部配置文件中的同名值只在数据库第一次缺少该项时作为初始值写入：

| 页面 | 参数（配置文件中的名称） | 数据库键 |
|---|---|---|
| 系统参数 → 存储位置 | `StorageRoot`、`OemStorageRoot`、`LogDirectory` | `storage_locations` 表 |
| 系统参数 → 系统参数 | `AuditRetentionDays`、`MailRetentionDays`、`MailPendingTtlDays`、`UploadSessionRetentionDays` | `retention.audit_days`、`retention.mail_days`、`retention.mail_pending_days`、`retention.upload_session_days` |
| 系统参数 → 系统参数 | `UploadMaxActiveSessionsPerUser`、`UploadMaxPendingBytesPerUser` | `upload.max_active_sessions_per_user`、`upload.max_pending_bytes_per_user` |
| 系统参数 → 系统参数 | `BlobVerifyBytesPerCycle`、`StorageMigrationBytesPerSecond`、`BatchDownloadMinBytesPerMinute`、`BatchDownloadMaxDurationMinutes` | `maintenance.blob_verify_bytes_per_cycle`、`storage.migration_bytes_per_second`、`download.batch_min_bytes_per_minute`、`download.batch_max_duration_minutes` |

- **升级已有站点**：照常用 `maintain-iis.ps1 -Action Upgrade -MigrateDatabase` 升级，不需要手工搬移。新版本第一次启动时，用当前外部配置文件中的值（未填写的项取程序默认值）补齐上述数据库记录，原有自定义值原样出现在页面上。升级前请确认配置文件中的这些值就是现网正在使用的值。
- **之后**：只在页面修改，保存后立即生效（日志目录、存储位置见上节）。配置文件中的同名项保留也无妨，但不再生效；与页面值不一致时启动日志会列出这些参数作为提醒。需要以配置文件为准时，改页面即可，不要直接改数据库。
- **新安装**：模板 `appsettings.example.json` 中的值就是页面的初始值。
- **恢复**：Restore 恢复的是备份时数据库中的页面设定；存储位置会改为本次恢复配置中的目录（见上节）。

### 其他运行配置

以下 `App` 键均有安全默认值（见 `appsettings.example.json`），一般无需修改；超出范围时应用拒绝启动：

| 键 | 默认 | 说明 |
| --- | --- | --- |
| `MaxActiveSessionsPerUser` | 20 | 每个账号的有效登录会话上限（1–1000），超出时撤销最旧会话 |
| `UploadMaxActiveSessionsPerUser` | 20 | 每个账号同时进行中的分块上传会话上限（1–1000） |
| `UploadMaxPendingBytesPerUser` | 21474836480（20 GiB） | 每个账号未完成上传的总字节上限（1 GiB–16 TiB） |
| `BlobVerifyBytesPerCycle` | 2147483648（2 GiB） | 后台每轮校验共享 blob 的字节预算（64 MiB–1 TiB） |
| `BatchDownloadMinBytesPerMinute` | 65536 | 批量 ZIP 下载任一 60 秒窗口内传输少于该字节数即中止 |
| `BatchDownloadMaxDurationMinutes` | 120 | 单次批量 ZIP 下载的最长时长（5–1440 分钟） |
| `MailPendingTtlDays` | 3 | 待发送邮件超过该天数仍未发出即取消（1–365） |
| `AdditionalWebOrigins` | `[]` | 同一站点的其他访问地址（如内网与外网各一个），JSON 数组，每项只写 `协议://主机[:端口]`，协议须与 `WebBaseUrl` 相同；登录、CORS、实时连接和下载来源校验都接受这些地址。邮件中的链接仍只使用 `WebBaseUrl`，应填收件人都能打开的地址 |
| `AllowInsecureCookies` | false | 仅用于非回环 HTTP 私有部署时允许 `CookieSecure=false`；HTTPS 站点下无效且被部署脚本拒绝 |
| `OemStorageRoot` | 空 | OEM 专属本地根；必须与程序、配置、日志、协作 `StorageRoot` 和备份目录独立，空值表示未配置 OEM 文件入口 |
| `MysqldumpDirectories` | `[]` | 页面内的数据库定时备份默认只执行系统程序目录（`Program Files` 等）下的 `mysqldump`；客户端装在别处（如 `D:\mysql\bin`）时，在此列出其所在目录（绝对路径的 JSON 数组）。这里列出的目录只应允许服务器管理员写入 |

应用运行期间持有 MySQL 命名锁 `yf:app-running:<哈希>`；开发数据重置在锁被占用时拒绝执行。

### 升级注意：HTTP 私有站点

本版本起，Production 环境下 `CookieSecure=false` 只在 `WebBaseUrl` 为回环地址或显式设置 `App.AllowInsecureCookies=true` 时被接受，`WebBaseUrl` 为 HTTPS 时一律要求 `CookieSecure=true`。直接以包目录作为站点、使用非回环 HTTP 地址的现有开发/隔离站点，若沿用旧配置升级会启动失败（IIS 500.30）：请用新版本发布脚本重新打包（自动写入该键），或在实际配置中手工加入 `"AllowInsecureCookies": true`。正式 HTTPS 站点不受影响。

如果配置文件父目录不允许应用池遍历，还需由管理员给对应应用池授予父目录“遍历文件夹”权限；父目录本身不能给应用池或广泛主体写入/删除子项权限，否则仍可能替换配置文件。不要给网站目录业务文件写权限，不要给 Everyone、Users 或 Authenticated Users 配置读权限。组织确需额外备份/运维主体读取配置时，安装后由管理员按最小权限显式添加，并重新核对应用池仍然只有读取权限。

## 正式服务器备份、升级与恢复

以下命令必须在**目标服务器的管理员 Windows PowerShell 5.1** 中执行，并保持 `maintain-iis.ps1` 与同一发布包中的 `maintenance-common.ps1` 位于同一目录。示例站点名为安装脚本默认值 `YfSystemDotNet`；如果安装时使用了其他名称，三种操作都必须传入该实际名称。

维护只支持由独立应用池承载、没有子应用的现有 IIS 站点。应用池必须使用 `ApplicationPoolIdentity`、不加载用户 profile，并保持 `processModel.maxProcesses=1`；维护脚本在停止任何进程前检查这些条件，web garden 配置会被拒绝。站点必须使用外部 JSON 作为唯一主配置，由 `web.config` 中唯一的 `YF_CONFIG_PATH` 指向该文件，并以 in-process 的 `dotnet .\Yf.Api.dll` 标准形式启动。执行前移除站点、应用池、应用池默认值、机器和当前 PowerShell 中的 `App__*` / `App:*` 高优先级覆盖；维护脚本会拒绝这些覆盖和继承的额外 `YF_CONFIG_PATH`，防止备份、迁移或健康检查连接到另一套资源。正式配置的 `WebBaseUrl` 必须是实际 HTTPS 来源，`CookieSecure` 必须为 `true`。

服务器需安装与目标 MySQL 兼容的 5.7 或更高版本 `mysql.exe`、`mysqldump.exe` 客户端；若不在 `PATH`，按下例传绝对路径。备份前脚本读取 `mysqldump --help`/`--version` 并（提供 `-MySql` 时）查询服务器版本：客户端支持时追加 `--set-gtid-purged=OFF`，避免开启 GTID 的源库在转储中写入需要 SUPER 权限的 `GTID_PURGED`；仅当 MySQL 8 客户端备份 5.7 服务器时追加 `--column-statistics=0`（MariaDB 客户端不追加）。探测输出保存在备份目录的 `dump-help.stderr.log`、`dump-version.stderr.log`、`server-version.stderr.log`。其他版本兼容性仍需在维护窗口前确认。所有目录必须是互不包含的本地绝对路径，不能经过 junction/symlink 等重解析点；备份目录、新程序目录和恢复存储目录必须不存在或为空。

数据库位于 `localhost`、`127.0.0.1` 或 `::1` 时，为兼容隔离测试和同机维护，连接串可以继续使用 `None`、`Disabled`、`Preferred` 等现有 `SSL Mode`。任何非回环数据库都必须设置 `SSL Mode=VerifyFull`，维护脚本会传给 `mysql`/`mysqldump` 为 `VERIFY_IDENTITY`，拒绝 `Preferred`、`Required` 和 `VerifyCA`，避免加密降级或只验 CA 不验主机名。私有 CA 可在连接串中使用 `CACertificateFile`、`CA Certificate File`、`SslCa` 或 `SSL CA` 指向网站、存储和包目录之外的本地绝对只读文件；脚本核对文件存在且无重解析点，并把它传为 `ssl-ca`。客户端证书/私钥仍不由维护脚本接管，需单独配置受控的备份客户端。

### Backup

从当前站点生成同一 `SiteName` 的离线备份：

```powershell
.\maintain-iis.ps1 `
  -Action Backup `
  -SiteName 'YfSystemDotNet' `
  -BackupDirectory 'E:\YfBackups\2026-09-11-before-upgrade' `
  -MySqlDump 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysqldump.exe'
```

备份包含当前程序、协作 `StorageRoot`、外部 JSON 配置、数据库表、触发器、存储过程和事件；不复制独立 `OemStorageRoot`。脚本仍把 OEM 根纳入路径隔离，禁止备份目录位于其中或包含它。`mysqldump` 使用 `--single-transaction --routines --triggers --events`，因此备份账号除 `SELECT`、`SHOW VIEW`、`TRIGGER` 外还需要目标库的 `EVENT` 权限（导出存储过程需能读取其定义），缺少时备份失败，日志见备份目录 `dump.stderr.log`。备份目录用清单记录文件 SHA-256；manifest 会显式标记 `containsSecrets=true`、`protection=restricted-acl`。它同时包含数据库凭据、JWT/SMTP 等密钥、业务数据和协作上传文件，目录 ACL 只解决本机访问控制，不是静态加密；必须放在网站目录之外受限且已启用 BitLocker、EFS 或等效受控加密的备份介质上，限制管理员/备份账号访问，不提交源码库，不通过普通文件共享长期暴露，并按保留策略安全清除。Restore 默认使用新的空 OEM 根并写入存储核对标记；由于 OEM 文件不备份，核对后历史 OEM 文件会被永久标记为 `MISSING_UNVERIFIED`，不可再交付（不是“暂时不可交付”）。只有沿用现有 OEM 根时（见下文 `-ReuseOemStorage`），备份时仍在盘上的文件才能继续交付。

停止应用池之前，脚本会估算本次复制所需空间（Backup/Upgrade：程序、文件存储和数据库表数据；Upgrade 另加新程序包；Restore：备份中的文件存储和程序），按磁盘合并并各留 1 GB 余量，不足时直接退出，网站保持运行。Restore 导入数据库所需的 MySQL 磁盘空间不在估算内。

维护脚本**不做备份轮转**：每次 Backup/Upgrade 都要求新的空 `-BackupDirectory`，完整复制程序和全部存储文件，旧备份不会被自动删除，磁盘占用随次数线性增长。按组织保留策略人工清理：先确认更新的备份已通过清单校验（或已成功恢复演练）且不再是某次迁移的回退基线，再删除整个旧备份目录，例如 `Remove-Item -LiteralPath 'E:\YfBackups\2026-09-11-before-upgrade' -Recurse`。不要只删除其中的 `database.sql` 或 `storage`，否则该备份的清单校验会失败、无法恢复；也不要把清理写成自动任务而误删仍需要的回退点。（开发机 `scripts/restart-dev.ps1` 的 `before-restart.sql` 仅默认保留最近 5 份，由 `-KeepBackups` 调整，与本节正式备份无关。）保留明文目录格式是为了维持现有跨机恢复合同；复制到其他介质前由运维层负责加密。远程数据库必须先满足上面的 `VerifyFull` 证书身份验证要求，不能依靠网络边界代替传输加密。

### Upgrade

升级前准备已核对清单的新发布包和一个新的空程序目录。命令会先在应用池停止期间完成同样的离线备份，再复制新包、按需迁移并切换现有站点物理路径：

```powershell
.\maintain-iis.ps1 `
  -Action Upgrade `
  -SiteName 'YfSystemDotNet' `
  -BackupDirectory 'E:\YfBackups\2026-09-11-before-upgrade' `
  -PackageRoot 'D:\Packages\YfDotNet-NEW' `
  -NewSiteRoot 'C:\inetpub\yf_system_dotnet_20260911' `
  -MySqlDump 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysqldump.exe' `
  -MigrateDatabase
```

只有该版本确实要求 schema 升级时才传 `-MigrateDatabase`；否则省略。升级继续使用当前数据库、存储和外部配置。OEM 文件根不进入备份，升级也不改动其中的文件；配置中新启用 `OemStorageRoot` 时，必须先创建该目录，脚本会在停止应用池之前检查。不要直接覆盖当前程序目录，也不要同时让新旧版本写同一套资源。

### Restore

恢复只接受清单中 `siteName` 与当前 `-SiteName` 相同的备份。先由 DBA 创建**不同于当前数据库名**的新数据库及专用账号，并确认目标 schema 中表、routines 和 events 均为零；不要把原库清空后复用。再准备新的空程序目录、新的空存储目录和新的外部 JSON 配置。新配置必须指向这些新资源，保持当前站点完全相同的 HTTPS `WebBaseUrl`，并设置 `CookieSecure=true`。

`App.JwtSecret` 必须与备份中 `configuration.json` 的值相同：数据库里的 SMTP 授权码和 IPMS 密码用它派生的密钥加密。脚本在停止应用池之前比对，不一致时拒绝恢复（不会输出密钥）。确实要更换密钥时传 `-AcceptNewJwtSecret`，恢复后须在页面重新填写这两项，所有人需重新登录。

```powershell
.\maintain-iis.ps1 `
  -Action Restore `
  -SiteName 'YfSystemDotNet' `
  -BackupDirectory 'E:\YfBackups\2026-09-11-before-upgrade' `
  -NewSiteRoot 'C:\inetpub\yf_system_dotnet_restore_20260911' `
  -RestoreConfigPath 'D:\YfConfig\appsettings.Restored.json' `
  -MySql 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe'
```

恢复默认会读取**当前**数据库，取得站点实际使用的存储路径。当前数据库已丢失或损坏时，传 `-CurrentDatabaseUnavailable` 跳过读取，当前路径改取外部配置文件中的值；若曾在页面更换过存储位置，这些值可能已过时。此时同时使用 `-ReuseOemStorage`，脚本无法核对 OEM 根是否就是当前在用的目录，只检查其中有 `available` 或 `quarantine` 目录，请自行确认恢复配置中的 `OemStorageRoot` 是站点最后使用的目录：指错会使历史 OEM 文件被永久标记为缺失。

`-ReuseOemStorage` 让恢复沿用当前 `OemStorageRoot`（恢复配置中的 OEM 根必须与当前配置完全相同），不要求其为空、也不重置其 ACL。典型用途是迁移失败后的回退：升级前的离线备份与 OEM 根是在同一次停池期间形成的，沿用后数据库与文件一致。

备份较旧时，OEM 根里会有恢复出的数据库不认识的内容（备份之后上传的附件、当时不在上传中的分片目录、功能规范书缓存）。它们**不会被删除**：脚本在导入数据库后、启动恢复出的应用之前，按该数据库（`oem_transfer_files` 中除 `PURGED` 以外的记录、状态为上传中/合并中的会话、当前与归档的规范书清单）判定，把不认识的内容移到 `<OEM 根>\restore-orphans\<UTC 时间>\`（保留 `quarantine\`、`available\`、`uploads\`、`ipms-specs\` 下的相对路径），并打印数量与目录。查询恢复出的数据库失败时恢复中止，不移动任何文件；恢复在之后任一步失败（包括健康检查）时，本次移动的内容会移回原处。脚本提示未能全部移回时，先按下面的命令手工移回，再启动应用池。恢复失败后不要手工把站点指向已解出的程序目录启动，应换一套新的空目标重新执行 Restore。

恢复后应用启动时按 `RESTORED` 标记核对：库中有记录但实体缺失的文件置 `MISSING_UNVERIFIED`；备份后才被晋升到 `available/` 的同名文件，经大小与 SHA-256 核对一致后移回库中记录的位置（审计 `OEM_RECONCILE_FILE_RELOCATED`）。备份早于 OEM schema 时不能使用该参数。

`restore-orphans\` 目录的处理：

- 日常孤儿清理不扫描它，维护备份不包含它，也不会自动过期。确认不会再切回原数据库、也不会改为恢复更新的备份后，由管理员手工删除。
- 当前数据库重新认识其中某个文件时自动移回：应用在后台任务开始前和每小时的存储核对中检查，功能规范书缓存在启动时和每天一次的缓存清理前检查（审计 `OEM_RECONCILE_ORPHAN_RETURNED`）；用本脚本改为恢复更新的备份时，脚本也会先移回。
- 切回原站点（原数据库）且原站点的程序版本早于这项功能时，它不会自动移回，启动后的存储核对会把缺失文件标为 `STORAGE_LOST`，传递单状态不能复原。**必须在启动应用池之前**手工移回，有多个时间目录时从新到旧执行（不覆盖同名文件）：

  ```powershell
  robocopy 'D:\YfData\oem\restore-orphans\<UTC 时间>' 'D:\YfData\oem' /E /MOVE /XC /XN /XO
  ```

不经脚本、手工把数据库恢复到较早时点而继续沿用 OEM 根时，必须在启动站点前用同一外部配置执行 `dotnet .\Yf.Api.dll --oem-mark-restored` 写入核对标记，应用随后同样把数据库不认识的内容移到 `restore-orphans\`。不写标记时，这些文件会被日常清理当作孤儿、超过 48 小时后删除，库中已不存在的文件也不会被核对。所部署的程序版本早于这项功能时，它的恢复后核对会直接删除不认识的文件，启动前应先另行复制整个 OEM 根。

Restore 使用备份内的程序和 schema，不接受 `-MigrateDatabase`。若导入失败，脚本给出 MySQL 的错误号、行号和原因（引号中的内容已遮盖），新数据库可能只写入了一部分；保留失败现场供 DBA 判断，换另一套全新的空目标重试。成功恢复后如需升级，再使用与目标版本对应的 `Upgrade` 流程。

三种操作都会先停止该站点的专属应用池并等待其工作进程全部退出。脚本只管理这个命名站点的专属池，不能排除其他 IIS 站点、Windows 服务、计划任务、命令行工具或远程实例继续写同一数据库和存储；管理员必须在维护窗口前识别并停止所有外部写入者。新程序复制并写入站点配置、授予权限后，会在执行 `--migrate-database`/`--convert-file-blobs` 和切换路径之前做一次部署预检：核对新包必需文件、外部配置中的连接串/JWT（至少 32 字节）/存储/`WebBaseUrl`、存储目录读写探测和应用池修改权限、配置的日志目录读写，以及包 `runtimeconfig` 要求的 .NET 运行时；该预检不连数据库、不要求迁移已完成，失败时不会触及数据库。迁移后的最终 schema 由启动校验和 `/health` 确认；原池本来在运行时，切换后从配置中的同一 HTTPS 来源检查 `/health` 的 `status=ok, db=up`，默认最多等待 120 秒，可用 `-HealthCheckWaitSeconds` 和 `-HealthRequestTimeoutSeconds` 调整。未执行数据库迁移时，后续失败会自动恢复原 `physicalPath`，但池保持停止供人工核查；一旦 `-MigrateDatabase` 已开始，脚本绝不自动启动可能不兼容的旧版本，也不切回旧路径。此时按本次受保护备份恢复到一套新数据库、新存储、新程序目录和匹配配置，再切换站点。脚本不会删除旧数据库、旧存储或旧程序目录；旧资源确认不再需要前，按成套回退边界保留。

`Restore` 维护的是现有 IIS 站点，不会在裸机上创建 IIS、证书、绑定或应用池。灾难恢复到新机器时，先安装 IIS、Hosting Bundle、证书和 MySQL 客户端，使用**备份所对应版本**的发布包创建与备份同名的专属站点，例如：

```powershell
.\install-iis.ps1 `
  -PackageRoot 'D:\Packages\YfDotNet-BACKUP-VERSION' `
  -HostName 'yf.example.com' `
  -CertificateThumbprint '替换为LocalMachine-My证书指纹' `
  -ConfigPath 'D:\YfConfig\appsettings.DisasterStaging.json' `
  -SiteName 'YfSystemDotNet' `
  -AppPoolName 'YfSystemDotNet' `
  -SiteRoot 'C:\inetpub\yf_system_dotnet_staging'
```

这一步使用的临时外部配置、程序目录、数据库和存储仍须与最终恢复目标分开，并保持站点不对外服务。随后用同版本 `maintain-iis.ps1 -Action Restore` 恢复到另一套新空数据库、存储、程序目录和外部配置。这是分阶段恢复流程，不是一键全新服务器恢复。

## 验收

开发阶段的新版本不兼容旧上传客户端。前后端、数据库必须一起更新，不能混跑旧后端。顺序为：停止旧应用 → 备份数据库与文件 → `--migrate-database` → `--convert-file-blobs` → 启动。`maintain-iis.ps1 -MigrateDatabase` 会在迁移后自动执行转换。

文件内容转换是一次性维护命令，不在启动时执行：逐个复制并校验现存文件会远超 IIS 进程内托管默认的 `startupTimeLimit`（120 秒），放在启动流程里会被反复杀死重启。命令可重复执行，已转换的行会跳过；首次转换需预留与现存文件等量的磁盘空间。缺失或损坏的文件会让命令失败并报告文件 ID，修复后重跑即可。普通启动只做校验：仍有未转换的文件时拒绝启动，并提示运行该命令。

转换会保留原物理文件。确认业务验收通过、备份可用后，可以在停站状态下执行 `dotnet Yf.Api.dll --convert-file-blobs --remove-legacy-content`：它先完成（或确认）转换，再删除 `files/`、`copy-jobs/` 下不再被任何文件记录引用的旧文件；不会跟随符号链接或目录联接，也不会动 `blobs/`、留言图片和临时上传目录。输出 JSON 中报告转换数、删除文件数和字节数。

静态资源随前端构建生成 `.br/.gz`，发布包根的 `precompressed-assets.json` 用于验包，不应放在 `wwwroot`。必须整体替换发布目录，避免原资源与压缩版本不一致。API 不使用响应压缩。身份缓存依赖数据库九个安全表触发器和内部修订行；不要手工删除这些结构。触发器对部署的额外要求：

- 执行迁移的数据库账号需要 `TRIGGER` 权限。MySQL 开启二进制日志（`log_bin`）时，创建触发器还需要 `SUPER` 权限，或由 DBA 设置 `log_bin_trust_function_creators=1`，否则迁移会在目标服务器上失败。首次部署前在目标库确认。
- `mysqldump` 备份中的触发器、存储过程、事件和视图带有 `DEFINER=<账号>@<主机>`。`maintain-iis.ps1 -Action Restore` 导入时自动去掉这一项（备份文件本身不改，清单校验不受影响），这些对象归恢复配置中的数据库账号所有，不要求原账号存在。恢复账号仍需上一条所述的 `TRIGGER` 权限和二进制日志设置。**手工**导入 `database.sql` 或页面定时备份的文件时没有这一步，须先建立同名账号或自行去掉 `DEFINER`。
- 修订号只有一行：登录、刷新、注销及用户、供应商写入都会在同一事务中更新它，这些写入在该行上串行。这是有意取舍；若出现登录高峰排队，先检查长事务。

- 检查 `https://实际主机名/health` 返回 `status=ok, db=up, storage=up`。
- 打开根页面，首次改密后检查菜单、权限、项目流程与资料确认，以及真实 PDF 预览和下载。
- 从项目详情提交一次复制，确认 `POST /api/v1/projects/{id}/copy` 返回 202，复制任务列表（`GET /api/v1/project-copy-jobs`）显示文件/字节进度；回收应用池后确认未完成任务从持久队列恢复，成功任务可进入目标项目。同一 `idempotencyKey` 重试必须指向同一任务。
- 配置 SMTP 后检查管理员邮件状态与实际收件；后台邮件有持久队列、认领租约和重试。发送采用至少一次语义，极端断电可能重复，不能当作严格一次投递。
- 应用池使用 `maxProcesses=1`、AlwaysRunning、无空闲退出、无定时回收和站点预加载；同时核对同一业务环境没有第二个 API 副本。仍需监控应用池、数据库、磁盘和邮件失败。
- 每次备份、升级或恢复后检查受保护备份的清单和日志；升级/恢复还要完成浏览器业务验收。若执行过数据库迁移，回退必须按该版本的数据库备份计划成套处理。

应用只公开 `wwwroot` 静态资源，配置、DLL 和数据库不作为静态文件暴露。部署脚本在开发阶段只做语法与包检查；当前开发机没有创建或操作真实 IIS 站点，仅可读取 Microsoft.Web.Administration 默认配置。开发机的构建/隔离测试不能证明目标服务器的 IIS 站点、专属应用池、证书、网络或 SMTP 已验收。
SMTP 密码说明：SMTP 密码保存在数据库中，并使用 `JwtSecret` 派生的应用密钥加密。轮换 JWT 密钥后，已有 SMTP 密码会被标记为需要重新配置；轮换后请在系统参数页面重新保存 SMTP 凭据。
