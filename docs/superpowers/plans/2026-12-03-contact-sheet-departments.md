# 对接联络表部门与分侧 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 一家厂商的对接联络表按部门分页，总表把迅得和外包分成两张表，列可以增删，并能把这张表复制到其他厂商。

**Architecture:** 部门、列、行、格四张表。一行跨两侧。总表、迅得、外包是同一批行的三种看法。结构变更看部门版本，格子变更看行版本，仍用 `contact-sheets` 互斥锁。

**Tech Stack:** ASP.NET Core 8、EF Core 9、MySQL、React 18、现有 `ContactSheetTable` 与 xUnit。

**Spec:** `docs/superpowers/specs/2026-12-03-contact-sheet-departments-design.md`

## Global Constraints

- 第一排部门可增删改排序，只属于当前厂商；第二排只有总表、迅得、外包，不能新增。
- 总表两张表，间距 16px；迅得页只留左边，外包页只留右边。
- 新加的列一律是窗口格。项目列在迅得侧，不能删。
- 不建「内部备注」列，旧文字不展示、不导出。
- 窗口格由内部人员填写。门户只能写外包侧淡黄说明和 `vendorProject` 格。
- 复制从当前厂商推到多家；整份替换，或只补没有的同名部门。外包侧人员、备注、厂商项目名的内容不带走。一家失败则整次失败。
- 每家最多 20 个部门、每侧最多 20 列、所有部门的行合计最多 200。超出返回 400。
- 读 `outsource:view`，写 `outsource:contact_manage`。冲突 409/40903。
- 新部门使用标准列，不复制当前部门已改过的列名。

## Review Focus

- 旧行里的内部备注有文字：迁移后页面、内部导出、门户导出都没有这一列。测在 Task 1。
- 电控把「窗口」改成「对接人」后再新增「机构」：机构的列名仍是「窗口」，电控不变。测在 Task 4。
- 复制「只补没有的部门」时，对方同名部门的列名和外包侧人员保持原样。测在 Task 6。
- 勾选两家复制，第二家违反 200 行上限：两家都不变。测在 Task 6。
- 门户对新建的窗口格发保存：403，格子不变。测在 Task 8。

---

### Task 1: 部门、列、格的表和旧数据迁移

**Files:**
- Create: `server_dotnet/Yf.Api/Infrastructure/Migrations/<timestamp>_AddContactSheetDepartments.cs`
- Modify: `server_dotnet/Yf.Api/Infrastructure/Entities/OutsourceContactEntities.cs`
- Modify: `server_dotnet/tests/SchemaShapeTests.cs` 的 `ExpectedMigrations`
- Modify: `server_dotnet/tests/MigrationRoundTripTests.cs` 的 `Latest`
- Test: `server_dotnet/tests/OutsourceVendorContactSheetTests.cs`

**Interfaces:**
- Consumes: 现有 `outsource_vendor_contact_sheets` 与 `outsource_vendor_contact_rows`
- Produces: 表 `outsource_contact_departments`（`vendor_id`、`name`、`sort_no`、`internal_title`、`vendor_title`、`header_note`、`vendor_header_note`、`version`）、`outsource_contact_columns`（`department_id`、`side` 为 `INTERNAL` 或 `VENDOR`、`name`、`kind` 为 `project|people|text|vendorProject`、`sort_no`）、行表增加 `department_id` 并去掉固定文字列、`outsource_contact_cells`（`row_id`、`column_id`、`text`、`merge_up`）

- [ ] **Step 1: Write the failing test**

在 `OutsourceVendorContactSheetTests` 增加：已有一行含内部备注文字的厂商，迁移后只有部门「电控」；迅得侧列名依次为项目、窗口、主管、群聊名、串接工作；外包侧为厂商项目名、窗口、主管、备注；人员文字仍在对应格；没有任何列名叫「内部备注」。

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test .\tests\Yf.Api.Tests.csproj --filter FullyQualifiedName~OutsourceVendorContactSheetTests`
Expected: FAIL，新表或部门不存在。

- [ ] **Step 3: Add the migration and entities**

迁移把旧行归入「电控」，大标题为「迅得研发窗口」和「{厂商名}窗口」，两段说明进入电控。没有行也没有说明的厂商不插部门。`Down` 只在没有多部门、没有额外列时把标准列写回旧行；否则抛出，避免丢列。

- [ ] **Step 4: Run test to verify it passes**

同一条 `dotnet test`。并把新迁移名补进 `ExpectedMigrations` 和 `MigrationRoundTripTests.Latest`。

- [ ] **Step 5: Commit**

```bash
git add server_dotnet/Yf.Api/Infrastructure/Entities/OutsourceContactEntities.cs server_dotnet/Yf.Api/Infrastructure/Migrations server_dotnet/tests/SchemaShapeTests.cs server_dotnet/tests/MigrationRoundTripTests.cs server_dotnet/tests/OutsourceVendorContactSheetTests.cs
git commit -m "把联络表迁成按部门的列和格子"
```

### Task 2: 读取整张表

**Files:**
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceContactModels.cs`
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceContactService.cs`
- Test: `server_dotnet/tests/OutsourceVendorContactSheetTests.cs`

**Interfaces:**
- Consumes: Task 1 的四张表
- Produces: `OutsourceVendorSheetResponse` 含 `Departments[]`。每个部门含 `Id`、`Name`、`Version`、`InternalTitle`、`VendorTitle`、`HeaderNote`、`VendorHeaderNote`、`InternalColumns[]`、`VendorColumns[]`、`Rows[]`。列含 `Id`、`Name`、`Kind`、`SortNo`。行含 `Id`、`Version`、`Cells[]`（`ColumnId`、`Text`、`MergeUp`）。`GET /api/v1/outsource/contacts/vendors/{vendorId}/sheet` 返回它。

- [ ] **Step 1: Write the failing test**

空厂商第一次读取得到一个空的「电控」和标准列，没有数据行。已有电控的厂商再读不会再插一个电控。

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test .\tests\Yf.Api.Tests.csproj --filter FullyQualifiedName~OutsourceVendorContactSheetTests`
Expected: FAIL，响应仍是旧的平铺行。

- [ ] **Step 3: Implement `GetAsync` 返回 `OutsourceVendorSheetResponse`**

没有部门时在读请求的写事务里插入空电控和标准列。需要 `outsource:view`。

- [ ] **Step 4: Run test to verify it passes**

- [ ] **Step 5: Commit**

```bash
git commit -m "按部门返回联络表"
```

### Task 3: 部门的新增、改名、排序、删除

**Files:**
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceModule.cs`
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceContactService.cs`
- Test: `server_dotnet/tests/OutsourceVendorContactSheetTests.cs`

**Interfaces:**
- Consumes: `OutsourceVendorSheetResponse`
- Produces:
  - `POST /outsource/contacts/vendors/{vendorId}/departments` 体 `{ name, expectedSheetVersion }`，返回整张表
  - `PUT .../departments/{departmentId}` 体 `{ name, internalTitle, vendorTitle, headerNote, vendorHeaderNote, expectedVersion }`
  - `PUT .../departments/order` 体 `{ departmentIds }`
  - `DELETE .../departments/{departmentId}` 体 `{ expectedVersion }`

- [ ] **Step 1: Write the failing test**

新增「机构」得到标准列且没有行。电控已把窗口改名时，机构仍叫「窗口」。删除最后一个部门返回 400。删除有行的部门要先有确认字段 `confirm: true`，否则 400，确认后行消失。

- [ ] **Step 2: Run test to verify it fails**

- [ ] **Step 3: Implement the four routes**

都要 `outsource:contact_manage`、`contact-sheets` 锁和部门版本。超过 20 个部门返回 400。审计写出厂商、部门、动作。

- [ ] **Step 4: Run test to verify it passes**

- [ ] **Step 5: Commit**

```bash
git commit -m "联络表可以按厂商维护部门"
```

### Task 4: 列的新增、改名、移动、删除

**Files:**
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceModule.cs`
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceContactService.cs`
- Test: `server_dotnet/tests/OutsourceVendorContactSheetTests.cs`

**Interfaces:**
- Produces:
  - `POST .../departments/{departmentId}/columns` 体 `{ side, expectedVersion }`，新列 `kind=people`，名称「窗口」，重名加序号
  - `PUT .../columns/{columnId}` 体 `{ name, expectedVersion }`
  - `PUT .../departments/{departmentId}/columns/order` 体 `{ side, columnIds, expectedVersion }`
  - `DELETE .../columns/{columnId}` 体 `{ expectedVersion, confirm: true }`

- [ ] **Step 1: Write the failing test**

电控迅得侧新增列后是窗口格，机构的列不变，另一家厂商不变。删除项目列返回 400。每一侧第 21 列返回 400。删除文字列后该格不在响应里。

- [ ] **Step 2: Run test to verify it fails**

- [ ] **Step 3: Implement column routes**

改名、移动、删除都比较该列所属部门的版本，并写入审计，能看出厂商、部门和是增列还是删列。

- [ ] **Step 4: Run test to verify it passes**

- [ ] **Step 5: Commit**

```bash
git commit -m "联络表的列可以增删和改名"
```

### Task 5: 格子、说明和大标题

**Files:**
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceContactService.Cells.cs`
- Test: `server_dotnet/tests/OutsourceVendorContactSheetTests.cs`

**Interfaces:**
- Consumes: 列 `Id` 与行版本
- Produces: `POST .../cells` 的 `edits[]` 改为 `{ rowId, columnId, expectedVersion, text, merge }`。说明和大标题走 Task 3 的部门 `PUT`。新增行 `POST .../departments/{departmentId}/rows` 体 `{ project }`，两侧同时出现这一行。

- [ ] **Step 1: Write the failing test**

保存窗口格文字后按「姓名 / 电话： / 邮箱： / 微信：」存。过期的行版本返回 409/40903，文字不变。新增项目「BOM」在两侧都有这一行，外包侧人员为空。一家厂商第 201 行返回 400。

- [ ] **Step 2: Run test to verify it fails**

- [ ] **Step 3: Implement cell save and row create against `columnId`**

文字列相邻相同内容仍自动合并；窗口格只在 `merge: true` 时合并。人员格沿用现有解析。

- [ ] **Step 4: Run test to verify it passes**

- [ ] **Step 5: Commit**

```bash
git commit -m "联络表格子按列保存"
```

### Task 6: 复制到其他厂商

**Files:**
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceContactService.cs`
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceContactModels.cs`
- Test: `server_dotnet/tests/OutsourceVendorContactSheetTests.cs`

**Interfaces:**
- Produces: `POST /outsource/contacts/vendors/{vendorId}/copy-to` 体 `{ targetVendorIds, mode }`。`mode` 为 `replace` 或 `fillMissing`。返回 `{ copiedVendorIds }`。

- [ ] **Step 1: Write the failing test**

`fillMissing`：对方已有「电控」时，其列名和外包侧人员不变；没有的「机构」被补上，且外包侧人员为空。`replace`：对方部门被换成来源的部门，外包侧人员为空。两家目标里第二家会超过 200 行时，两家都保持复制前的行。

- [ ] **Step 2: Run test to verify it fails**

- [ ] **Step 3: Implement `CopyToAsync` in one transaction**

部门名去掉首尾空白后按原文比较。沿用 `contact-sheets` 锁。

- [ ] **Step 4: Run test to verify it passes**

- [ ] **Step 5: Commit**

```bash
git commit -m "联络表可以复制到其他厂商"
```

### Task 7: 导入和导出

**Files:**
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceSheetExport.cs`
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceContactService.Import.cs`
- Test: `server_dotnet/tests/OutsourceVendorContactSheetTests.cs`

**Interfaces:**
- Consumes: 部门与列
- Produces: 内部导出每个部门一张工作表。列顺序为迅得列、一列空白、外包列。第一行大标题，第二行列名，第三行 `表头说明：`。导入按工作表名找部门；已有同名部门整份替换，没有的部门用标准列建好再写入。表头对不上的列让该部门预览失败。

- [ ] **Step 1: Write the failing test**

两个部门导出两个工作表，内部备注不在其中。把电控表的一列表头改错后，预览该部门失败且不写库。导入新工作表「机构」后出现该部门。

- [ ] **Step 2: Run test to verify it fails**

- [ ] **Step 3: Implement workbook import and export**

工作表名截断到 31 并去掉 `\ / ? * [ ] :`。重名时在末尾加 `2`、`3`，仍不超过 31。

- [ ] **Step 4: Run test to verify it passes**

- [ ] **Step 5: Commit**

```bash
git commit -m "联络表按部门导入导出"
```

### Task 8: 厂商门户

**Files:**
- Modify: `server_dotnet/Yf.Api/Modules/Outsource/OutsourceContactVendorService.cs`
- Modify: `server_dotnet/Yf.Api/Modules/Oem/OemModule.cs`
- Test: `server_dotnet/tests/OutsourceVendorContactSheetTests.cs` 中已有的门户用例，或同文件新事实

**Interfaces:**
- Consumes: `OutsourceVendorSheetResponse` 的部门形状，门户响应去掉内部账号字段
- Produces: `GET /api/v1/oem/contacts` 返回同一套部门与三页所需数据。`PUT /oem/contacts/header-note` 写指定部门的外包侧说明。`PUT /oem/contacts/vendor-projects` 只写 `kind=vendorProject` 的格。对 `people` 列的写入没有路由；若请求把窗口格当作项目名保存，返回 400。厂商项目名列已删除时，`PUT vendor-projects` 返回 400，正文说明该列已不在。

- [ ] **Step 1: Write the failing test**

门户响应含电控的两侧列，不含名为内部备注的列。保存外包侧说明成功。厂商登录后调用内部的格子保存接口写窗口格，返回 403，文字不变。删除厂商项目名后，门户的项目名接口返回 400。

- [ ] **Step 2: Run test to verify it fails**

- [ ] **Step 3: Implement portal read and the two existing writes against departments**

门户导出含两侧可见列，项目格优先厂商项目名。

- [ ] **Step 4: Run test to verify it passes**

- [ ] **Step 5: Commit**

```bash
git commit -m "厂商门户按部门只改说明和项目名"
```

### Task 9: 页面

**Files:**
- Modify: `web/src/outsource/contactSheet/ContactSheetTable.tsx`
- Modify: `web/src/outsource/contactSheet/ContactSheetPanel.tsx`
- Modify: `web/src/outsource/contactSheet/ContactSheet.css`
- Modify: `web/src/outsource/contactSheet/sheetApi.ts`
- Modify: `web/src/oem/pages/PortalContactsPage.tsx`
- Test: `web/src/test/outsource/contact-sheet-panel.test.tsx`
- Test: `web/src/test/oem/portal-contacts.test.tsx`

**Interfaces:**
- Consumes: Task 2 到 Task 8 的响应
- Produces: 部门 Tab、其下总表/迅得/外包、两张间距 16px 的表、复制对话框（多选厂商，`replace` 与 `fillMissing`）

- [ ] **Step 1: Write the failing test**

面板渲染「电控」和「总表 / 迅得 / 外包」，第二排没有「新增」。总表有两张 `table`。点「迅得」后外包侧的「厂商项目名」不在文档里。新增列的按钮在表头末尾。

- [ ] **Step 2: Run test to verify it fails**

Run: `npx vitest run src/test/outsource/contact-sheet-panel.test.tsx src/test/oem/portal-contacts.test.tsx`
Expected: FAIL，仍是一张表。

- [ ] **Step 3: Render the two levels and keep the existing cell editor inside each table**

总表的粘贴只作用在事件发生的那一张表。门户沿用同一视图，窗口格不能进入编辑。

- [ ] **Step 4: Run test to verify it passes**

- [ ] **Step 5: Commit**

```bash
git commit -m "联络表按部门和两侧展示"
```

### Task 10: 契约和 OpenAPI

**Files:**
- Create: `server_dotnet/docs/对接联络表契约-2026-12-03.md`
- Modify: `docs/公司与供应商协作平台-需求文档.md` 里指向旧契约的链接
- Modify: `server_dotnet/tests/Contracts/api-v1.json`
- Modify: 生成的 `server_dotnet/tests/Contracts/openapi-v1.json` 与 `web/src/api/generated/api-types.ts`
- Test: `OpenApiContractTests` 与 `web/src/test/migrated/core/api-contracts.test.ts`

**Interfaces:**
- Consumes: Task 2 到 Task 8 的路由和响应类型

- [ ] **Step 1: Write the contract in the new dated file**

写明部门、三页、列种类、复制两种模式、门户可写范围、不迁移内部备注。旧的 `对接联络表契约-2026-12-02.md` 不改。

- [ ] **Step 2: Regenerate the OpenAPI snapshot and the web types**

Run: `$env:YF_UPDATE_OPENAPI=1; dotnet test .\tests\Yf.Api.Tests.csproj --filter OpenApiContractTests`
然后在 `web/` 执行 `npm run generate:api-types`。

- [ ] **Step 3: Run the contract test without the update flag**

Expected: PASS。

- [ ] **Step 4: Commit**

```bash
git commit -m "写下按部门分侧的联络表契约"
```
