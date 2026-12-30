# 项目踩坑记录

## 删组件时把唯一的 CSS import 一起删掉，页面整块没有样式（2026-12-29）

- 现象：对接联络表（内部「厂商与账号」和厂商门户）没有边框、底色和页签样式，按钮是浏览器原生外观；类型检查、lint、单元测试和构建全部通过。
- 根因：`ContactSheet.css` 只在旧组件 `ContactSheetTable.tsx` 里 import，仍在使用的 `ContactSheetSides.tsx` 靠它顺带加载；`46057ddf`（#195）删掉旧组件后，这份 CSS 不再进构建产物。
- 规避：组件用到哪份 CSS 就自己 import，不要依赖别的组件。`web/src/test/cssRegressions.test.ts` 会检查 `src` 下每个 CSS 至少有一处 import，但查不出“只剩别的页面在 import”的情况。

## 日期框手动输入后直接点保存，存的还是旧日期（2026-12-29）

- 现象：在日期框里输入新日期，不按 Enter、不点日历，直接点弹窗的「保存」，提示已保存，数据却没变。外发工令的编辑弹窗和项目表单的「需求完成时间」都在真实浏览器里复现过。
- 根因：Arco `DatePicker` 只在点选日历或按 Enter 时触发 `onChange`；点到别处会关闭面板，并丢弃未确认的输入。
- 修复：共用的 `SmartDatePicker` 在键入成完整有效且可选的日期（`YYYY-MM-DD`）时立即提交，表单直接用它即可，不要再各自包一层。
- 规避：`onChange` 会“立即应用并关闭”的地方（表头筛选 `ItemHeaderFilter.tsx`）要传 `commitTyped={false}`，仍按 Enter 生效，否则只改到一半就被应用。
- 仍有的限制：没输完整或没补零的日期（如 `2026-1-5`）直接保存时仍会被 Arco 丢弃，恢复成原日期；`SmartRangePicker` 没有这项处理，目前只用于筛选，用到表单前要先补。

## 下拉框打开后一直点不动：React 18 在 transition 渲染中丢失类组件的更新（2026-12-25）

- 现象：Arco `Select` 等弹层已显示，但外层停在 `pointer-events: none` 和 `slideDynamicOrigin-appear-active`，点击落到后面的页面上，一直不恢复（CI `business-controls` 的「对象类型」等满 30 秒失败）。偶发，机器慢时更容易出现，但不降速也能复现。
- 根因：React Router 7 默认把每次导航放进 `startTransition`，渲染会分片让出主线程。弹层动画的 200 ms 定时器若在间隙里 `setState`，而同一次渲染随后又处理到该组件，React 18.3.1 的 `processUpdateQueue` 只在队列原本非空时登记插入的更新，车道丢失：更新还在队列里，`root.pendingLanes` 却是 0，回调永远不执行。所有类组件都受影响，不只是弹层；React 19 已改写这部分。筛选条件写进网址的页面（`useUrlMirror`）每次选择都会导航，最容易撞上。
- 规避：路由统一经 `web/src/AppRouter.tsx`（`useTransitions={false}`），升级到 React 19 之前不要去掉。不要在含弹层的组件上用 `startTransition`、`useTransition`、`useDeferredValue`；确有需要时放进只负责显示的子组件（例：公告编辑器的 `ComposePreview`）。关掉 transition 后，新页面分包未到时会立即显示 Suspense 占位，所以布局的 `<Outlet />` 外要有自己的 `Suspense`，否则整个导航栏会跟着消失。
- 排查提示：用真实浏览器看 `root.pendingLanes` 与 fiber 的 `updateQueue.shared.pending`，前者为 0、后者非空就是这个问题。jsdom 里要复现，必须避开 `act`（Testing Library 的 `fireEvent` 也会包一层），并清掉残留的 `window.event`，见 `web/src/test/popupDuringNavigation.test.tsx`。

## 部署脚本自测在非管理员终端里跑不完（2026-12-24）

- 现象：`test-deploy-security.ps1` 停在 “storage and log directory ACL” 之后，报 `Access to the path … acl-directory is denied`；`test-maintenance.py` 在 Python 3.14 下一开始就报 `SeSecurityPrivilege`。
- 根因：用例把目录权限收紧为只有 SYSTEM、Administrators 和应用池身份，未提升的终端随即失去访问；Python 3.14 的临时目录自带受保护权限，未提升时不能再改。两者都与被测脚本无关。
- 规避：用管理员 Windows PowerShell 5.1 运行，或看 CI 的 `deploy-security`（每个 PR）与 `maintenance`（每周和手动）任务。失败留下的 `.artifacts/tests/tmp/yf-deploy-security-*` 用 `icacls <目录> /reset /T` 后即可删除。

## `maintain-iis.ps1 Restore` 部署的是备份里的旧程序（2026-12-24）

- 现象：只在应用代码里加恢复保护，用现有备份恢复时不起作用，旧程序启动后照样删掉恢复点之后的 ODM/OEMA 文件。
- 根因：恢复动作会把备份中的 `application/` 部署成新站点目录，真正启动的是备份时的版本；只有脚本是当前版本。
- 规避：凡是“恢复后首次启动”相关的保护，脚本（`deploy/maintenance-common.ps1`）里也要做。OEM 文件的保护口径在 `OemReconcileService.Isolation.cs` 与 `Move-YfRestoreOrphans` 各有一份，改一处必须改两处。

## 测试 SQL 裸写 `manual` 列名在 MySQL 8.4.9 上报语法错误（2026-12-24）

- 现象：`OemOutsourceViewTests`、`ConnectionLifecycleTests` 等手写的 `INSERT INTO outsource_customer_aliases(...,manual,...)` 在本机 MySQL 8.4.9 上报语法错误，在 CI 的 8.4 服务上通过过。
- 根因：较新的 8.4 小版本把 `manual` 当关键字解析（`information_schema.KEYWORDS` 仍显示非保留，不可据此判断）。应用代码经 EF 生成的 SQL 自动加反引号，不受影响。
- 规避：新写的手工 SQL 给 `` `manual` `` 加反引号；CI 升级 MySQL 版本后如出现同类报错，从这里查。

## 外发记录的「已发送」是确认时写下的意图，不代表厂商收到（2026-12-23）

- 现象：外发邮件发送失败后记录回到「有变更待通知」，但应用重启或关闭通知开关后又变成「已发送」；「回退到上次发送」同样会把它改成已发送。
- 根因：`last_sent_snapshot` / `notified_vendor_id` 在确认发送时就写入，失败时只改回 `send_status`。凡是“当前值与快照一致就算已发送”的判断，对失败邮件都成立。
- 规避：任何把记录从待通知改回已发送的新路径，都要先排除 `OutsourceMailWorker.UndeliveredItems`（最新通知失败且之后没按「无需通知」处理过）。

## 草稿里移除的 ODM/OEMA 附件仍保留数据行（2026-12-23）

- 现象：发送前移除的附件仍出现在外发工令「档案」列，厂商能看到文件名。
- 根因：移除是软删除（`purge_reason = FILE_REMOVED`，行留作审计），直接查 `oem_transfer_files` 会把它带出来。
- 规避：面向使用者的清单和计数一律经 `OemTransferFiles.InManifests` / `Members` 查询；清理、对账这类要处理全部行的代码才直接查表。

## Arco Tooltip 包住会变成禁用的按钮，按钮会被重新挂载（2026-12-19）

- 现象：外发邮件记录页给「附件」按钮包上 `Tooltip` 后，`outsource-mail.test.tsx` 的「点击重新发送…」用例失败：先取到的附件按钮在重发期间断言 `toBeDisabled()` 不成立，页面上实际已经变灰。
- 根因：Arco `Trigger`（Tooltip/Popover 的底层）在子元素 `disabled` 时会额外包一层 `span` 才能接收鼠标事件；按钮在启用与禁用之间切换时，外层结构变化导致 React 重新挂载按钮，测试和任何保存了 DOM 引用的代码拿到的都是已卸载的旧节点。
- 规避：只给始终禁用（或始终启用）的按钮包 Tooltip，状态会来回切换的按钮不要包；需要提示时按条件渲染两种按钮（见 `OutsourceMailsPage.tsx` 的附件按钮）。

## `dotnet ef migrations add` 的产物与仓库格式不符；布尔列取反走不了索引等值（2026-12-19）

- 现象：在 Windows 上 `dotnet ef migrations add` 之后，`YfDbContextModelSnapshot.cs` 整个文件出现在 diff 里，并多出一个 `*.Designer.cs`。
- 根因：生成器按系统默认写 CRLF，迁移文件带 BOM；仓库近期的迁移是手写风格（无 Designer、`[DbContext]` + `[Migration]` 特性、文件级命名空间、LF 无 BOM），快照保留 BOM 但用 LF。
- 规避：生成后只取快照里新增的几行，把快照换回 LF（保留 BOM）；删掉 Designer，按 `20261219111849_AddRequirementStartAndTransferListing.cs` 的写法改写迁移；再跑 `dotnet ef migrations has-pending-model-changes`（可用不可连接的 `YF_EF_DESIGN_CONNECTION`，它不连库）确认快照与模型一致。离线看 DDL 用 `dotnet ef migrations script <前一个> <新迁移>`。
- 另：Pomelo 把 `!x.Flag` 翻译成 `NOT (flag)`，不是可用于索引前缀查找的等值条件；要命中以布尔列开头的复合索引，写成 `x.Flag == 变量`（翻译为 `flag = @p`）。用 `ToQueryString()` 在无库测试里固定 SQL 形状（`LargeHistoryQueryShapeTests`）。

## 联络表一次保存里删部门返回 500：ExecuteDelete 后的子行仍被追踪（2026-12-17）

- 现象：`POST /outsource/contacts/vendors/{id}/save` 的步骤里有 `deleteDepartment`（或先改格子再 `deleteColumn`）时返回 500，日志是 `DbUpdateConcurrencyException`（预期影响 1 行，实际 0 行）。单项删除接口没有这个问题。
- 根因：批量保存开头用 `FOR UPDATE` 锁住并追踪了整张表的行，前面的步骤还会追踪格子。删部门时行、列、格子先用 `ExecuteDelete` 删掉，但这些实体仍在追踪里；随后 `Remove(department)` 让 EF 对追踪中的子行级联再发 DELETE，影响 0 行就报并发异常。
- 修复：在 EF `Remove` 父实体之前，把已用 `ExecuteDelete` 删掉的子实体从追踪里拿掉（`ForgetDeleted` / `ForgetCells`，`OutsourceContactService.Save.cs`）。
- 规避：同一个 DbContext 里先 `ExecuteDelete` 子表、再 `Remove` 父实体时，先 detach 已追踪的子实体；只在「上下文里没追踪子实体」的单项接口里测过的写法，放进多步事务前要重新验证。

## 带版本指纹保存角色授权返回 500：同一主键先追踪读取再删除重插（2026-12-14）

- 现象：`PUT /admin/roles/{id}/authorization` 带 `expectedAuthorizationVersion` 保存时返回 500（`RolePermission … cannot be tracked`）；后端单测、HTTP 合约都过，浏览器 `management` 步骤的“分配权限保存”才暴露。
- 根因：版本比对先用被追踪的查询读出该角色的 `role_permissions`，随后 `ExecuteDelete` 加 `AddRange` 写回同一批主键，EF 判定为同一实体被两次追踪。账号侧读 `user_roles` 同理。
- 规避：只为比对而读的行一律 `AsNoTracking()`（`RoleService.SetAuthorizationAsync`、`UserService.UpdateAsync`）；回归用例 `AuthorizationAtomicityTests.RoleSaveWithTheCurrentVersionRewritesTheSamePermissionRows` 用当前版本保存同一批权限。新增“读后整体重写”的授权路径时，用带当前版本的成功保存走一遍，只测冲突分支发现不了。

## 迁移回填测试要自己补“旧站已有的权限行”（2026-12-14）

- 现象：在迁移前一版本造角色并升到最新，新权限的回填结果为空，断言看起来像迁移没复制。
- 根因：权限目录由应用启动时种子写入，不是迁移写入；停在迁移前一版本的空库里没有来源权限行，回填的 `INSERT … SELECT` 自然什么也不选。
- 规避：测升级回填时先按旧站真实状态插入来源权限行，再造角色与个人覆写（见 `MigrationRoundTripTests.SplitManagementActionsCopiesRoleGrantsAndPersonalOverridesFromTheOriginalAction`）。迁移里的回填 SQL 对空库“通过”不代表对有数据的库正确。

## 厂商回传的传递单详情页偶发一直停在“处理中”（2026-12-14 发现，2026-12-29 查清）

- 现象：浏览器 `oem` 步骤在 `sendInbound` 等 90 秒看不到“已发送”，页面上传递单是“处理中”、文件却显示可用，API 日志没有错误；本机与 CI 都偶发。真实用户也会遇到，手动刷新页面就恢复。
- 根因：厂商回传的文件变为可用与传递单变为 RELEASED 在同一个事务提交，但详情接口（`OemTransferReader.DetailAsync`）不开事务，先读传递单、后读文件；发布刚好在两次读取之间提交时，返回“SEALED + 文件 AVAILABLE”。详情页原来只在文件还没处理完时轮询，拿到这个组合就不再刷新。
- 规避：厂商回传没有审批，SEALED 只是过渡状态，`TransferDetailPage.tsx` 在它离开 SEALED 前一直轮询。以后写轮询条件，要看“最终状态是否已到”，不要用同一响应里另一张表的状态推断。步骤再失败时看报错末尾的 `server state`：RELEASED 说明是页面没刷新，SEALED 才是后台作业没推进（此前这段诊断用了已关闭的管理员页面，只会输出 `unavailable`，已改正）。

## 本地 npm 改过的 lockfile 会在 CI 的 `npm ci` 报缺项（2026-12-07）

- 现象：本地升级依赖后 `npm ci --dry-run`、构建和全部测试都通过，PR 的 CI 却在 `npm-ci` 一步失败：`Missing: @floating-ui/dom@1.8.0 from lock file`，web-check、web-tests、browser-e2e 全部连带失败。
- 根因：`@floating-ui/dom` 只被可选依赖 `@tiptap/extension-bubble-menu` 引用。本地 npm 11.6.2 重算 lockfile 时把它的条目悄悄删掉，而 CI 的 npm 11.19.1 对这种缺项是硬错误，本地 npm 却不报。
- 规避：改过 `web/package-lock.json`（`npm install`／`npm update`）后，提交前用 CI 同版本校验：`npx --yes npm@11.19.1 ci --dry-run`（版本以 CI 日志里的 `npm:` 行为准）；报缺项时从 `main` 的 lockfile 把该条目原样补回，不要整份重新生成。升级时用 `npm install <包>@<版本>` 逐个装，不要 `npm update`（它会重算整棵树，一次多出上百行无关改动）。`package.json` 里 `yfDependencyPolicy` 的数组被 npm 改成多行时手动还原，避免无关 diff。

## 本地数据库测试会留下 `yf_t_*` 临时库并大量写盘（2026-11-18，2026-11-19 更新）

- 现象：本地 MySQL 里累积了几十个 `yf_t_<guid>` 库；测试期间 SSD 持续写入约 2 TB/天。
- 根因：每个 DB 用例都新建一个临时库并重放全部 EF 迁移，几十次表重建乘以用例数；运行被中断（脚本按错误终止、超时、手动停止）时，未跑完的用例来不及删库。
- 现状：`TestSchemaTemplate` 让每个测试进程只迁移一次模板库 `yf_tpl_*`，各用例从模板复制表、数据和 trigger；`TestSchemaTemplateTests` 保证复制结果与真实迁移一致。只有测初始化／迁移本身的用例（`SchemaDatabaseScope.InitializeWithMigrationsAsync`、迁移测试）仍重放迁移。新增需要已初始化库的 helper 时调用 `TestSchemaTemplate.InitializeEmptyAsync`，不要直接调 `SchemaBootstrap.InitializeEmptyAsync`。
- 规避：本地只用 `--filter` 跑相关用例，先编译再 `--no-build`，不要整批反复重跑；完整回归交给 PR 的 CI。包装脚本调用 `dotnet test` 时不要设 `$ErrorActionPreference='Stop'`，否则第一条 stderr 就中断整轮、留下临时库。测试结束后清理残留：无活动连接且超过 1 小时未写入的 `yf_t_<32位hex>`、`yf_test_dotnet_files_<32位hex>` 直接 `DROP` 并回报数量；`yf_tpl_*` 由下一次测试进程按锁自动清理。

## 在云测试服务器上跑全量测试会有 2 个启动并发用例超时（2026-11-19，2026-12-14 复验）

- 现象：`YF_TEST_DATABASE_URL` 指向云服务器 MySQL（经 SSH 隧道 `127.0.0.1:13306`，2 核 2G）时，全量 1066 个用例只有 `SchemaShapeTests.FirstStartupInitializesMissingOrEmptyDatabaseOnce`（`createDatabase` 为 true／false 各一）失败，约 32 秒报 `Command Timeout expired`，单独重跑稳定复现；其余通过，全量约 43 分钟。
- 根因：两个并发启动争同一个 `GET_LOCK`，后到者等锁 60 秒，但 MySqlConnector 默认命令超时 30 秒；云端整套迁移耗时远超 30 秒（模板库首次迁移约 2 分 13 秒），先到者没跑完就被打断。是环境耗时差异，不是业务缺陷。
- 2026-12-14 复验：仍是这两个用例超时，未改动的 `main` 上同样失败。整套单进程跑会超过 60 分钟，按 CI 的 10 个分片（`python scripts/test-shards.py filter --shard i --shards 10`）分别跑、各出一份 TRX 更稳。
- 规避：云端验证时把这两个用例视为已知环境失败，其余结果有效；要让它们在云端通过，需在用例里把命令超时调到大于迁移耗时，或把测试放到服务器本机跑。在 `server_dotnet/` 目录执行 `dotnet test`，否则 `global.json` 不生效，会换成 .NET 10 SDK 并报 VSTest 不再支持。

## 授权保存必须一次请求、一个事务（2026-11-18）

- 现象：角色抽屉与用户编辑框各自把"数据范围"和"权限/资料"拆成两次 PUT；第二步被拒绝时第一步已落库，出现"只生效一半"，旧页面还可能把别人刚撤销的授权写回去。
- 根因：把范围当成独立资源分笔提交，且前端按打开时的快照整份提交。
- 规避：角色用 `PUT /admin/roles/{id}/authorization`（`permissionIds`/`scopes` 任一为 null 表示不改），用户把 `scopes` 并入 `PUT /admin/users/{id}`；前端只发送实际变化的业务域，并在写前复核服务端当前值。

## 权限拆分的回填只能按旧接口的真实能力（2026-11-18）

- 现象：给"只有菜单码"的角色（`org:user`、`supplier:list`、`rbac:role`）或只有 `oem:transfer_view` 的角色回填读取码后，升级当天这些角色获得了原本没有的能力：用户/供应商/角色列表可读，OEM 厂商联系人邮箱与共享账号可读。
- 根因：把菜单码、相邻动作码当成旧读能力的证据；旧读接口实际检查的是 `user:manage`/`supplier:manage|account`/`role:manage`/`oem:company_manage|account_manage`。
- 规避：回填来源只取旧接口真正检查的码；新读码默认不回填（`oem:directory_view` 尤其只显式授予）。新增读码时逐个域核对"旧接口是否允许"，并给夹具角色显式补 `role_data_scopes`。

## 数据范围是授权，不是显示项（2026-11-18）

- 现象：只修了"用户覆盖"的委派上限，仍有三个入口能扩大范围：分配/更换角色（目标角色默认 ALL）、清空角色默认（成员是组织主管则回退 ORG）、旧表单整份回写（把他人已收窄的范围改回 ALL）。
- 根因：范围被当成角色/用户的附属数据，写入路径各自实现；前端按表单快照整体提交。
- 规避：任何"授予"路径都按**写入后的有效范围**校验（`ScopeWithRoleAsync`、清空回退、`CanGrant`）；前端只提交改过的业务域并在写前复核；角色保存先写范围再写权限。

## 权限迁移不要写死权限 ID（2026-11-18）

- 现象：`AddDataScopesAndCrudPermissions` 用 `INSERT INTO permissions(id,...)` 插入 224–230；在升级库上可能主键冲突，`--migrate-database` 失败，站点无法启动。
- 根因：早期权限迁移一律按 code 插入、让 MySQL 自增分配 ID，升级库的自增游标可能已经越过这些固定值；固定 ID 只属于全新库的 `BootstrapSeedCatalog`。
- 规避：新增权限统一写 `INSERT INTO permissions(code,name,type,parent_id,sort_no)` 并用 `NOT EXISTS` 判重；上线前在备份库上实跑一次迁移。迁移的 `Down` 会连表删掉已配置的数据范围，回滚后要重新配置。

## 数据范围必须覆盖所有"展示另一个项目"的读路径（2026-11-18）

- 现象：项目列表和详情已按数据范围过滤，复制履历里仍显示范围外关联项目的名称、供应商和负责人；只有 `user:view` 的账号还能点开一个必然 403 的用户编辑框。
- 根因：`ProjectCopyService.HistoryAsync` 用 `current.IsInternal` 判断关联项目可见性（引入数据范围后"内部账号"不再等于"能看"）；前端入口只按"能否进入页面"渲染。
- 规避：任何展示另一个项目的位置都走 `ProjectAccessService`（复制履历、文件映射、实时受众同源）；新增项目读接口先确认它用 `VisibleQueryAsync` 或 `RequireViewForValidatedActorAsync`。管理页的编辑/数据范围入口按 `user:manage` 渲染，别只按"页面可见"。

## 服务端分页表格的筛选必须走服务端（2026-11-17）

- 现象：给 `FileTable` 加"文件类型"下拉后，筛选只作用于当前这 10 条，分页器仍显示未筛选的总数，第 2 页起可能整页空白；空表与"N 条"并存。
- 根因：列表是 `GET /projects/{id}/files?page=&pageSize=` 的服务端分页，`data.list` 只是一页；前端 `filter` 得到的结果集与 `data.total` 不是同一个东西。
- 规避：`FileService.ListAsync` 增加 `ext`（逗号分隔扩展名，大小写不敏感）查询参数，筛选和总数在同一条 SQL 里；前端只把类别映射成 `ext` 并重置 `page`，不再本地过滤。给任何服务端分页表格加筛选时，先确认后端支持该维度。

## Arco 组织树搜索默认匹配编号（2026-11-11）

- `TreeSelect showSearch` 默认按节点的 `value/key` 搜索，选项值是组织编号时按中文名称搜不到。需提供 `filterTreeNode` 按 `node.props.title` 匹配，编号仍作为选中值。

## Arco Layout 不渲染 Sider 时退回纵向排列；导航与路由守卫规则只留一份（2026-11-11）

- 现象：没有协作菜单的账号（如只有 ODM/OEMA 权限）登录后，左侧业务切换栏变成顶部一条短条；此前菜单、业务入口、首页落点和路由守卫各写一份权限判断，出现过“菜单可见但进入是 403”或“仿真协作入口不该出现却出现”。
- 根因：Arco `Layout` 只在渲染了 `Sider` 时才横向排列子元素，侧栏按权限隐藏后自动变成纵向；权限规则分散在多处，改一处漏一处。
- 规避：主布局显式横排（`.layout-main.arco-layout { flex-direction: row }`）。协作页面的菜单可见、首页落点和 `App.tsx` 路由守卫都从 `web/src/layouts/navigation.ts` 的 `COLLABORATION_PAGES` 读取（守卫用 `pageGuard(code)`，组织架构主管特例用 `canManageLeaders`）；新增页面只在这里登记，`module-navigation.test.tsx` 会校验两边一致。

## 空 ODM/OEMA 厂商被最后账号保护拦住（2026-11-06）

- 现象：厂商没有传递单，但删最后一个账号提示必须保留启用账号；删厂商又要求先删账号。仅测试登录或改密也会被审计历史判断挡住。
- 根因：把业务厂商的账号保护无条件应用到初始化目录，并把认证日志当成业务引用。
- 列表只展示当前人可见的传递单，即使管理员也看不到他人的草稿。诊断时按目标账号实际所属厂商核对草稿、已废弃记录及其业务引用。
- 修复：只含未发送空草稿的启用厂商可以删除最后账号。账号删除只清理其创建或关闭的空草稿，厂商删除再清理所属的其余空草稿。文件行（包括已移除）、上传会话、审批、通知或已发送记录继续触发历史保护，清理失败不落部分变更。认证和草稿操作审计保留。隔离 HTTP 用例见 `OemDirectoryVisibilityTests`。

## 后端全量测试偶发超时（2026-11-08）

- 现象：`dotnet test .\tests\Yf.Api.Tests.csproj` 全量跑时随机几个数据库测试失败（如 `LoginThrottleTests`、`RobotPartAuthorizationTests`、`OemDeliveryClockSkewTests`），单独重跑全部通过。
- 根因：每个测试新建库并跑全部 EF 迁移；xUnit 默认按 CPU 核数（本机 14）并行，MySQL 5.7 并发 DDL 互相拖慢，单测 10 秒的用例在全量里跑到 80 秒，逼近 90/120 秒的 `Timeout`。时钟偏差用例的 6 秒到期窗口还要覆盖发起下载的数据库操作，负载下会提前过期。
- 修复：`tests/xunit.runner.json` 设 `maxParallelThreads: 6`（排队的测试不计时，总时长不变约 23 分钟，最慢用例耗时占超时上限从 89% 降到 57%）；时钟偏差用例窗口放宽到 15 秒，文件加大到完整传输约 40 秒。
- 规避：不要靠提高单个 `Timeout` 掩盖；新增依赖真实时间窗口的用例，窗口要覆盖负载下的数据库往返。用 TRX（`--logger trx`）对比耗时与超时上限。

## 浏览器协作验收与复制任务单测的时序（2026-11-08）

- 协作验收中，留言输入框先于首批留言加载完成出现。此时按 Ctrl+Enter 会保留草稿，服务端收到 0 个 POST。`collaboration.cjs` 填写正文及所需签名后会等发送按钮启用，再按快捷键。另有受控加载用例检查草稿保留和请求数。
- `web/src/test/migrated/copy-jobs/ProjectManageActions.test.tsx` 曾在断言“排队中”之前收到模拟的“已完成”，造成偶发失败。用例现在先检查入队结果，再释放完成响应并检查进入副本的入口。修改轮询时应保留这两个阶段的独立断言。

## 浏览器用例里"只让第一次列表请求失败"会偶发超时（2026-12-25）

- 现象：`file-edges.cjs` 的"文件列表错误重试"偶发等不到"加载失败"（30 秒超时），截图里列表是正常的。
- 根因：用 `page.route(..., { times: 1 })` 只让刷新后的第一次请求返回 503；实时连接建立时 `FileTable` 会自己再拉一次，成功后立刻清掉错误状态。
- 做法：模拟加载失败时让路由持续返回 503，等这类请求停下来再 `unroute`，然后点"重试"。其他带实时刷新的列表同样适用。

## 浏览器用例报 waitForResponse 超时，实际是弹窗挡住了按钮（2026-12-24）

- 现象：`file-controls.cjs` 取消重试那一步报 `page.waitForResponse: Timeout`，看着像请求没发出。
- 根因：改动让取消失败后多弹一个确认框，"重试取消"被遮住点不到；先注册的 `waitForResponse` 比点击先超时，报错指向它而不是点击。
- 做法：改弹窗或确认流程时，除前端单测外也搜 `server_dotnet/scripts/browser/` 里同一流程的按钮名。
