// OEM business line, driven end to end through the real UI:
// admin creates an OEM vendor + account (/oem/admin/outsource-settings?tab=companies) → an internal sender submits a
// PDF against an open work order for that vendor → the section leader approves from the paged approval inbox → the vendor
// changes its first-login password in /oem-portal, previews (watermarked) and downloads the
// released file → the vendor sends a file back and the internal sender downloads it.
// File validation/promotion runs through the TestHost's opt-in OEM job loop
// (YF_TESTHOST_OEM_PROCESS=1 + App__OemStorageRoot set by test-browser.py).
const { chromium } = require('playwright');
const crypto = require('node:crypto');
const XLSX = require(process.env.YF_PROJECT_ROOT + '/web/node_modules/xlsx');
const {
  fs, assert, OUT, s, f, save, record, login, reserveLoginBudget, api, action, track, toolbarMenu,
} = require(process.env.YF_BROWSER_SUPPORT_DIR + '/ui-lib.cjs');

const sha = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
// 厂商详情分页签：对接联络表（默认）和账号与联络人；账号、联络人的操作要先切到后者。
const openAccountsTab = async page => { await page.getByRole('tab', { name: '账号与联络人', exact: true }).click(); };
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const marker = crypto.randomBytes(4).toString('hex');
// Test-only fixture credentials for a disposable database; never reused outside this run.
const password = () => 'Oem9!' + crypto.randomBytes(6).toString('base64url');
let browser;
let lastPage;

async function newPage(label) {
  const context = await browser.newContext({ viewport: { width: 1440, height: 1000 }, acceptDownloads: true });
  const page = await context.newPage();
  track(page, label);
  lastPage = page;
  return { context, page };
}

async function json(context, token, method, url, body, expected = 200) {
  return (await api(context, method, url, body, token, expected)).json();
}

const visibleModal = page => page.locator('.arco-modal:visible').last();

/** Repeats `probe` (which may reload the page) until it returns a truthy value. */
async function poll(label, probe, timeout = 90000) {
  const deadline = Date.now() + timeout;
  for (;;) {
    const value = await probe();
    if (value) return value;
    if (Date.now() > deadline) throw new Error(label + ' did not happen within ' + timeout / 1000 + 's');
    await sleep(1000);
  }
}

/** Internal first login: forced password change, then sign in with the new password. */
async function internalFirstLogin(page, user) {
  const first = await login(page, user.username, user.password);
  assert.equal(first.mustChangePassword, true);
  await page.waitForURL('**/change-password');
  await page.getByRole('textbox', { name: '原密码', exact: true }).fill(user.password);
  await page.getByRole('textbox', { name: '新密码', exact: true }).fill(user.changedPassword);
  await page.getByRole('textbox', { name: '确认新密码', exact: true }).fill(user.changedPassword);
  await page.getByRole('button', { name: '确认修改', exact: true }).click();
  await page.waitForURL('**/login');
  const result = await login(page, user.username, user.changedPassword);
  assert.equal(result.mustChangePassword, false);
  await page.waitForURL(url => !/\/(login|change-password)$/.test(url.pathname));
  return result;
}

async function portalLogin(page, username, secret) {
  await page.getByLabel('登录账号', { exact: true }).fill(username);
  await page.getByLabel('密码', { exact: true }).fill(secret);
  await reserveLoginBudget(username);
  const response = await action(page, '/oem/auth/login', 'POST',
    () => page.getByRole('button', { name: '登录', exact: true }).click());
  return response;
}

async function downloadRow(page, row, target) {
  const ready = page.waitForEvent('download');
  await row.getByRole('button', { name: '下载', exact: true }).click();
  const item = await ready;
  await item.saveAs(target);
  assert.equal(await item.failure(), null);
}

/** Opens a transfer detail and reloads until its attachment row offers a download. */
async function openReleasedFile(page, url, fileName) {
  await page.goto(s.base + url);
  return poll('download of ' + fileName, async () => {
    // Wait for the authenticated render before any reload: reloading while the boot-time
    // refresh is in flight would drop the rotated cookie and trip refresh-replay revocation.
    const row = page.getByRole('row').filter({ hasText: fileName });
    await row.waitFor();
    if (await row.getByRole('button', { name: '下载', exact: true }).isEnabled()) return row;
    await page.reload();
    return null;
  });
}

(async () => {
  try {
    browser = await require(process.env.YF_BROWSER_SUPPORT_DIR + '/shared-browser.cjs')(chromium);
    const outboundName = 'oem-outbound-' + marker + '.pdf';
    const inboundName = 'oem-inbound-' + marker + '.pdf';
    const outbound = OUT + '/' + outboundName;
    const inbound = OUT + '/' + inboundName;
    fs.copyFileSync(process.env.YF_PROJECT_ROOT + '/web/test/fixtures/pdf-compatibility.pdf', outbound);
    fs.writeFileSync(inbound, '%PDF-1.4\n% OEM inbound process sheet ' + marker + '\n%%EOF\n');
    const quietName = 'oem-inbound-quiet-' + marker + '.pdf';
    const quiet = OUT + '/' + quietName;
    fs.writeFileSync(quiet, '%PDF-1.4\n% OEM inbound sent while the release reminder is off ' + marker + '\n%%EOF\n');
    const companyName = 'UI ODM/OEMA厂商-' + marker;
    const workOrderNo = 'WO-' + marker;
    const customerName = '工令客户-' + marker;
    const vendor = { username: 'uioem_' + marker, password: password(), changedPassword: password() };

    // Admin session: OEM directory management happens in the UI; roles/org/users are harness fixtures.
    const admin = await newPage('oem-admin');
    const adminAuth = await login(admin.page, 'admin', s.adminPassword);
    await admin.page.waitForURL(s.base + '/');
    const adminToken = adminAuth.accessToken;
    const users = {};
    await record('ODM/OEMA 测试夹具：发送人/课别主管角色、组织课别与主管', async () => {
      const permissions = await json(admin.context, adminToken, 'GET', '/permissions');
      const ids = codes => codes.map(code => {
        const item = permissions.find(permission => permission.code === code);
        assert.ok(item, 'permission exists: ' + code);
        return item.id;
      });
      const role = async (name, codes) => {
        const created = await json(admin.context, adminToken, 'POST', '/admin/roles', { name: name + '-' + marker, description: 'ODM/OEMA 浏览器验收' });
        await api(admin.context, 'PUT', '/admin/roles/' + created.id + '/permissions', { permissionIds: ids(codes) }, adminToken);
        return created.id;
      };
      const senderRole = await role('ODM/OEMA发送人', [
        'oem:transfer_create', 'oem:transfer_view', 'oem:transfer_withdraw', 'oem:file_download', 'oem:receive',
      ]);
      const leaderRole = await role('ODM/OEMA课别主管', ['oem:flow_approve', 'oem:transfer_view']);
      const division = await json(admin.context, adminToken, 'POST', '/admin/departments', { name: 'ODM/OEMA事业部-' + marker, parentId: null, sortNo: 950 });
      const department = await json(admin.context, adminToken, 'POST', '/admin/departments', { name: 'ODM/OEMA部门-' + marker, parentId: division.id, sortNo: 951 });
      const section = await json(admin.context, adminToken, 'POST', '/admin/departments', { name: 'ODM/OEMA课别-' + marker, parentId: department.id, sortNo: 952 });
      for (const [key, realName, roleId] of [['sender', 'ODM/OEMA发送人', senderRole], ['leader', 'ODM/OEMA课别主管', leaderRole]]) {
        const initial = password();
        const created = await json(admin.context, adminToken, 'POST', '/admin/users', {
          employeeNo: 'oem_' + key + '_' + marker, password: initial, realName,
          email: key + '.' + marker + '@example.invalid', departmentId: section.id, roleId,
        });
        users[key] = { id: created.id, username: created.employeeNo, password: initial, changedPassword: password(), realName,
          email: key + '.' + marker + '@example.invalid' };
      }
      await api(admin.context, 'PUT', '/admin/departments/' + section.id + '/leader', { leaderUserId: users.leader.id }, adminToken);
      f.oem = { companyName, sectionId: section.id, users: Object.fromEntries(Object.entries(users).map(([key, user]) =>
        [key, { id: user.id, username: user.username, realName: user.realName, email: user.email }])) };
      save();
    });

    await record('管理员在外协管理设定的厂商与账号分页新增厂商和首次登录账号', async () => {
      const page = admin.page;
      await page.goto(s.base + '/oem/admin/outsource-settings?tab=companies');
      await page.getByRole('tab', { name: '厂商与账号', exact: true, selected: true }).waitFor();
      await page.getByRole('button', { name: '新增厂商', exact: true }).click();
      let modal = visibleModal(page);
      await modal.getByLabel('厂商名称', { exact: true }).fill(companyName);
      const company = await action(page, '/oem/companies', 'POST',
        () => modal.getByRole('button', { name: '确定', exact: true }).click());
      assert.equal(company.name, companyName);
      assert.equal(Object.hasOwn(company, 'contactName'), false, 'company profile must not store a primary contact');
      assert.equal(Object.hasOwn(company, 'contactEmail'), false, 'company profile must not store a primary email');
      assert.equal(Object.hasOwn(company, 'contactPhone'), false, 'company profile must not store a primary phone');
      f.oem.companyId = company.id;
      save();
      // 手动新增后直接在新厂商的弹窗中补联络人和首次登录账号。
      const setup = page.getByRole('dialog', { name: '账号与联络人 · ' + companyName, exact: true });
      const contacts = setup.getByRole('region', { name: '账号与联络人', exact: true });
      await contacts.waitFor();
      const contactRows = [];
      for (const index of [1, 2]) {
        await contacts.getByRole('button', { name: '新增联络人', exact: true }).click();
        modal = page.getByRole('dialog', { name: '新增联络人', exact: true });
        const name = `ODM/OEMA 联络人 ${index}-${marker}`;
        const email = `oem-contact-${index}-${marker}@vendor.invalid`;
        await modal.getByLabel('姓名', { exact: true }).fill(name);
        await modal.getByLabel('邮箱', { exact: true }).fill(email);
        const outsourceRecipient = modal.getByRole('checkbox', { name: '外协收件', exact: true });
        assert.equal(await outsourceRecipient.isChecked(), false, 'new contacts do not receive outsourcing mail by default');
        if (index === 2) {
          // Arco hides the native checkbox. Click its visible label as a user would.
          await modal.getByText('外协收件', { exact: true }).click();
          assert.equal(await outsourceRecipient.isChecked(), true);
        }
        const created = await action(page, `/oem/companies/${company.id}/contacts`, 'POST',
          () => modal.getByRole('button', { name: '确定', exact: true }).click());
        assert.equal(created.name, name);
        assert.equal(created.email, email);
        assert.equal(created.outsourceRecipient, index === 2);
        contactRows.push({ id: created.id, name, email });
      }
      f.oem.contacts = contactRows;
      save();
      await contacts.getByRole('row').filter({ hasText: contactRows[1].email }).waitFor();
      const accounts = contacts;
      const headers = await accounts.getByRole('row').first().innerText();
      assert.match(headers, /账号/);
      assert.match(headers, /姓名/);
      await accounts.getByRole('button', { name: '新增账号', exact: true }).click();
      modal = page.getByRole('dialog', { name: '新增账号', exact: true });
      await modal.getByLabel('账号', { exact: true }).fill(vendor.username);
      await modal.getByLabel('初始密码', { exact: true }).fill(vendor.password);
      const account = await action(page, '/oem/companies/' + company.id + '/accounts', 'POST',
        () => modal.getByRole('button', { name: '创建账号', exact: true }).click());
      assert.equal(account.employeeNo, vendor.username);
      assert.equal(account.status, 'ACTIVE');
      assert.equal(account.mustChangePassword, true);
      assert.equal(account.lastLoginAt, null);
      const accountRow = accounts.getByRole('row').filter({ hasText: vendor.username });
      await accountRow.waitFor();
      assert.doesNotMatch(await accountRow.innerText(), /姓名|邮箱|待改密/);
      await page.screenshot({ path: OUT + '/oem-admin-vendor-account.png', fullPage: true });
      await page.reload();
      await page.locator('.oem-vendor-item').filter({ hasText: companyName }).waitFor();
      await openAccountsTab(page);
      await page.locator('section[aria-label="账号与联络人"]').getByRole('button', { name: '新增账号', exact: true }).waitFor();
    });

    await record('ODM/OEMA 账号与联络人 Excel 导入重复厂商绑定、密码不导出且多联络人可导出', async () => {
      const page = admin.page;
      const companyId = f.oem.companyId;
      const workbook = (headers, values) => {
        const book = XLSX.utils.book_new();
        XLSX.utils.book_append_sheet(book, XLSX.utils.aoa_to_sheet([headers, values]), '数据');
        return XLSX.write(book, { type: 'buffer', bookType: 'xlsx' });
      };
      const upload = async (page, buttonName, title, fileName, headers, values) => {
        await toolbarMenu(page, buttonName);
        const modal = visibleModal(page);
        await modal.getByText(title, { exact: true }).waitFor();
        const templateReady = page.waitForEvent('download');
        await modal.getByRole('button', { name: '下载模板', exact: true }).click();
        const templateDownload = await templateReady;
        assert.equal(await templateDownload.failure(), null);
        const templatePath = OUT + '/template-' + fileName;
        await templateDownload.saveAs(templatePath);
        const templateBook = XLSX.read(fs.readFileSync(templatePath), { type: 'buffer' });
        const example = buttonName === '导入账号'
          ? ['示例厂商', 'demo001', 'T7!kmQ4n']
          : ['示例厂商', '示例联络人', 'example@example.com', '1'];
        assert.deepEqual(XLSX.utils.sheet_to_json(templateBook.Sheets.数据, { header: 1 }), [headers, example],
          'ODM/OEM template fields must match the import contract');
        await modal.getByLabel('选择 Excel 文件', { exact: true }).setInputFiles({
          name: fileName,
          mimeType: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
          buffer: workbook(headers, values),
        });
        return modal;
      };

      const shortAccount = 'oem_short_' + marker;
      let modal = await upload(page, '导入账号', '导入 ODM/OEMA 厂商账号', 'oem-short-password.xlsx',
        ['厂商名称', '账号', '初始密码'], [companyName, shortAccount, 'Ab1!']);
      await modal.getByRole('row').filter({ hasText: shortAccount }).getByText('有错误', { exact: true }).waitFor();
      assert.equal(await modal.getByRole('button', { name: '确认导入', exact: true }).isDisabled(), true,
        'four-character initial passwords must be rejected before import');
      await modal.getByRole('button', { name: '关闭', exact: true }).click();

      const importedAccount = { employeeNo: 'oem_import_' + marker, password: 'T3st#A9q' };
      modal = await upload(page, '导入账号', '导入 ODM/OEMA 厂商账号', 'oem-accounts.xlsx',
        ['厂商名称', '账号', '初始密码'], [companyName, importedAccount.employeeNo, importedAccount.password]);
      await modal.getByRole('row').filter({ hasText: importedAccount.employeeNo }).getByText('待导入', { exact: true }).waitFor();
      await modal.getByRole('button', { name: '确认导入', exact: true }).click();
      await modal.getByRole('button', { name: '确认导入', exact: true }).waitFor({ state: 'hidden' }); // the dialog closes itself when no row failed
      const accounts = await json(admin.context, adminToken, 'GET', `/oem/companies/${companyId}/accounts`);
      const savedAccount = accounts.find(item => item.employeeNo === importedAccount.employeeNo);
      assert(savedAccount);
      assert.equal(savedAccount.status, 'ACTIVE');
      assert.equal(savedAccount.mustChangePassword, true);
      assert.equal(savedAccount.lastLoginAt, null);

      const importedContact = { name: 'Excel 联络人-' + marker, email: 'excel-oem-' + marker + '@vendor.invalid' };
      modal = await upload(page, '导入联络人', '导入 ODM/OEMA 厂商联络人', 'oem-contacts.xlsx',
        ['厂商名称', '联络人姓名', '邮箱', '排序'], [companyName, importedContact.name, importedContact.email, '3']);
      await modal.getByRole('row').filter({ hasText: importedContact.email }).getByText('待导入', { exact: true }).waitFor();
      await modal.getByRole('button', { name: '确认导入', exact: true }).click();
      await modal.getByRole('button', { name: '确认导入', exact: true }).waitFor({ state: 'hidden' }); // the dialog closes itself when no row failed
      const contacts = await json(admin.context, adminToken, 'GET', `/oem/companies/${companyId}/contacts`);
      assert.equal(contacts.length, 3);
      assert(contacts.some(item => item.name === importedContact.name && item.email === importedContact.email));

      const exportAndRead = async buttonName => {
        const ready = page.waitForEvent('download');
        await toolbarMenu(page, buttonName);
        const file = await ready;
        assert.equal(await file.failure(), null);
        const target = OUT + '/browser-' + buttonName + '.xlsx';
        await file.saveAs(target);
        const bytes = fs.readFileSync(target);
        return XLSX.read(bytes, { type: 'buffer' });
      };
      const accountBook = await exportAndRead('导出账号');
      const accountRows = XLSX.utils.sheet_to_json(accountBook.Sheets.数据, { header: 1 });
      assert.deepEqual(accountRows[0], ['厂商名称', '账号', '状态', '最近登录']);
      assert.equal(accountRows.some(row => row.some(value => String(value).includes(importedAccount.password))), false,
        'account exports must never include initial passwords');
      const contactBook = await exportAndRead('导出联络人');
      const contactRows = XLSX.utils.sheet_to_json(contactBook.Sheets.数据, { header: 1 });
      assert.deepEqual(contactRows[0], ['厂商名称', '联络人姓名', '邮箱', '排序', '状态']);
      assert.equal(contactRows.filter(row => String(row[0]) === companyName).length, 3);
      assert(contactRows.some(row => row.includes(importedContact.email)));
    });

    await record('ODM/OEMA 厂商 Excel 模板只接收名称备注，重复厂商跳过，新公司默认启用且可导出', async () => {
      const page = admin.page;
      const importedCompanyName = 'ODM/OEMA Excel 厂商-' + marker;
      await toolbarMenu(page, '导入厂商');
      let modal = visibleModal(page);
      await modal.getByText('导入 ODM/OEMA 厂商资料', { exact: true }).waitFor();
      const templateReady = page.waitForEvent('download');
      await modal.getByRole('button', { name: '下载模板', exact: true }).click();
      const template = await templateReady;
      const templatePath = OUT + '/oem-company-template.xlsx';
      await template.saveAs(templatePath);
      const templateBook = XLSX.read(fs.readFileSync(templatePath), { type: 'buffer' });
      const templateRows = XLSX.utils.sheet_to_json(templateBook.Sheets.数据, { header: 1 });
      assert.deepEqual(templateRows, [['厂商名称', '备注'], ['示例厂商', '示例备注']]);

      const workbook = XLSX.utils.book_new();
      XLSX.utils.book_append_sheet(workbook, XLSX.utils.aoa_to_sheet([
        ...templateRows,
        [importedCompanyName, 'Excel 主档测试'],
        [companyName, '既有厂商不覆盖'],
      ]), '数据');
      const companyFile = XLSX.write(workbook, { type: 'buffer', bookType: 'xlsx' });
      await modal.getByLabel('选择 Excel 文件', { exact: true }).setInputFiles({
        name: 'oem-companies.xlsx',
        mimeType: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
        buffer: companyFile,
      });
      await modal.getByRole('row').filter({ hasText: importedCompanyName }).getByText('待导入', { exact: true }).waitFor();
      await modal.getByText('已忽略范例行', { exact: true }).waitFor();
      assert.equal(await modal.getByRole('row').filter({ hasText: '示例厂商' }).count(), 0);
      await modal.getByRole('row').filter({ hasText: companyName }).getByText('跳过', { exact: true }).waitFor();
      await modal.getByRole('button', { name: '确认导入', exact: true }).click();
      // A skipped duplicate is not a failure, so this dialog closes itself as well.
      await modal.getByRole('button', { name: '确认导入', exact: true }).waitFor({ state: 'hidden' }); // the dialog closes itself when no row failed

      const companies = await json(admin.context, adminToken, 'GET', '/oem/companies?page=1&pageSize=100');
      const importedCompany = companies.list.find(item => item.name === importedCompanyName);
      assert(importedCompany);
      assert.equal(importedCompany.status, 'ACTIVE');
      assert.equal(importedCompany.accountCount, 0);
      assert.equal(importedCompany.contactCount, 0);
      assert.equal(Object.hasOwn(importedCompany, 'contactName'), false);
      assert.equal(Object.hasOwn(importedCompany, 'contactEmail'), false);
      await page.locator('.oem-vendor-item').filter({ hasText: importedCompanyName }).waitFor();

      const ready = page.waitForEvent('download');
      await toolbarMenu(page, '导出厂商');
      const download = await ready;
      assert.equal(await download.failure(), null);
      const exportPath = OUT + '/oem-companies-export.xlsx';
      await download.saveAs(exportPath);
      const exportedBook = XLSX.read(fs.readFileSync(exportPath), { type: 'buffer' });
      const exportedRows = XLSX.utils.sheet_to_json(exportedBook.Sheets.数据, { header: 1 });
      assert.deepEqual(exportedRows[0], ['厂商名称', '备注', '状态', '账号数', '启用账号数', '联络人']);
      const exportedCompany = exportedRows.find(row => row[0] === importedCompanyName);
      assert(exportedCompany);
      assert.equal(exportedCompany[2], 'ACTIVE');
      assert.equal(exportedCompany[3], '0');
      assert.equal(exportedCompany[4], '0');
      assert.equal(exportedCompany[5], '0');
    });
    await record('管理员建立厂商的外发类型并汇入一笔开放工令', async () => {
      const type = await json(admin.context, adminToken, 'POST', '/outsource/settings/types', {
        code: 'OEM-' + marker, name: '浏览器外发类型-' + marker, vendorIds: [f.oem.companyId],
      });
      assert.equal(type.status, 'ACTIVE');
      assert.deepEqual(type.vendorIds, [f.oem.companyId]);

      // The default TestHost IPMS reader looks up work orders in the local MES mirror.
      const mirror = await json(admin.context, adminToken, 'POST', '/outsource/mes-mirror/import', {
        rows: [{ rowNumber: 2, workOrder: workOrderNo, values: { customerName } }],
        overwrite: [], chosenRows: {},
      });
      assert.equal(mirror.added, 1, JSON.stringify(mirror));
      const imported = await json(admin.context, adminToken, 'POST', '/outsource/items/import', {
        rows: [{ rowNumber: 2, workOrderNo, outsourceDate: new Date().toISOString().slice(0, 10),
          vendorName: companyName, typeName: type.code }],
      });
      assert.equal(imported.created, 1, JSON.stringify(imported.rows));
      const items = await json(admin.context, adminToken, 'GET', '/oem/sendable-items?workOrderNo=' + workOrderNo);
      const item = items.find(candidate => candidate.workOrderNo === workOrderNo);
      assert.ok(item, 'imported work order is open: ' + workOrderNo);
      assert.equal(item.vendorName, companyName);
      assert.equal(item.disabledReason, null);
      f.oem.workOrderNo = workOrderNo;
      f.oem.outsourceItemId = item.id;
      save();
    });
    await admin.context.close();

    const enterWorkOrder = async (modal, destination) => {
      await modal.getByRole('textbox', { name: '工令', exact: true }).fill(workOrderNo);
      await modal.getByText(destination, { exact: true }).waitFor();
    };
    const assertWorkOrder = summary => {
      assert.equal(summary.outsourceItemId, f.oem.outsourceItemId);
      assert.equal(summary.workOrderNo, workOrderNo);
      assert.equal(summary.companyId, f.oem.companyId);
    };

    const sender = await newPage('oem-sender');
    let outboundId;
    await record('内部发送人首次改密后输入工令、核对收件厂商、上传 PDF 并提交审批', async () => {
      await internalFirstLogin(sender.page, users.sender);
      const page = sender.page;
      await page.goto(s.base + '/oem');
      await page.waitForURL(s.base + '/oem/transfers');
      await page.getByRole('button', { name: '发送文件', exact: true }).click();
      const modal = visibleModal(page);
      await modal.getByText('发送文件', { exact: true }).first().waitFor();
      await enterWorkOrder(modal, '发送给：' + companyName + ' · ' + customerName);
      await modal.getByLabel('选择文件', { exact: true }).setInputFiles(outbound);
      await modal.getByText(outboundName, { exact: true }).waitFor();
      const sent = await action(page, '/send', 'POST',
        () => modal.getByRole('button', { name: '提交审批', exact: true }).click());
      assert.equal(sent.summary.direction, 'INTERNAL_TO_OEM');
      assert.equal(sent.summary.lifecycleStatus, 'SEALED');
      assert.equal(sent.summary.title, outboundName);
      assertWorkOrder(sent.summary);
      outboundId = sent.summary.id;
      await page.waitForURL(s.base + '/oem/transfers/' + outboundId);
      await page.getByText(outboundName, { exact: true }).first().waitFor();
      await page.locator('.oem-transfer-meta').getByText(workOrderNo, { exact: true }).waitFor();
      f.oem.outboundId = outboundId;
      save();
      await page.screenshot({ path: OUT + '/oem-sender-submitted.png', fullPage: true });
    });

    // The fallback button (and the server) only exist while the per-side transition switch is on and the work order
    // search found nothing; a transfer sent that way has no work order and can be withdrawn before anyone approves.
    const noWorkOrder = 'NOWO-' + marker;
    let withdrawnId;
    await record('工令搜不到时才出现回退按钮：改选厂商发送，传递单没有工令', async () => {
      const page = sender.page;
      await page.goto(s.base + '/oem/transfers');
      await page.getByRole('button', { name: '发送文件', exact: true }).click();
      const modal = visibleModal(page);
      await modal.getByText('发送文件', { exact: true }).first().waitFor();
      assert.equal(await modal.getByRole('button', { name: '改为选择厂商发送', exact: true }).count(), 0, 'no fallback button before searching');
      await modal.getByRole('textbox', { name: '工令', exact: true }).fill(noWorkOrder);
      await modal.getByText(/外发工令里没有这个工令/).waitFor();
      await modal.getByLabel('选择文件', { exact: true }).setInputFiles(outbound);
      await modal.getByText(outboundName, { exact: true }).waitFor();
      assert.equal(await modal.getByRole('button', { name: '提交审批', exact: true }).isDisabled(), true, 'cannot submit before choosing a vendor');
      await modal.getByRole('button', { name: '改为选择厂商发送', exact: true }).click();
      await modal.getByPlaceholder('选择厂商', { exact: true }).click();
      await page.locator('.arco-select-popup:visible .arco-select-option').filter({ hasText: companyName }).first().click();
      await page.screenshot({ path: OUT + '/oem-fallback-dialog.png', fullPage: true });
      const sent = await action(page, '/send', 'POST',
        () => modal.getByRole('button', { name: '提交审批', exact: true }).click());
      assert.equal(sent.summary.lifecycleStatus, 'SEALED');
      assert.ok(sent.summary.outsourceItemId == null, 'no work order is bound');
      assert.equal(sent.summary.companyId, f.oem.companyId);
      withdrawnId = sent.summary.id;
      await page.waitForURL(s.base + '/oem/transfers/' + withdrawnId);
    });
    await record('发送人在无人审批前撤回传递单，撤回后按钮消失且审批人没有待办', async () => {
      const page = sender.page;
      await page.getByRole('button', { name: '撤回', exact: true }).waitFor();
      await page.screenshot({ path: OUT + '/oem-withdraw-button.png', fullPage: true });
      await page.getByRole('button', { name: '撤回', exact: true }).click();
      const cancelled = await action(page, '/withdraw', 'POST',
        () => page.getByRole('button', { name: '确定', exact: true }).click());
      assert.equal(cancelled.summary.lifecycleStatus, 'CANCELLED');
      assert.equal(cancelled.closedReason, '发送人撤回');
      assert.equal(cancelled.capabilities.canWithdraw, false);
      await page.getByRole('button', { name: '撤回', exact: true }).waitFor({ state: 'detached' });
      await page.screenshot({ path: OUT + '/oem-withdrawn.png', fullPage: true });
    });
    await record('过渡期开关关闭后，工令搜不到也没有回退按钮', async () => {
      const page = sender.page;
      const key = 'oem.transfer.allow_internal_without_work_order';
      await json(sender.context, adminToken, 'PUT', '/oem/file-policies', { items: [{ key, value: 'false' }] });
      try {
        await page.goto(s.base + '/oem/transfers');
        await page.getByRole('button', { name: '发送文件', exact: true }).click();
        const modal = visibleModal(page);
        await modal.getByRole('textbox', { name: '工令', exact: true }).fill(noWorkOrder);
        await modal.getByText(/外发工令里没有这个工令/).waitFor();
        assert.equal(await modal.getByRole('button', { name: '改为选择厂商发送', exact: true }).count(), 0);
        await page.screenshot({ path: OUT + '/oem-fallback-off.png', fullPage: true });
        await modal.getByRole('button', { name: '取消', exact: true }).click();
        await page.getByRole('button', { name: '放弃并关闭', exact: true }).click();
      } finally {
        await json(sender.context, adminToken, 'PUT', '/oem/file-policies', { items: [{ key, value: 'true' }] });
      }
    });

    const leader = await newPage('oem-leader');
    await record('课别主管在分页待审批列表看到校验完成的传递单并审批通过', async () => {
      await internalFirstLogin(leader.page, users.leader);
      const page = leader.page;
      // The inbox lists the task only after the TestHost job loop validated and promoted the file.
      const listed = await poll('pending approval for ' + outboundName, async () => {
        const pending = page.waitForResponse(r => new URL(r.url()).pathname === '/api/v1/oem/approvals/pending'
          && r.request().method() === 'GET');
        await page.goto(s.base + '/oem/approvals');
        const response = await pending;
        assert.equal(response.status(), 200);
        const query = new URL(response.url()).searchParams;
        assert.equal(query.get('page'), '1');
        assert.equal(query.get('pageSize'), '100');
        const body = await response.json();
        assert.equal(body.page, 1);
        assert.equal(body.pageSize, 100);
        return body.list.find(task => task.transferId === outboundId) ? body : null;
      });
      assert.ok(listed.total >= 1);
      await page.getByRole('heading', { name: '待我审批', exact: true }).waitFor({ state: 'attached' });
      await page.locator('.arco-pagination').waitFor();
      const row = page.getByRole('row').filter({ hasText: outboundName });
      await row.getByRole('cell', { name: companyName, exact: true }).waitFor();
      await row.getByText(users.sender.realName + '（' + users.sender.username + '）', { exact: true }).waitFor();
      await page.screenshot({ path: OUT + '/oem-approval-inbox.png', fullPage: true });
      await row.getByRole('link', { name: outboundName, exact: true }).click();
      await page.waitForURL(s.base + '/oem/transfers/' + outboundId);
      // 审批人在“待审批”状态下看到的详情页：决定按钮在附件卡片标题右侧。
      await page.getByRole('button', { name: '审批通过', exact: true }).waitFor();
      await page.screenshot({ path: OUT + '/oem-approver-pending.png', fullPage: true });
      // 审批通过要二次确认（Popconfirm），确认后才发出请求。
      const approved = await action(page, '/approve', 'POST', async () => {
        await page.getByRole('button', { name: '审批通过', exact: true }).click();
        await page.getByRole('button', { name: '确认通过', exact: true }).click();
      });
      assert.equal(approved.summary.approvalStatus, 'APPROVED');
      await page.getByText('已审批通过', { exact: true }).waitFor();
      await page.screenshot({ path: OUT + '/oem-approved.png', fullPage: true });
    });
    await leader.context.close();

    const portal = await newPage('oem-vendor');
    await record('ODM/OEMA 厂商门户首次登录强制改密并以新密码重新登录', async () => {
      const page = portal.page;
      await page.goto(s.base + '/oem-portal');
      await page.waitForURL('**/oem-portal/login');
      const first = await portalLogin(page, vendor.username, vendor.password);
      assert.equal(first.mustChangePassword, true);
      await page.waitForURL('**/oem-portal/change-password');
      await page.getByText('首次登录请修改密码', { exact: true }).waitFor();
      await page.getByLabel('当前密码', { exact: true }).fill(vendor.password);
      await page.getByLabel('新密码', { exact: true }).fill(vendor.changedPassword);
      await page.getByLabel('确认新密码', { exact: true }).fill(vendor.changedPassword);
      await action(page, '/oem/auth/password', 'PUT',
        () => page.getByRole('button', { name: '确认修改', exact: true }).click());
      await page.waitForURL('**/oem-portal/login');
      const second = await portalLogin(page, vendor.username, vendor.changedPassword);
      assert.equal(second.mustChangePassword, false);
      await page.waitForURL('**/oem-portal/transfers');
    });

    await record('ODM/OEMA 厂商看到已发布传递单，带水印页内预览 PDF 并下载 SHA 一致', async () => {
      const page = portal.page;
      await poll('released transfer visible to vendor', async () => {
        const listed = page.waitForResponse(r => new URL(r.url()).pathname === '/api/v1/oem/transfers'
          && r.request().method() === 'GET');
        await page.goto(s.base + '/oem-portal/transfers');
        const response = await listed;
        assert.equal(response.status(), 200);
        return (await response.json()).list.some(item => item.id === outboundId);
      });
      const released = page.getByRole('row').filter({ has: page.getByRole('link', { name: outboundName, exact: true }) });
      await released.getByRole('cell', { name: workOrderNo, exact: true }).waitFor();
      await released.getByTitle('来自 ' + users.sender.realName, { exact: true }).waitFor();
      await released.getByRole('link', { name: outboundName, exact: true }).click();
      await page.waitForURL('**/oem-portal/transfers/' + outboundId);
      const row = await openReleasedFile(page, '/oem-portal/transfers/' + outboundId, outboundName);
      await row.getByRole('button', { name: '预览', exact: true }).click();
      const dialog = page.getByRole('dialog');
      await dialog.getByText('预览：' + outboundName, { exact: true }).waitFor();
      await dialog.locator('canvas').first().waitFor();
      await page.waitForFunction(() => {
        const canvas = document.querySelector('[role=dialog] canvas');
        return canvas && canvas.width > 0 && canvas.height > 0;
      });
      const watermark = dialog.locator('.preview-watermark');
      await watermark.waitFor({ state: 'visible' });
      assert.equal(await watermark.getAttribute('aria-hidden'), 'true');
      const stamp = await watermark.locator('span').first().textContent() || '';
      assert.match(stamp, /^\S+ \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$/, 'OEM preview watermark');
      assert.ok(stamp.startsWith(vendor.username + ' '), 'watermark identifies the shared vendor account');
      await page.screenshot({ path: OUT + '/oem-vendor-preview.png', fullPage: true });
      await dialog.getByRole('button', { name: '关闭文件预览', exact: true }).click();
      await dialog.waitFor({ state: 'hidden' });
      const received = OUT + '/oem-vendor-received.pdf';
      await downloadRow(page, row, received);
      assert.equal(sha(received), sha(outbound));
    });

    let inboundId;
    // The vendor picks who at the company is told about the files; the person's section leader is not on the list
    // (leaders may see the transfer, but release mail goes only to the people chosen at send time).
    const sendInbound = async (filePath, fileName, screenshot) => {
      const page = portal.page;
      await page.goto(s.base + '/oem-portal/transfers');
      await page.getByRole('button', { name: '发送文件', exact: true }).click();
      const modal = visibleModal(page);
      await enterWorkOrder(modal, '客户：' + customerName);
      await modal.getByLabel('选择文件', { exact: true }).setInputFiles(filePath);
      await modal.getByText(fileName, { exact: true }).waitFor();
      // 厂商回传必须自由填写签名，不再要求是已录入的联络人。
      await modal.getByLabel('签名', { exact: true }).fill('浏览器厂商签名');
      // 通知人员必须显式选择：选内部发送人（课别主管不在可通知名单里）。
      const notify = modal.getByLabel('通知公司人员', { exact: true });
      await notify.click();
      const options = page.getByRole('option');
      await options.first().waitFor();
      const names = (await options.allInnerTexts()).map(text => text.trim());
      assert(!names.some(name => name.includes(users.leader.realName)),
        'the section leader has no download permission, so the vendor cannot pick them: ' + names.join('|'));
      assert(!names.some(name => name.includes('系统管理员')),
        'system administrators see every transfer and are not on the notification list: ' + names.join('|'));
      await options.filter({ hasText: users.sender.realName }).first().click();
      await page.keyboard.press('Escape');
      if (screenshot) await page.screenshot({ path: OUT + '/' + screenshot, fullPage: true });
      const sent = await action(page, '/send', 'POST',
        () => modal.getByRole('button', { name: '发送文件', exact: true }).click());
      assert.equal(sent.summary.direction, 'OEM_TO_INTERNAL');
      assert.equal(sent.summary.approvalStatus, 'NOT_REQUIRED');
      assertWorkOrder(sent.summary);
      await page.waitForURL('**/oem-portal/transfers/' + sent.summary.id);
      // The release event enqueues mail under the rule in effect at release time.
      try {
        await page.locator('.oem-transfer-detail').getByText('已发送', { exact: true }).waitFor({ timeout: 90000 });
      } catch (error) {
        // Record what the server holds: RELEASED here means the page stopped refreshing, not that a job stalled.
        // The admin page is closed long before this step, so the request goes through the vendor page's context.
        const state = await api(portal.context, 'GET', '/oem/transfers/' + sent.summary.id, undefined, adminToken)
          .then(response => response.json())
          .then(detail => JSON.stringify({
            lifecycle: detail.summary?.lifecycleStatus, approval: detail.summary?.approvalStatus,
            files: (detail.files ?? []).map(file => ({ validation: file.validationStatus, payload: file.payloadStatus, attempts: file.validationAttempts, message: file.validationMessage })),
          }))
          .catch(reason => 'unavailable (' + String(reason?.message ?? reason).split('\n')[0] + ')');
        throw new Error(error.message.split('\n')[0] + ' | server state: ' + state);
      }
      return sent.summary.id;
    };

    await record('ODM/OEMA 厂商从门户回传 PDF，无需内部审批，通知人选内部发送人', async () => {
      inboundId = await sendInbound(inbound, inboundName, 'oem-vendor-inbound-recipient.png');
      f.oem.inboundId = inboundId;
      f.oem.inboundRecipient = users.sender.email;
      f.oem.inboundLeader = users.leader.email;
      save();
      await portal.page.screenshot({ path: OUT + '/oem-vendor-inbound-sent.png', fullPage: true });
    });

    await record('关闭“文件送达提醒”后厂商再回传：不产生送达邮件，之后恢复开关', async () => {
      const rules = await newPage('oem-admin-rules');
      await login(rules.page, 'admin', s.adminPassword);
      await rules.page.waitForURL(s.base + '/');
      const page = rules.page;
      const rule = page.getByRole('switch', { name: '文件送达提醒', exact: true });
      const saveRules = page.getByRole('button', { name: '保存 ODM/OEMA 邮件提醒', exact: true });
      const setRule = async (on, screenshot) => {
        await page.goto(s.base + '/oem/approvals?tab=notify');
        await rule.waitFor();
        const previous = (await rule.getAttribute('aria-checked')) === 'true';
        if (previous !== on) {
          await rule.click();
          await saveRules.click();
          await page.getByText('ODM/OEMA 邮件提醒规则已保存', { exact: true }).waitFor();
        }
        assert.equal(await rule.getAttribute('aria-checked'), String(on));
        await page.screenshot({ path: OUT + '/' + screenshot, fullPage: true });
        return previous;
      };
      const original = await setRule(false, 'oem-release-reminder-off.png');
      try {
        f.oem.quietInboundId = await sendInbound(quiet, quietName, null);
        save();
        await portal.page.screenshot({ path: OUT + '/oem-vendor-inbound-quiet-sent.png', fullPage: true });
      } finally {
        await setRule(original, 'oem-release-reminder-restored.png');
        await rules.context.close();
      }
    });

    lastPage = sender.page;
    await record('内部发送人在“ODM/OEMA 发来”中看到回传并下载 SHA 一致', async () => {
      const page = sender.page;
      await page.goto(s.base + '/oem/transfers');
      const filtered = page.waitForResponse(r => {
        const url = new URL(r.url());
        return url.pathname === '/api/v1/oem/transfers' && url.searchParams.get('direction') === 'OEM_TO_INTERNAL';
      });
      await page.getByText('ODM/OEMA 发来', { exact: true }).click();
      assert.equal((await filtered).status(), 200);
      const link = page.getByRole('link', { name: inboundName, exact: true });
      await link.waitFor();
      const receivedRow = page.getByRole('row').filter({ has: link });
      await receivedRow.getByRole('cell', { name: workOrderNo, exact: true }).waitFor();
      // The vendor name may shrink to zero width next to the recipient; check the visible cell containing both.
      await receivedRow.getByRole('cell').filter({
        has: page.getByText(companyName, { exact: true }),
        hasText: users.sender.realName,
      }).waitFor();
      await link.click();
      await page.waitForURL(s.base + '/oem/transfers/' + inboundId);
      const row = await openReleasedFile(page, '/oem/transfers/' + inboundId, inboundName);
      // The recipient fixture has file_download only. It cannot preview an inbound PDF.
      assert.equal(await row.getByRole('button', { name: '预览', exact: true }).isDisabled(), true);
      const received = OUT + '/oem-internal-received.pdf';
      await downloadRow(page, row, received);
      assert.equal(sha(received), sha(inbound));
      await page.screenshot({ path: OUT + '/oem-internal-inbound.png', fullPage: true });
    });

    await record('内部传递单详情：审批进度在附件表最后一列，没有审批流程卡片和改派入口', async () => {
      const page = sender.page;
      await page.goto(s.base + '/oem/transfers/' + outboundId);
      const detail = page.locator('.oem-transfer-detail');
      const attachments = detail.locator('.oem-transfer-files-card');
      const fileRow = attachments.getByRole('row').filter({ has: page.getByRole('cell', { name: outboundName, exact: true }) });
      await fileRow.getByText('审批通过', { exact: true }).waitFor();
      // On its own released transfer the sender retains both workflow actions.
      assert.equal(await fileRow.getByRole('button', { name: '预览', exact: true }).isEnabled(), true);
      const headers = attachments.getByRole('columnheader');
      const names = (await headers.allInnerTexts()).map(text => text.trim());
      assert.equal(names[names.length - 1], '审批', 'approval progress must be the last attachment column: ' + names.join('|'));
      // 最后一列要在 1440 宽的窗口里完整可见，不能被挤到需要横向滚动才看得到的位置。
      const box = await headers.last().boundingBox();
      assert(box && box.x >= 0 && box.x + box.width <= 1440, 'approval column must be fully visible without horizontal scrolling: ' + JSON.stringify(box));
      assert.equal(await detail.getByText(/审批流程/).count(), 0, 'no approval flow card below the attachments');
      assert.equal(await detail.getByRole('button', { name: '改派', exact: true }).count(), 0, 'reassignment is gone');
      // 操作列：按钮组的中心要和列头中心对齐（允许 6px 误差）。
      const actionHeader = await attachments.getByRole('columnheader', { name: /操作/ }).boundingBox();
      const actions = fileRow.getByRole('cell').filter({ has: page.getByRole('button', { name: '下载', exact: true }) });
      const buttons = await actions.getByRole('button').evaluateAll(list => list.map(button => {
        const { x, width } = button.getBoundingClientRect();
        return { x, w: width };
      }));
      assert(actionHeader && buttons.length >= 2, 'expected the action header and the released file actions');
      console.log('ACTION-ALIGN', JSON.stringify({ actionHeader, buttons }));
      const left = Math.min(...buttons.map(item => item.x));
      const right = Math.max(...buttons.map(item => item.x + item.w));
      const headerCenter = actionHeader.x + actionHeader.width / 2;
      assert(Math.abs((left + right) / 2 - headerCenter) <= 6, 'action buttons must be centered under the 操作 header: ' + JSON.stringify({ left, right, headerCenter }));
      await page.screenshot({ path: OUT + '/oem-detail-approval-column.png', fullPage: true });
    });

    lastPage = portal.page;
    await record('厂商门户选择不支持的格式时当场拒绝，不创建传递单或上传会话', async () => {
      const page = portal.page;
      await page.goto(s.base + '/oem-portal/transfers');
      const writes = [];
      const watch = request => {
        const url = new URL(request.url());
        if (request.method() !== 'GET' && url.pathname.startsWith('/api/v1/oem/') && !url.pathname.startsWith('/api/v1/oem/auth/')) writes.push(request.method() + ' ' + url.pathname);
      };
      page.on('request', watch);
      try {
        await page.getByRole('button', { name: '发送文件', exact: true }).click();
        const modal = visibleModal(page);
        await enterWorkOrder(modal, '客户：' + customerName);
        const rejectedName = 'unsupported-' + marker + '.exe';
        // The uploader sets accept only after it has applied the server's extension rules.
        await modal.locator('input[type="file"][accept]:not([accept=""])').waitFor({ state: 'attached' });
        await modal.getByLabel('选择文件', { exact: true }).setInputFiles({
          name: rejectedName, mimeType: 'application/octet-stream', buffer: Buffer.from('MZ'),
        });
        await page.getByText('不支持的文件格式，已拒绝：' + rejectedName, { exact: true }).waitFor();
        assert.equal(await modal.getByText(rejectedName, { exact: true }).count(), 0, 'rejected file must not be queued');
        assert.deepEqual(writes, [], 'no transfer or upload session may be created: ' + writes.join(', '));
        await page.screenshot({ path: OUT + '/oem-unsupported-format.png' });
        await page.keyboard.press('Escape');
      } finally {
        page.off('request', watch);
      }
    });

    await record('厂商传递单列表：发送人列头筛选带上参数并只留下匹配的行', async () => {
      const page = portal.page;
      await page.goto(s.base + '/oem-portal/transfers');
      await page.getByRole('link', { name: inboundName, exact: true }).waitFor();
      await page.getByRole('columnheader', { name: /发送人/ }).locator('.arco-table-filters').click();
      const input = page.getByLabel('筛选发送人', { exact: true });
      const missingSender = '不存在的发送人-' + marker;
      const filtered = page.waitForResponse(r => {
        const url = new URL(r.url());
        return r.request().method() === 'GET' && url.pathname === '/api/v1/oem/transfers'
          && url.searchParams.get('sender') === missingSender;
      });
      await input.fill(missingSender);
      await input.press('Enter');
      const response = await filtered;
      assert.equal(response.status(), 200);
      const body = await response.json();
      assert.equal(body.total, 0);
      assert.deepEqual(body.list, []);
      await page.locator('.page-table .arco-table-empty-row').waitFor();
      await page.getByRole('link', { name: inboundName, exact: true }).waitFor({ state: 'hidden' });
    });

    await record('厂商传递单列表：勾选多行批量下载，每个文件各发起一次下载', async () => {
      const page = portal.page;
      await page.goto(s.base + '/oem-portal/transfers');
      for (const name of [outboundName, inboundName]) {
        const row = page.getByRole('row').filter({ has: page.getByRole('link', { name, exact: true }) });
        await row.getByRole('checkbox').locator('..').click();
      }
      assert.equal(new URL(page.url()).pathname, '/oem-portal/transfers', 'checking a row must not open the detail');
      const sessions = [];
      const onResponse = response => {
        const path = new URL(response.url()).pathname;
        if (response.request().method() === 'POST' && /^\/api\/v1\/oem\/files\/\d+\/download-sessions$/.test(path))
          sessions.push({ path, status: response.status() });
      };
      page.on('response', onResponse);
      try {
        await page.getByRole('button', { name: '批量下载（2）', exact: true }).click();
        await page.getByText('已开始下载 2 个文件', { exact: true }).waitFor();
        assert.equal(sessions.length, 2);
        assert.equal(new Set(sessions.map(item => item.path)).size, 2);
        assert(sessions.every(item => item.status === 200 || item.status === 201), JSON.stringify(sessions));
      } finally {
        page.off('response', onResponse);
      }
    });
    // Vendor side of the transition-period fallback: the button only shows after the work order search found nothing,
    // the send then goes to the vendor's own company without a work order (recipients and signature stay required).
    await record('ODM/OEMA 厂商工令搜不到时才出现回退按钮：不选工令直接发给本公司，仍须选通知人员并签名', async () => {
      const page = portal.page;
      // The mail-notifications step counts the release mails of the earlier inbound scenarios, so this extra send runs
      // with the release reminder off (restored right after) and queues no mail.
      const releaseKey = 'oem.notify.event.transfer_released';
      await json(portal.context, adminToken, 'PUT', '/oem/notify-policies', { items: [{ key: releaseKey, value: 'false' }] });
      try {
      await page.goto(s.base + '/oem-portal/transfers');
      await page.getByRole('button', { name: '发送文件', exact: true }).click();
      const modal = visibleModal(page);
      await modal.getByText('发送文件', { exact: true }).first().waitFor();
      assert.equal(await modal.getByRole('button', { name: '不选工令，直接发送', exact: true }).count(), 0, 'no fallback button before searching');
      await modal.getByRole('textbox', { name: '工令', exact: true }).fill(noWorkOrder);
      await modal.getByText(/外发工令里没有这个工令/).waitFor();
      await modal.getByRole('button', { name: '不选工令，直接发送', exact: true }).click();
      await modal.getByText('将直接发送给公司，不关联工令', { exact: true }).waitFor();
      assert.equal(await modal.getByText('选择厂商', { exact: true }).count(), 0, 'a vendor never picks a vendor');
      await modal.getByLabel('选择文件', { exact: true }).setInputFiles(inbound);
      await modal.getByText(inboundName, { exact: true }).waitFor();
      await modal.getByLabel('签名', { exact: true }).fill('浏览器厂商签名');
      await modal.getByLabel('通知公司人员', { exact: true }).click();
      const options = page.getByRole('option');
      await options.first().waitFor();
      await options.filter({ hasText: users.sender.realName }).first().click();
      await page.keyboard.press('Escape');
      await page.screenshot({ path: OUT + '/oem-vendor-fallback-dialog.png', fullPage: true });
      const sent = await action(page, '/send', 'POST',
        () => modal.getByRole('button', { name: '发送文件', exact: true }).click());
      assert.equal(sent.summary.direction, 'OEM_TO_INTERNAL');
      assert.ok(sent.summary.outsourceItemId == null, 'no work order is bound');
      assert.equal(sent.summary.companyId, f.oem.companyId);
      await page.waitForURL('**/oem-portal/transfers/' + sent.summary.id);
      // The release (and so its mail decision) happens when the TestHost job loop promotes the file: wait for it
      // before the reminder is switched back on.
      await page.locator('.oem-transfer-detail').getByText('已发送', { exact: true }).waitFor({ timeout: 90000 });
      } finally {
        await json(portal.context, adminToken, 'PUT', '/oem/notify-policies', { items: [{ key: releaseKey, value: 'true' }] });
      }
    });
    await record('ODM/OEMA 回传的过渡期开关关闭后，厂商工令搜不到也没有回退按钮（公司侧开关不受影响）', async () => {
      const page = portal.page;
      const vendorKey = 'oem.transfer.allow_vendor_without_work_order';
      await json(portal.context, adminToken, 'PUT', '/oem/file-policies', { items: [{ key: vendorKey, value: 'false' }] });
      try {
        await page.goto(s.base + '/oem-portal/transfers');
        await page.getByRole('button', { name: '发送文件', exact: true }).click();
        const modal = visibleModal(page);
        await modal.getByRole('textbox', { name: '工令', exact: true }).fill(noWorkOrder);
        await modal.getByText(/外发工令里没有这个工令/).waitFor();
        assert.equal(await modal.getByRole('button', { name: '不选工令，直接发送', exact: true }).count(), 0);
        await page.screenshot({ path: OUT + '/oem-vendor-fallback-off.png', fullPage: true });
        await modal.getByRole('button', { name: '取消', exact: true }).click();
        await page.getByRole('button', { name: '放弃并关闭', exact: true }).click();
      } finally {
        await json(portal.context, adminToken, 'PUT', '/oem/file-policies', { items: [{ key: vendorKey, value: 'true' }] });
      }
    });
  } catch (error) {
    if (lastPage) {
      await lastPage.screenshot({ path: OUT + '/oem-failure.png', fullPage: true }).catch(() => {});
      console.log((await lastPage.locator('body').innerText().catch(() => '')).slice(0, 3000));
    }
    console.error(error.stack || error.message);
    process.exitCode = 1;
  } finally {
    if (browser) await browser.close();
  }
})();
