const { chromium } = require('playwright');
const crypto = require('node:crypto');
const {
  assert, OUT, s, record, login, api, navigate, track,
} = require(process.env.YF_BROWSER_SUPPORT_DIR + '/ui-lib.cjs');

// Real-page acceptance of the permission follow-up items (stale dialogs, preview failures, prerequisites,
// filtered clears, administrator scope, hover/lock hints, effective organisations, discard guards,
// announcement delete split and last-owner confirmation). Data is created through the API; every
// assertion is made on the rendered page and on what the server finally stored.

const pageUrl = '/org/users';
const confirmDiscardTitle = '放弃未保存的内容？';

async function initializePassword(browser, user) {
  const context = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
  const page = await context.newPage();
  try {
    const initial = await login(page, user.employeeNo, user.initialPassword);
    await api(context, 'PUT', '/auth/password', { oldPassword: user.initialPassword, newPassword: user.password }, initial.accessToken);
  } finally {
    await context.close();
  }
}

(async () => {
  let browser;
  let page;
  const failures = [];
  try {
    browser = await require(process.env.YF_BROWSER_SUPPORT_DIR + '/shared-browser.cjs')(chromium);
    const context = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
    page = await context.newPage();
    track(page, 'permission-flows');
    const admin = await login(page, 'admin', s.adminPassword);
    await page.waitForURL(s.base + '/');
    const token = admin.accessToken;
    const marker = crypto.randomBytes(3).toString('hex');
    const json = async (method, url, data, expected = 200) => (await api(context, method, url, data, token, expected)).json();
    const catalog = await json('GET', '/permissions');
    const idOf = code => { const found = catalog.find(item => item.code === code); assert.ok(found, 'permission ' + code); return found.id; };
    const idsOf = (...codes) => codes.map(idOf).sort((a, b) => a - b);

    // ---- fixtures -------------------------------------------------------------------------------------------------
    const division = await json('POST', '/admin/departments', { name: '权限验收事业部-' + marker, parentId: null, sortNo: 0 });
    const child = await json('POST', '/admin/departments', { name: '权限验收部门-' + marker, parentId: division.id, sortNo: 0 });
    const outsideDivision = await json('POST', '/admin/departments', { name: '权限验收外部事业部-' + marker, parentId: null, sortNo: 1 });
    const makeRole = async (key, codes) => {
      const role = await json('POST', '/admin/roles', { name: '权限验收-' + key + '-' + marker, description: '权限验收' });
      await json('PUT', '/admin/roles/' + role.id + '/permissions', { permissionIds: idsOf(...codes) });
      return role;
    };
    const baseRole = await makeRole('基础', ['project:view', 'outsource:view', 'user:view']);
    const orgRole = await makeRole('本组织', ['project:view']);
    await json('PUT', '/admin/roles/' + orgRole.id + '/data-scopes', { scopes: [{ domain: 'project', scope: 'ORG' }] });
    const editorRole = await makeRole('主管', ['user:view', 'user:manage', 'user:grant', 'project:view', 'outsource:view',
      'announcement:view', 'announcement:publish', 'announcement:external', 'announcement:withdraw']);
    const makeUser = async (key, role, department = division) => {
      const employeeNo = 'pf_' + key + '_' + marker;
      const initialPassword = 'Flow!' + crypto.randomBytes(6).toString('base64url');
      const password = 'Flow!' + crypto.randomBytes(6).toString('base64url');
      const user = await json('POST', '/admin/users', {
        employeeNo, password: initialPassword, realName: '权限' + key, email: employeeNo + '@example.invalid',
        departmentId: department.id, roleId: role.id,
      });
      return { ...user, employeeNo, initialPassword, password, realName: '权限' + key };
    };
    const target = await makeUser('t1', baseRole);
    const bare = await makeUser('t2', orgRole);
    const editor = await makeUser('ed', editorRole, child);
    await initializePassword(browser, editor);
    const versionOf = async user => (await json('GET', '/admin/users?page=1&pageSize=100'))
      .list.find(row => row.id === user.id).authorizationVersion;
    const accessOf = async user => (await json('GET', '/admin/users/' + user.id + '/access')).permissions;
    const overridesOf = async user => (await accessOf(user)).filter(item => item.override)
      .map(item => item.code + ':' + item.override).sort();

    // ---- helpers --------------------------------------------------------------------------------------------------
    const scenario = async (name, fn) => {
      try {
        await record(name, fn);
      } catch (error) {
        failures.push(name + ' → ' + error.message.split('\n')[0]);
        await page.screenshot({ path: OUT + '/permission-flows-' + failures.length + '.png', fullPage: true }).catch(() => {});
        try { await editorPage.screenshot({ path: OUT + '/permission-flows-editor-' + failures.length + '.png', fullPage: true }); } catch { /* the editor session may not exist yet */ }
        await page.unroute('**/*').catch(() => {});
        await page.goto(s.base + '/').catch(() => {});
      }
    };
    const userDialog = () => page.locator('.form-dialog');
    const confirm = () => page.getByRole('dialog').filter({ hasText: confirmDiscardTitle });
    const openUser = async user => {
      await navigate(page, pageUrl);
      const row = page.getByRole('row').filter({ hasText: user.employeeNo });
      await row.waitFor();
      await row.getByRole('button', { name: '编辑', exact: true }).click();
      await userDialog().waitFor();
    };
    const tab = name => userDialog().getByRole('tab', { name, exact: true }).click();
    const permissionPage = (root, name) => root.getByRole('navigation', { name: '权限页面' })
      .getByRole('button', { name: new RegExp('^' + name + ' ') }).click();
    const overrideSelect = (root, permissionName) => root.getByRole('combobox', { name: permissionName + '的个人调整', exact: true });
    const chooseOverride = async (root, permissionName, label) => {
      await overrideSelect(root, permissionName).click();
      await page.getByRole('option', { name: label }).click();
    };
    const formSelect = async (label, option) => {
      await userDialog().locator('.arco-form-item').filter({ hasText: label }).first().locator('.arco-select-view').click();
      await page.getByRole('option', { name: option, exact: true }).click();
    };
    const closeUserDialogDiscarding = async () => {
      await userDialog().getByRole('button', { name: '取消', exact: true }).click();
      if (await confirm().isVisible().catch(() => false)) await confirm().getByRole('button', { name: '放弃并关闭', exact: true }).click();
      await userDialog().waitFor({ state: 'hidden' });
    };

    // ---- 1 过期对话框不得覆盖新授权 ----------------------------------------------------------------------------------
    await scenario('过期的编辑对话框改授权被拒绝且不覆盖服务器上的新授权', async () => {
      await json('PUT', '/admin/users/' + target.id, {
        permissionOverrides: [{ permissionId: idOf('log:view'), effect: 'GRANT' }], expectedAuthorizationVersion: await versionOf(target),
      });
      await openUser(target);
      await json('PUT', '/admin/users/' + target.id, {
        permissionOverrides: [], expectedAuthorizationVersion: await versionOf(target),
      });
      await tab('权限');
      await permissionPage(userDialog(), '操作日志');
      await chooseOverride(userDialog(), '日志查看', '扣减');
      await userDialog().getByRole('button', { name: '保存用户', exact: true }).click();
      await userDialog().getByText('账号授权已变更', { exact: false }).waitFor();
      assert.deepEqual(await overridesOf(target), [], 'the stale draft must not overwrite the newer authorization');
      await closeUserDialogDiscarding();
    });
    await scenario('过期的编辑对话框只改姓名同样被拒绝（指纹含资料），不覆盖也不丢失新授权', async () => {
      await json('PUT', '/admin/users/' + target.id, {
        permissionOverrides: [{ permissionId: idOf('log:view'), effect: 'DENY' }], expectedAuthorizationVersion: await versionOf(target),
      });
      await openUser(target);
      await json('PUT', '/admin/users/' + target.id, {
        permissionOverrides: [], expectedAuthorizationVersion: await versionOf(target),
      });
      await userDialog().getByPlaceholder('姓名', { exact: true }).fill('权限t1改名');
      const saved = page.waitForResponse(r => new URL(r.url()).pathname.endsWith('/admin/users/' + target.id) && r.request().method() === 'PUT');
      await userDialog().getByRole('button', { name: '保存用户', exact: true }).click();
      const response = await saved;
      const body = JSON.parse(response.request().postData());
      assert.equal(body.permissionOverrides, undefined, 'only changed fields are submitted');
      assert.equal(response.status(), 409);
      await userDialog().getByText('账号授权已变更', { exact: false }).waitFor();
      assert.equal(await userDialog().getByRole('button', { name: '保存用户', exact: true }).isDisabled(), true, 'no second save on the stale baseline');
      assert.deepEqual(await overridesOf(target), [], 'the newer authorization is kept');
      await closeUserDialogDiscarding();
      await openUser(target);
      assert.notEqual(await userDialog().getByPlaceholder('姓名', { exact: true }).inputValue(), '权限t1改名', 'the rejected edit was not stored');
      await closeUserDialogDiscarding();
    });

    // ---- 2 预览失败时不提交隐藏的个人覆写 ---------------------------------------------------------------------------
    await scenario('个人权限读取失败时保存资料不携带个人覆写', async () => {
      await json('PUT', '/admin/users/' + target.id, {
        permissionOverrides: [{ permissionId: idOf('log:view'), effect: 'GRANT' }], expectedAuthorizationVersion: await versionOf(target),
      });
      await page.route('**/api/v1/admin/users/*/access**', route => route.abort());
      await openUser(target);
      await userDialog().getByText('个人权限加载失败，本次保存不会修改个人权限', { exact: false }).waitFor();
      await userDialog().getByPlaceholder('姓名', { exact: true }).fill('权限t1再改名');
      const saved = page.waitForResponse(r => new URL(r.url()).pathname.endsWith('/admin/users/' + target.id) && r.request().method() === 'PUT');
      await userDialog().getByRole('button', { name: '保存用户', exact: true }).click();
      const response = await saved;
      assert.equal(response.status(), 200);
      const body = JSON.parse(response.request().postData());
      assert.equal(body.permissionOverrides, undefined);
      assert.equal(body.roleId, undefined);
      await userDialog().waitFor({ state: 'hidden' });
      await page.unroute('**/api/v1/admin/users/*/access**');
      assert.deepEqual(await overridesOf(target), ['log:view:GRANT'], 'the stored personal override is untouched');
    });
    await scenario('换角色后权限预览失败则禁止保存，重试成功后恢复', async () => {
      await openUser(target);
      await page.route('**/api/v1/admin/users/*/access?*roleId=*', route => route.abort());
      await formSelect('角色', orgRole.name);
      await userDialog().getByText('权限预览失败，修改已保留，重试成功后才能保存', { exact: false }).waitFor();
      assert.equal(await userDialog().getByRole('button', { name: '保存用户', exact: true }).isDisabled(), true);
      await page.unroute('**/api/v1/admin/users/*/access?*roleId=*');
      await userDialog().getByRole('button', { name: '重试', exact: true }).first().click();
      await page.waitForFunction(() => !document.body.innerText.includes('权限预览失败'));
      await page.waitForFunction(() => [...document.querySelectorAll('.form-dialog .arco-btn-primary')].some(b => !b.disabled && b.textContent.includes('保存用户')));
      await closeUserDialogDiscarding();
    });

    // ---- 3、4、10 角色抽屉 -----------------------------------------------------------------------------------------
    const flowRole = await json('POST', '/admin/roles', { name: '权限验收-抽屉-' + marker, description: '抽屉' });
    const drawer = () => page.locator('.arco-drawer');
    const box = name => drawer().getByRole('checkbox', { name, exact: true });
    const toggle = name => box(name).locator('..').click();
    const roleRow = () => page.getByRole('row').filter({ hasText: flowRole.name });
    const openDrawer = async () => {
      await navigate(page, '/rbac/roles');
      await roleRow().getByRole('button', { name: '分配权限', exact: true }).click();
      await drawer().waitFor();
    };
    const grantsOf = async () => (await json('GET', '/admin/roles')).list.find(r => r.id === flowRole.id).permissionIds.sort((a, b) => a - b);
    await scenario('勾选同步 IPMS 不会自动补查看工令，并提示还需要的前提', async () => {
      await openDrawer();
      await permissionPage(drawer(), '外发工令');
      await toggle('同步 IPMS');
      assert.equal(await box('同步 IPMS').isChecked(), true);
      assert.equal(await box('查看工令').isChecked(), false, 'no silent prerequisite grant');
      await drawer().getByText('同步 IPMS 还需要', { exact: false }).waitFor();
      await toggle('查看工令');
      await page.waitForFunction(() => !document.body.innerText.includes('同步 IPMS 还需要'));
      await drawer().getByRole('button', { name: '取消', exact: true }).click();
      await confirm().getByRole('button', { name: '放弃并关闭', exact: true }).click();
    });
    await scenario('筛选后清空只清掉可见项，隐藏的已授权项保留', async () => {
      await openDrawer();
      await permissionPage(drawer(), '外发工令');
      await toggle('查看工令');
      await toggle('导出工令');
      await permissionPage(drawer(), 'Robot 项目');
      await toggle('查看项目');
      await drawer().getByPlaceholder('筛选权限名称或标识', { exact: true }).fill('导出');
      await permissionPage(drawer(), '外发工令');
      await drawer().getByRole('button', { name: '清空筛选结果', exact: true }).click();
      await page.getByRole('button', { name: '确认移除', exact: true }).click();
      await drawer().getByPlaceholder('筛选权限名称或标识', { exact: true }).fill('');
      await permissionPage(drawer(), '外发工令');
      assert.equal(await box('导出工令').isChecked(), false);
      assert.equal(await box('查看工令').isChecked(), true, 'the hidden grant survives a filtered clear');
      await permissionPage(drawer(), 'Robot 项目');
      assert.equal(await box('查看项目').isChecked(), true, 'a grant on another page survives too');
      const saved = page.waitForResponse(r => new URL(r.url()).pathname.endsWith('/admin/roles/' + flowRole.id + '/authorization') && r.request().method() === 'PUT');
      await drawer().getByRole('button', { name: '保存权限', exact: true }).click();
      assert.equal((await saved).status(), 200);
      assert.deepEqual(await grantsOf(), idsOf('project:view', 'outsource:view'));
    });
    await scenario('角色抽屉有未保存改动时关闭会确认，继续编辑保留改动', async () => {
      const storedBefore = await grantsOf();
      await openDrawer();
      await permissionPage(drawer(), '操作日志');
      await toggle('查看日志');
      await drawer().getByRole('button', { name: '取消', exact: true }).click();
      await confirm().waitFor();
      await confirm().getByRole('button', { name: '继续编辑', exact: true }).click();
      await confirm().waitFor({ state: 'hidden' });
      assert.equal(await box('查看日志').isChecked(), true, 'the edit survives “继续编辑”');
      await page.keyboard.press('Escape');
      await confirm().waitFor();
      await confirm().getByRole('button', { name: '放弃并关闭', exact: true }).click();
      await drawer().waitFor({ state: 'hidden' });
      assert.deepEqual(await grantsOf(), storedBefore, 'nothing was saved');
    });

    // ---- 5、7 系统管理员与有效组织 ----------------------------------------------------------------------------------
    await scenario('换成系统管理员角色后传递单范围固定为全部且不可单独调整', async () => {
      await openUser(target);
      await formSelect('角色', '系统管理员');
      await tab('权限');
      await userDialog().getByText('所选角色为系统管理员（尚未保存）', { exact: false }).waitFor();
      await userDialog().getByText('全部 · 系统管理员固定', { exact: false }).waitFor();
      assert.equal(await userDialog().getByRole('combobox', { name: '可查看的传递单', exact: true }).count(), 0, 'no range chooser for an administrator');
      await closeUserDialogDiscarding();
    });
    await scenario('换角色后能看到保存后生效的组织', async () => {
      await openUser(bare);
      await formSelect('角色', baseRole.name);
      await tab('权限');
      await permissionPage(userDialog(), 'Robot 项目');
      await userDialog().getByText('保存后', { exact: false }).first().waitFor();
      await formSelect('角色', orgRole.name).catch(async () => { await tab('基本资料'); await formSelect('角色', orgRole.name); });
      await tab('权限');
      await permissionPage(userDialog(), 'Robot 项目');
      const note = userDialog().locator('.perm-note[role="status"]').first();
      await note.waitFor();
      await page.waitForFunction(({ a, b }) => {
        const text = [...document.querySelectorAll('.form-dialog .perm-note')].map(n => n.textContent).join(' ');
        return text.includes(a) && text.includes(b);
      }, { a: division.name, b: child.name });
      await closeUserDialogDiscarding();
    });

    // ---- 6 个人调整的可用性与前提提示 ------------------------------------------------------------------------------
    await scenario('个人授予缺前提时显示缺前提与还需要的权限', async () => {
      await openUser(bare);
      await tab('权限');
      await permissionPage(userDialog(), '外发工令');
      await chooseOverride(userDialog(), '导出外发工令', '额外授予');
      await userDialog().getByText('还需要：', { exact: false }).waitFor();
      await userDialog().locator('.perm-item').filter({ hasText: '导出工令' }).getByText('缺前提', { exact: true }).waitFor();
      await closeUserDialogDiscarding();
    });
    const editorContext = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
    const editorPage = await editorContext.newPage();
    track(editorPage, 'permission-flows-editor');
    const editorAuth = await login(editorPage, editor.employeeNo, editor.password);
    await editorPage.waitForURL(s.base + '/');
    await scenario('主管只能调整自己拥有的权限，不能调整自己的个人权限', async () => {
      const editUser = async user => {
        await editorPage.goto(s.base + pageUrl);
        const row = editorPage.getByRole('row').filter({ hasText: user.employeeNo });
        await row.waitFor();
        // 操作列是 sticky。滚进视口后，命中检测仍落在固定列单元格上，按钮本身可点。
        await editorPage.locator('.arco-table-content-inner, .arco-table-body').evaluateAll(nodes => {
          for (const node of nodes) node.scrollLeft = node.scrollWidth;
        });
        await row.getByRole('button', { name: '编辑', exact: true }).click({ force: true });
        const dialog = editorPage.locator('.form-dialog');
        await dialog.waitFor();
        await dialog.getByRole('tab', { name: '权限', exact: true }).click();
        return dialog;
      };
      let dialog = await editUser(target);
      await dialog.getByRole('navigation', { name: '权限页面' }).getByRole('button', { name: /^外发工令 / }).click();
      assert.equal(await dialog.getByRole('combobox', { name: '查看外发工令的个人调整', exact: true }).isEnabled(), true, 'an owned permission can be adjusted');
      assert.equal(await dialog.getByRole('combobox', { name: '导出外发工令的个人调整', exact: true }).isEnabled(), false, 'a permission the editor lacks is locked');
      await dialog.getByRole('button', { name: '导出工令的说明', exact: true }).hover();
      await editorPage.getByRole('tooltip').getByText('只能调整自己拥有的权限', { exact: false }).waitFor();
      await dialog.getByRole('button', { name: '取消', exact: true }).click();
      dialog = await editUser(editor);
      await dialog.getByRole('navigation', { name: '权限页面' }).getByRole('button', { name: /^外发工令 / }).click();
      assert.equal(await dialog.getByRole('combobox', { name: '查看外发工令的个人调整', exact: true }).isEnabled(), false, 'own account is locked');
      await dialog.getByRole('button', { name: '查看工令的说明', exact: true }).hover();
      await editorPage.getByRole('tooltip').getByText('不能调整自己的个人权限', { exact: false }).waitFor();
      await dialog.getByRole('button', { name: '取消', exact: true }).click();
    });

    // ---- 10 用户对话框关闭确认 --------------------------------------------------------------------------------------
    await scenario('用户对话框有未保存授权改动时关闭会确认，继续编辑保留改动', async () => {
      await openUser(bare);
      await tab('权限');
      await permissionPage(userDialog(), 'Robot 项目');
      await chooseOverride(userDialog(), '查看项目', '扣减');
      await userDialog().getByRole('button', { name: '取消', exact: true }).click();
      await confirm().waitFor();
      await confirm().getByRole('button', { name: '继续编辑', exact: true }).click();
      assert.equal(await overrideSelect(userDialog(), '查看项目').getAttribute('aria-expanded') !== null, true);
      await page.waitForFunction(() => document.querySelector('.form-dialog')?.textContent.includes('扣减'));
      await userDialog().getByRole('button', { name: '取消', exact: true }).click();
      await confirm().getByRole('button', { name: '放弃并关闭', exact: true }).click();
      await userDialog().waitFor({ state: 'hidden' });
      assert.deepEqual(await overridesOf(bare), [], 'discarded edits were never saved');
    });

    // ---- 9 外发分工 ------------------------------------------------------------------------------------------------
    await scenario('移除某外发类型最后一名负责人需确认，空分工显示未指定', async () => {
      const type = await json('POST', '/outsource/settings/types', { code: 'PF-' + marker, name: '权限验收类型-' + marker, vendorIds: [] });
      await json('PUT', '/admin/users/' + target.id, { outsourceSendTypeIds: [type.id] });
      await openUser(target);
      const sendSelect = userDialog().getByRole('combobox', { name: '发送分工', exact: true });
      await sendSelect.waitFor();
      const importSelect = userDialog().getByRole('combobox', { name: '导入分工', exact: true });
      await importSelect.getByPlaceholder('未指定', { exact: true }).first().waitFor().catch(async () => {
        assert.match(await userDialog().innerText(), /未指定/);
      });
      assert.doesNotMatch(await userDialog().innerText(), /不限/);
      await userDialog().locator('.arco-form-item').filter({ hasText: '发送分工' }).locator('.arco-icon-hover.arco-select-view-icon, .arco-tag-close-btn').first().click();
      await userDialog().getByRole('button', { name: '保存用户', exact: true }).click();
      const dialog = page.getByRole('dialog').filter({ hasText: '确认移除最后一名负责人？' });
      await dialog.waitFor();
      await dialog.getByRole('button', { name: '继续编辑', exact: true }).click();
      const stored = await json('GET', '/admin/users/' + target.id + '/outsource-types');
      assert.deepEqual(stored.sendTypeIds, [type.id], 'cancelling the confirmation leaves the owner in place');
      await closeUserDialogDiscarding();
    });

    // ---- 8 公告下架与删除分离 ---------------------------------------------------------------------------------------
    await scenario('只有下架权限的账号能下架但不能删除已下架公告', async () => {
      const asEditor = async (method, url, data, expected = 200) => (await api(editorContext, method, url, data, editorAuth.accessToken, expected)).json().catch(() => ({}));
      const company = await json('POST', '/oem/companies', { name: '权限验收厂商-' + marker });
      const options = { companies: [company] };
      const draft = await asEditor('POST', '/announcements/manage', {
        title: '权限验收公告-' + marker, body: '正文', internalScope: 'ALL', externalScope: 'SELECTED',
        departmentIds: [], companyIds: [options.companies[0].id], createKey: crypto.randomUUID(),
      });
      await asEditor('POST', '/announcements/manage/' + draft.id + '/publish?version=' + draft.version);
      await editorPage.goto(s.base + '/oem/announcements');
      const manage = editorPage.getByRole('radio', { name: '管理', exact: true });
      if (await manage.count()) await manage.click(); else await editorPage.getByText('管理', { exact: true }).first().click();
      const rowFor = () => editorPage.getByRole('row').filter({ hasText: '权限验收公告-' + marker });
      await rowFor().waitFor();
      await rowFor().getByRole('button', { name: /更多操作/ }).click();
      const items = await editorPage.getByRole('menuitem').allInnerTexts();
      assert.ok(items.includes('下架'), 'withdraw is offered');
      assert.ok(!items.includes('删除'), 'delete is not offered without announcement:delete');
      await editorPage.keyboard.press('Escape');
      await asEditor('POST', '/announcements/manage/' + draft.id + '/withdraw');
      await api(editorContext, 'DELETE', '/announcements/manage/' + draft.id, undefined, editorAuth.accessToken, 403);
      await json('DELETE', '/announcements/manage/' + draft.id);
    });

    if (failures.length) throw new Error(failures.length + ' scenario(s) failed:\n' + failures.join('\n'));
    await editorContext.close();
  } catch (error) {
    if (page) await page.screenshot({ path: OUT + '/permission-flows-failure.png', fullPage: true }).catch(() => {});
    console.error(error.message);
    process.exitCode = 1;
  } finally {
    if (browser) await browser.close();
  }
})();
