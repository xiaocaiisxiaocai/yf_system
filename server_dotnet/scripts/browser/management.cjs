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

await record('查看项单独勾选、模块标题整组勾选及保存回显',async()=>{
 const drawer=p.locator('.arco-drawer');
 const permissions=await(await api(c,'GET','/permissions',undefined,auth.accessToken)).json();
 const view=permissions.find(x=>x.code==='project:view');assert.ok(view);
 const dependents=permissions.filter(x=>x.parentId===view.id);assert.ok(dependents.length>1);
 const checkbox=name=>drawer.getByText(name,{exact:true}).locator('xpath=ancestor::*[@role="treeitem"][1]').getByRole('checkbox');
 const click=name=>checkbox(name).locator('..').click();
 const partial=name=>checkbox(name).evaluate(el=>el.closest('label').classList.contains('arco-checkbox-indeterminate'));
 const grants=async()=>(await(await api(c,'GET','/admin/roles',undefined,auth.accessToken)).json()).list.find(x=>x.id===role.id).permissionIds.sort((a,b)=>a-b);
 const save=()=>action(p,'/admin/roles/'+role.id+'/authorization','PUT',()=>p.getByRole('button',{name:'保存权限',exact:true}).click());
 const reopen=()=>row().getByRole('button',{name:'分配权限',exact:true}).click();
 // 勾选查看只授予查看本身，并显示为已勾选而不是半选。
 await click(view.name);
 for(const child of dependents)assert.equal(await checkbox(child.name).isChecked(),false,child.name);
 await save();assert.deepEqual(await grants(),[view.id]);
 await reopen();
 assert.equal(await checkbox(view.name).isChecked(),true);assert.equal(await partial(view.name),false);
 // 取消查看会一并取消依赖它的操作。
 await click(dependents[0].name);await click(view.name);
 assert.equal(await checkbox(dependents[0].name).isChecked(),false);
 // 模块标题仍可整组勾选，部分勾选时显示半选。
 const heading='ODM/OEM工令协作';
 const module=permissions.find(x=>x.code==='oem');assert.ok(module);
 const actions=permissions.filter(x=>x.parentId===module.id);assert.ok(actions.length>1);
 await click(heading);
 for(const item of actions)assert.equal(await checkbox(item.name).isChecked(),true,item.name);
 await click(actions[0].name);
 assert.equal(await partial(heading),true);
 await save();assert.deepEqual(await grants(),actions.slice(1).map(x=>x.id).sort((a,b)=>a-b));
 await reopen();
 assert.equal(await partial(heading),true);
 await checkbox(heading).locator('..').click({trial:true});
 await p.screenshot({path:OUT+'/permission-parent-partial.png',fullPage:true});
 await click(heading);
 assert.equal(await checkbox(actions[0].name).isChecked(),true);
 await click(heading);
 for(const item of actions)assert.equal(await checkbox(item.name).isChecked(),false,item.name+' cleared');
 await save();assert.deepEqual(await grants(),[]);
 await reopen();
});

await record('角色单项权限授予和撤销保存',async()=>{
 const drawer=p.locator('.arco-drawer');await drawer.getByRole('treeitem',{name:'日志查看',exact:true}).getByRole('checkbox').locator('..').click();
 await action(p,'/admin/roles/'+role.id+'/authorization','PUT',()=>p.getByRole('button',{name:'保存权限',exact:true}).click());
 let r=await(await api(c,'GET','/admin/roles',undefined,auth.accessToken)).json();assert.equal(r.list.find(x=>x.id===role.id).permissionIds.length,1);
 await row().getByRole('button',{name:'分配权限',exact:true}).click();await drawer.getByRole('treeitem',{name:'日志查看',exact:true}).getByRole('checkbox').locator('..').click();
 await action(p,'/admin/roles/'+role.id+'/authorization','PUT',()=>p.getByRole('button',{name:'保存权限',exact:true}).click());
 r=await(await api(c,'GET','/admin/roles',undefined,auth.accessToken)).json();assert.equal(r.list.find(x=>x.id===role.id).permissionIds.length,0);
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
