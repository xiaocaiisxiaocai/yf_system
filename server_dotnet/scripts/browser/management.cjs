const {chromium}=require('playwright');
const {assert,OUT,s,record,login,api,navigate,action,track}=require(process.env.YF_BROWSER_SUPPORT_DIR+'/ui-lib.cjs');
(async()=>{let b,p;try{b=await require(process.env.YF_BROWSER_SUPPORT_DIR + '/shared-browser.cjs')(chromium);const c=await b.newContext({viewport:{width:1440,height:1000}});p=await c.newPage();track(p,'management');const auth=await login(p,'admin',s.adminPassword);await p.waitForURL(s.base+'/');
const roleName='UI自动验收角色-'+Date.now();let role;
await navigate(p,'/rbac/roles');
await record('内置角色删除入口停用且直接删除请求被拒绝',async()=>{
 const before=(await(await api(c,'GET','/admin/roles',undefined,auth.accessToken)).json()).list.filter(r=>r.isBuiltIn);
 assert(before.length>0,'built-in role fixtures must exist');
 for(const item of before){
  const builtInRow=p.getByRole('row').filter({hasText:item.name});await builtInRow.waitFor();
  // Row actions this row cannot use are rendered disabled, never left out (web/CLAUDE.md, ActionSlots).
  const remove=builtInRow.getByRole('button',{name:'删除',exact:true});
  assert.equal(await remove.count(),1);assert.equal(await remove.isDisabled(),true,item.name+' delete must be disabled');
  await api(c,'DELETE','/admin/roles/'+item.id,undefined,auth.accessToken,400);
 }
 const after=(await(await api(c,'GET','/admin/roles',undefined,auth.accessToken)).json()).list.filter(r=>r.isBuiltIn);
 assert.deepEqual(after,before,'rejected deletion must preserve every built-in role and permission');
});
await record('角色新增必填校验、取消和创建持久化',async()=>{
 await p.getByRole('button',{name:'新增角色',exact:true}).click();await p.getByRole('button',{name:'创建角色',exact:true}).click();await p.getByText('请输入名称',{exact:true}).waitFor();
 await p.getByRole('button',{name:'取消',exact:true}).click();await p.getByRole('button',{name:'新增角色',exact:true}).click();
 await p.getByPlaceholder('角色名称',{exact:true}).fill(roleName);await p.getByPlaceholder('选填',{exact:true}).fill('浏览器创建，准备变更');
 role=await action(p,'/admin/roles','POST',()=>p.getByRole('button',{name:'创建角色',exact:true}).click());await p.getByRole('row').filter({hasText:roleName}).waitFor();
});
const row=()=>p.getByRole('row').filter({hasText:roleName});
await record('角色编辑保存并重新读取',async()=>{
 await row().getByRole('button',{name:'编辑',exact:true}).click();await p.getByPlaceholder('选填',{exact:true}).fill('已通过浏览器编辑');
 await action(p,'/admin/roles/'+role.id,'PUT',()=>p.getByRole('button',{name:'保存角色',exact:true}).click());await row().getByText('已通过浏览器编辑').waitFor();
});
await row().getByRole('button',{name:'分配权限',exact:true}).click();

const drawer=p.locator('.arco-drawer');
const openPage=name=>drawer.getByRole('navigation',{name:'权限页面'}).getByRole('button',{name:new RegExp('^'+name+' ')}).click();
const box=name=>drawer.getByRole('checkbox',{name,exact:true});
const click=name=>box(name).locator('..').click();
const catalog=await(await api(c,'GET','/permissions',undefined,auth.accessToken)).json();
const idsOf=(...codes)=>codes.map(code=>{const found=catalog.find(x=>x.code===code);assert.ok(found,code);return found.id;}).sort((a,b)=>a-b);
const grants=async()=>(await(await api(c,'GET','/admin/roles',undefined,auth.accessToken)).json()).list.find(x=>x.id===role.id).permissionIds.sort((a,b)=>a-b);
const save=()=>action(p,'/admin/roles/'+role.id+'/authorization','PUT',()=>p.getByRole('button',{name:'保存权限',exact:true}).click());
const reopen=()=>row().getByRole('button',{name:'分配权限',exact:true}).click();

await record('按页面授权：查看单独授予、前提明确勾选与取消联动',async()=>{
 await openPage('Robot 项目');
 await drawer.getByRole('button',{name:'查看项目的说明',exact:true}).hover();
 await p.getByRole('tooltip').getByText('工作台',{exact:false}).waitFor();
 await p.screenshot({path:OUT+'/permission-pages.png',fullPage:true});
 await click('查看项目');
 assert.equal(await box('删除项目').isChecked(),false);
 await save();assert.deepEqual(await grants(),idsOf('project:view'));
 await reopen();
 assert.equal(await box('查看项目').isChecked(),true);
 await click('删除项目');await click('查看项目');
 await p.getByRole('button',{name:'确认移除',exact:true}).click();
 assert.equal(await box('删除项目').isChecked(),false);
 await openPage('外发工令');
 await click('导出工令');
 assert.equal(await box('查看工令').isChecked(),false,'selecting export must not silently grant list access');
 await drawer.getByRole('status').filter({hasText:'查看工令'}).first().waitFor();
 await click('查看工令');
 await save();assert.deepEqual(await grants(),idsOf('outsource:view','outsource:export'));
 await reopen();
});

await record('全选本页与清空本页保存回显',async()=>{
 await openPage('外发工令');
 const allOrderActions=await drawer.getByRole('checkbox').count();
 assert.ok(allOrderActions>9,'the expanded work-order permissions are available');
 await drawer.getByRole('button',{name:'全选本页',exact:true}).click();
 await save();assert.equal((await grants()).length,allOrderActions);
 await reopen();await openPage('外发工令');
 assert.equal(await box('删除工令').isChecked(),true);
 await drawer.getByRole('button',{name:'清空本页',exact:true}).click();
 await p.getByRole('button',{name:'确认移除',exact:true}).click();
 await save();assert.deepEqual(await grants(),[]);
 await reopen();
});

await record('角色单项权限授予和撤销保存',async()=>{
 await openPage('操作日志');await click('查看日志');
 await save();
 assert.deepEqual(await grants(),idsOf('log:view'));
 await reopen();await openPage('操作日志');await click('查看日志');
 await save();
 assert.deepEqual(await grants(),[]);
});

await record('用户权限页签按页面显示角色来源与数据范围',async()=>{
 const users=(await(await api(c,'GET','/admin/users?page=1&pageSize=100',undefined,auth.accessToken)).json()).list;
 const target=users.find(x=>x.employeeNo!=='admin'&&x.status==='ACTIVE');assert.ok(target,'an internal account fixture is required');
 await navigate(p,'/org/users');
 await p.getByRole('row').filter({hasText:target.employeeNo}).getByRole('button',{name:'编辑',exact:true}).click();
 const dialog=p.getByRole('dialog');
 await dialog.getByRole('tab',{name:'权限',exact:true}).click();
 await dialog.getByRole('navigation',{name:'权限页面'}).getByRole('button',{name:/^Robot 项目 /}).click();
 await dialog.getByRole('combobox',{name:'可查看的项目',exact:true}).waitFor();
 await dialog.getByRole('combobox',{name:'查看项目的个人调整',exact:true}).waitFor();
 await p.screenshot({path:OUT+'/permission-person.png',fullPage:true});
 await dialog.getByRole('button',{name:'取消',exact:true}).click();
 await dialog.waitFor({state:'hidden'});
 await navigate(p,'/rbac/roles');
});
for(const label of ['停用','启用'])await record('角色'+label+'和状态持久化',async()=>{
 await row().getByRole('button',{name:label,exact:true}).click();await action(p,'/admin/roles/'+role.id+'/status','PUT',()=>p.locator('.arco-popconfirm:visible').last().getByRole('button',{name:'确定',exact:true}).click());
 await row().getByRole('button',{name:label==='停用'?'启用':'停用',exact:true}).waitFor();
});
await record('角色删除和列表移除',async()=>{await row().getByRole('button',{name:'删除',exact:true}).click();await action(p,'/admin/roles/'+role.id,'DELETE',()=>p.locator('.arco-popconfirm:visible').last().getByRole('button',{name:'确定',exact:true}).click());await row().waitFor({state:'detached'});});
await navigate(p,'/org/depts');const deptName='UI验收事业部-'+Date.now();let dept;
await record('组织架构创建事业部和编辑',async()=>{
 await p.getByRole('button',{name:'新增事业部',exact:true}).click();await p.getByPlaceholder('请输入事业部名称').fill(deptName);
 dept=await action(p,'/admin/departments','POST',()=>p.getByRole('button',{name:'创建事业部',exact:true}).click());
 await p.getByText(deptName,{exact:true}).first().click();await p.getByRole('button',{name:'编辑事业部',exact:true}).click();
 await p.getByPlaceholder('请输入事业部名称').fill(deptName+'已编辑');await action(p,'/admin/departments/'+dept.id,'PUT',()=>p.getByRole('button',{name:'保存事业部',exact:true}).click());
 await p.getByText(deptName+'已编辑',{exact:true}).first().waitFor();
});
await record('组织架构停用、启用和无引用删除',async()=>{
 for(const verb of ['停用','启用']){
  await p.getByRole('button',{name:'更多',exact:true}).click();await p.getByRole('menuitem',{name:verb+'事业部',exact:true}).click();
  await action(p,'/admin/departments/'+dept.id+'/status','PUT',()=>p.locator('.arco-modal:visible').last().getByRole('button',{name:'确认'+verb,exact:true}).click());
  await p.locator('.org-view-detail-meta').getByText(verb,{exact:true}).waitFor();
 }
 await p.getByRole('button',{name:'更多',exact:true}).click();await p.getByRole('menuitem',{name:'删除事业部',exact:true}).click();
 await action(p,'/admin/departments/'+dept.id,'DELETE',()=>p.locator('.arco-modal:visible').last().getByRole('button',{name:'确认删除',exact:true}).click());await p.getByText(deptName+'已编辑',{exact:true}).first().waitFor({state:'detached'});
});
await navigate(p,'/logs');await p.getByRole('heading',{name:'操作日志',exact:true}).waitFor();await p.getByText('创建角色',{exact:true}).first().waitFor();
await p.screenshot({path:OUT+'/audit-crud.png',fullPage:true});await record('角色及组织操作在日志页面显示',async()=>{});
}catch(e){if(p){await p.screenshot({path:OUT+'/management-failure.png',fullPage:true}).catch(()=>{});console.log((await p.locator('body').innerText()).slice(-4500));}console.error(e.message);process.exitCode=1;}finally{if(b)await b.close();}})();
