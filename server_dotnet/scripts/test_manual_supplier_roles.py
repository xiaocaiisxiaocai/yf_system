"""Custom supplier-role checks; caller owns the disposable database and API."""
import secrets
from test_collaboration_contracts import _internal, _role, _password
from test_role_fixtures import _require_disposable_database


def run_manual_supplier_role_checks(admin, conn, check):
    _require_disposable_database(conn)
    roles = admin.call('GET', '/api/v1/admin/roles?pageSize=100')['list']
    built_in = next(role for role in roles if role['name'] == '供应商人员' and role['isBuiltIn'])
    root_role = next(role for role in roles if role['name'] == '系统管理员' and role['isBuiltIn'])
    supplier = admin.call('POST', '/api/v1/admin/suppliers', {'name': '手工角色-' + secrets.token_hex(4)})
    department = admin.call('POST', '/api/v1/admin/departments', {
        'name': '供应商账号管理组织-' + secrets.token_hex(4),
        'parentId': None,
        'sortNo': 0,
    })

    # Deliberately without file:preview so the delegation ceiling can still be observed below.
    account_operator_role = _role(admin, ['supplier:account', 'supplier:account_delete', 'role:manage', 'role:grant', 'project:view',
                                          'file:upload', 'file:download', 'message:create'])
    account_operator_password = _password()
    account_operator_employee = 'supplier_accounts_' + secrets.token_hex(4)
    account_operator_user = admin.call('POST', '/api/v1/admin/users', {
        'employeeNo': account_operator_employee,
        'password': account_operator_password,
        'realName': '供应商账号管理员',
        'email': account_operator_employee + '@example.invalid',
        'departmentId': department['id'],
        'roleId': account_operator_role,
    })
    with conn.cursor() as cursor:
        cursor.execute('UPDATE users SET must_change_password=0 WHERE id=%s', (account_operator_user['id'],))
    account_operator = admin.__class__(admin.base)
    account_operator.login(account_operator_employee, account_operator_password)
    visible_suppliers = account_operator.call('GET', '/api/v1/admin/suppliers?pageSize=100')
    account_operator.call('GET', f"/api/v1/admin/suppliers/{supplier['id']}")
    account_operator.call('GET', f"/api/v1/admin/suppliers/{supplier['id']}/accounts")
    account_operator.call('POST', '/api/v1/admin/suppliers', {'name': '越权供应商'}, expected=403)
    account_operator.call('PUT', f"/api/v1/admin/suppliers/{supplier['id']}", {'name': '越权改名'}, expected=403)
    check('supplier account permission can read suppliers and manage accounts without supplier mutation authority',
          any(row['id'] == supplier['id'] for row in visible_suppliers['list']))

    # No supplier-only code is exempt any more: every code in the supplier role must be within the
    # operator's own permissions (file:preview is the one the operator lacks).
    workflow_role = _role(admin, ['project:view', 'file:upload', 'file:download', 'message:create'])
    beyond_operator = _role(admin, ['project:view', 'file:preview'])
    operator_options = {role['id'] for role in account_operator.call('GET', '/api/v1/admin/supplier-role-options')}
    check('supplier role options keep the delegation ceiling',
          workflow_role in operator_options and beyond_operator not in operator_options)

    def operator_create(role_id, expected=200):
        return account_operator.call('POST', f"/api/v1/admin/suppliers/{supplier['id']}/accounts", {
            'employeeNo': 'delegated_' + secrets.token_hex(5), 'realName': '委派供应商账号',
            'email': 'delegated@example.invalid', 'password': _password(), 'roleId': role_id,
        }, expected=expected)

    delegated = operator_create(workflow_role)
    operator_create(beyond_operator, expected=403)
    permission_ids = {item['code']: item['id'] for item in account_operator.call('GET', '/api/v1/permissions')}
    account_operator.call('PUT', f'/api/v1/admin/roles/{workflow_role}/permissions', {
        'permissionIds': [permission_ids[code] for code in (
            'project:view', 'file:upload', 'file:download', 'message:create')],
    })
    account_operator.call('PUT', f"/api/v1/admin/supplier-accounts/{delegated['id']}/status", {'status': 'DISABLED'})
    reenabled = account_operator.call('PUT', f"/api/v1/admin/supplier-accounts/{delegated['id']}/status", {'status': 'ACTIVE'})
    check('supplier account operator can create and re-enable accounts within its own permissions',
          delegated['roleId'] == workflow_role and reenabled['status'] == 'ACTIVE')

    vendor_path = f"/api/v1/admin/suppliers/{supplier['id']}"
    account_path = f"/api/v1/admin/supplier-accounts/{delegated['id']}"
    account_operator.call('PUT', account_path + '/password', {'newPassword': _password()}, expected=403)
    account_operator.call('GET', vendor_path + '/accounts/export', expected=403)
    reset_role = _role(admin, ['supplier:reset_password', 'project:view', 'file:upload', 'file:download', 'message:create'])
    _, resetter = _internal(admin, admin.__class__, conn, reset_role, '供应商密码维护', department['id'])
    accounts = resetter.call('GET', vendor_path + '/accounts')
    resetter.call('PUT', account_path + '/password', {'newPassword': _password()})
    resetter.call('PUT', account_path + '/status', {'status': 'DISABLED'}, expected=403)
    resetter.call('POST', vendor_path + '/accounts', {
        'employeeNo': 'no_create_' + secrets.token_hex(4), 'password': _password(), 'roleId': workflow_role,
    }, expected=403)
    check('supplier password reset can be granted separately from creation and status',
          any(row['id'] == delegated['id'] for row in accounts))

    contact = admin.call('POST', vendor_path + '/contacts', {
        'name': '导出联络人', 'email': 'export-' + secrets.token_hex(4) + '@example.invalid', 'sortNo': 1,
    })
    for resource, code, other, item_id in (
            ('accounts', 'supplier:account_export', 'contacts', delegated['id']),
            ('contacts', 'supplier:contact_export', 'accounts', contact['id'])):
        _, exporter = _internal(admin, admin.__class__, conn, _role(admin, [code]), '单项导出', department['id'])
        exporter.call('GET', '/api/v1/admin/suppliers')
        exported = exporter.call('GET', f'{vendor_path}/{resource}/export')
        exporter.call('GET', f'{vendor_path}/{other}/export', expected=403)
        exporter.call('GET', f'{vendor_path}/{resource}', expected=403)
        check(f'supplier {resource} export is separately authorized', any(row['id'] == item_id for row in exported))

    protected_password = _password()
    protected_employee = 'protected_' + secrets.token_hex(5)
    protected = admin.call('POST', f"/api/v1/admin/suppliers/{supplier['id']}/accounts", {
        'employeeNo': protected_employee, 'password': protected_password, 'roleId': beyond_operator,
    })
    with conn.cursor() as cursor:
        cursor.execute('SELECT password_hash,status FROM users WHERE id=%s', (protected['id'],))
        protected_hash, protected_status = cursor.fetchone()
    account_operator.call('PUT', f"/api/v1/admin/supplier-accounts/{protected['id']}/status",
                          {'status': 'DISABLED'}, expected=403)
    resetter.call('PUT', f"/api/v1/admin/supplier-accounts/{protected['id']}/password",
                  {'newPassword': _password()}, expected=403)
    account_operator.call('DELETE', f"/api/v1/admin/supplier-accounts/{protected['id']}", expected=403)
    with conn.cursor() as cursor:
        cursor.execute('SELECT employee_no,password_hash,status FROM users WHERE id=%s', (protected['id'],))
        protected_after = cursor.fetchone()
        cursor.execute('SELECT role_id FROM user_roles WHERE user_id=%s', (protected['id'],))
        protected_role_after = cursor.fetchone()[0]
    check('supplier account mutations enforce the target role delegation ceiling atomically',
          protected_after == (protected_employee, protected_hash, protected_status)
          and protected_role_after == beyond_operator)

    def create(role_id=None, expected=200):
        body = {'employeeNo': 'manual_' + secrets.token_hex(5), 'password': _password()}
        if role_id is not None: body['roleId'] = role_id
        return admin.call('POST', f"/api/v1/admin/suppliers/{supplier['id']}/accounts", body, expected=expected)

    # Simulate the new-installation missing-default case without destroying fixtures
    # needed by the broader regression suite. Restore its metadata in finally.
    with conn.cursor() as cursor:
        cursor.execute('UPDATE roles SET is_built_in=0 WHERE id=%s', (built_in['id'],))
    try:
        roles_before_missing_default = admin.call('GET', '/api/v1/admin/roles?pageSize=100')
        create(expected=400)
        roles_after_missing_default = admin.call('GET', '/api/v1/admin/roles?pageSize=100')
        check('missing default supplier role rejects account creation without recreating roles',
              roles_after_missing_default['total'] == roles_before_missing_default['total']
              and {role['id'] for role in roles_after_missing_default['list']}
              == {role['id'] for role in roles_before_missing_default['list']})
    finally:
        with conn.cursor() as cursor:
            cursor.execute('UPDATE roles SET is_built_in=1 WHERE id=%s', (built_in['id'],))
    safe = _role(admin, ['project:view'])
    unsafe = _role(admin, ['role:manage'])
    options = admin.call('GET', '/api/v1/admin/supplier-role-options')
    ids = {role['id'] for role in options}
    check('supplier role options include safe custom roles and exclude administration roles',
          safe in ids and unsafe not in ids and root_role['id'] not in ids)
    create(unsafe, expected=400)
    create(root_role['id'], expected=400)
    account = create(safe)
    saved = next(row for row in admin.call('GET', f"/api/v1/admin/suppliers/{supplier['id']}/accounts") if row['id'] == account['id'])
    safe_role_view = next(role for role in admin.call('GET', '/api/v1/admin/roles?pageSize=100')['list'] if role['id'] == safe)
    check('supplier account creation persists its selected custom role',
          account['roleId'] == safe == saved['roleId'] and saved['roleName']
          and safe_role_view['supplierRestricted'] is True)
    admin.call('PUT', f"/api/v1/admin/supplier-accounts/{account['id']}/status", {'status': 'DISABLED'})
    permissions = {item['code']: item['id'] for item in admin.call('GET', '/api/v1/permissions')}
    admin.call('PUT', f'/api/v1/admin/roles/{safe}/permissions', {'permissionIds': [permissions['role:manage']]}, expected=400)
    admin.call('PUT', f'/api/v1/admin/roles/{safe}/status', {'status': 'DISABLED'})
    admin.call('PUT', f"/api/v1/admin/supplier-accounts/{account['id']}/status", {'status': 'ACTIVE'}, expected=400)
    admin.call('PUT', f'/api/v1/admin/roles/{safe}/status', {'status': 'ACTIVE'})
    active = admin.call('PUT', f"/api/v1/admin/supplier-accounts/{account['id']}/status", {'status': 'ACTIVE'})
    check('supplier roles cannot gain admin privileges and activation requires a safe active role', active['status'] == 'ACTIVE')
