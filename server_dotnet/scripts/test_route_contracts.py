"""HTTP authorization and recently added route contracts on owned fixtures."""

import json
from pathlib import Path
import re
import secrets

from test_business_acceptance import _create_project
from test_project_remediation import _new_internal, _new_role, _new_supplier, _section


ROOT = Path(__file__).resolve().parents[2]
PUBLIC_OPERATIONS = {
    ("POST", "/api/v1/auth/login"),
    ("POST", "/api/v1/auth/logout"),
    ("POST", "/api/v1/auth/refresh"),
    ("POST", "/api/v1/oem/auth/login"),
    ("POST", "/api/v1/oem/auth/logout"),
    ("POST", "/api/v1/oem/auth/refresh"),
}
HTTP_METHODS = {"get", "post", "put", "delete", "patch"}


def _concrete_path(path):
    values = {
        "id": "1",
        "groupId": "1",
        "jobId": "1",
        "copyId": "1",
        "messageId": "1",
        "imageId": "1",
        "sessionId": "00000000-0000-0000-0000-000000000001",
        "index": "0",
        "handle": "invalid-handle",
    }
    return re.sub(r"\{([^}]+)\}", lambda match: values.get(match.group(1), "1"), path)


def run_anonymous_route_contracts(anonymous, check):
    contract = json.loads(
        (ROOT / "server_dotnet/tests/Contracts/openapi-v1.json").read_text(encoding="utf-8")
    )
    checked = 0
    for path, operations in contract["paths"].items():
        for method in operations:
            if method not in HTTP_METHODS or (method.upper(), path) in PUBLIC_OPERATIONS:
                continue
            response = anonymous.call(method.upper(), _concrete_path(path), expected=401)
            if response.get("code") not in {40101, 40102}:
                raise AssertionError(f"anonymous route did not return the auth contract: {method} {path}")
            checked += 1
    check("all OpenAPI operations outside the public auth allowlist reject anonymous access", checked > 0)


def _work_order_read_contracts(admin, Client, conn, check, section_id):
    """Use one unprivileged session for grants, revocations and independent reads."""
    role = _new_role(admin, ["outsource:view"])
    _, reader = _new_internal(admin, Client, conn, role, "工令只读验收", section_id)
    vendor = admin.call("POST", "/api/v1/oem/companies", {
        "name": "工令只读验收厂商-" + secrets.token_hex(4),
    })
    sheet = f"/api/v1/outsource/contacts/vendors/{vendor['id']}"
    actions = {p["code"]: p["id"] for p in admin.call("GET", "/api/v1/permissions")}

    def grant(*codes):
        admin.call("PUT", f"/api/v1/admin/roles/{role}/permissions", {
            "permissionIds": [actions[code] for code in codes],
        })
        check("live permissions match " + (", ".join(codes) or "no grants"),
              sorted(reader.call("GET", "/api/v1/auth/profile")["permissions"]) == sorted(codes))

    profile = reader.call("GET", "/api/v1/auth/profile")
    page = reader.call("GET", "/api/v1/outsource/items")
    fields = reader.call("GET", "/api/v1/outsource/fields")["fields"]
    keys = {field["key"] for field in fields}
    check("view-only work orders expose a read-only list without file or spec columns",
          profile["permissions"] == ["outsource:view"] and isinstance(page["list"], list)
          and "workOrderNo" in keys and not keys.intersection({"files", "functionSpec"})
          and all(field["canEdit"] is False for field in fields))
    for path in ("/api/v1/announcements", "/api/v1/outsource/contacts/vendors", sheet + "/sheet",
                 sheet + "/export", "/api/v1/outsource/items/export", "/api/v1/outsource/mails",
                 "/api/v1/outsource/sync-status"):
        reader.call("GET", path, expected=403)
    reader.call("POST", "/api/v1/outsource/items/export", {}, expected=403)
    check("work-order viewing grants no contacts, exports, announcements, mail or sync details", True)

    grant("outsource:contact_view")
    reader.call("GET", "/api/v1/outsource/items", expected=403)
    read_only_sheet = reader.call("GET", sheet + "/sheet")
    reader.call("GET", sheet + "/export", expected=403)
    check("contact sheet reading is independent of work orders, export and maintenance",
          read_only_sheet["vendorId"] == vendor["id"] and read_only_sheet["canManage"] is False)
    grant("outsource:contact_view", "outsource:contact_export")
    workbook, _ = reader.call("GET", sheet + "/export", raw=True)
    check("explicit contact sheet export returns a workbook", workbook.startswith(b"PK"))
    grant("announcement:view")
    reader.call("GET", sheet + "/sheet", expected=403)
    reader.call("GET", sheet + "/export", expected=403)
    reader.call("GET", "/api/v1/announcements/manage", expected=403)
    check("a reader can open addressed announcements without announcement management",
          isinstance(reader.call("GET", "/api/v1/announcements")["list"], list))
    grant()
    reader.call("GET", "/api/v1/announcements", expected=403)
    check("announcement read revocation takes effect in the same session", True)


def run_recent_route_contracts(admin, Client, conn, check):
    suffix = secrets.token_hex(5)
    section_id = _section(admin, suffix)
    _work_order_read_contracts(admin, Client, conn, check, section_id)
    role_id = _new_role(admin, ["project:view", "project:create", "message:create"])
    actor_user, actor = _new_internal(admin, Client, conn, role_id, "路由合同成员", section_id)
    transfer_role_id = _new_role(
        admin, ["project:view", "project:transfer"]
    )
    transfer_user, transfer_actor = _new_internal(
        admin, Client, conn, transfer_role_id, "路由合同转移员", section_id
    )
    supplier, _, supplier_actor = _new_supplier(admin, Client, conn)
    project = _create_project(
        actor, admin, conn, supplier["id"], "路由合同项目-" + suffix
    )
    project_id = project["id"]

    actor.call("GET", "/api/v1/project-owner-options", expected=403)
    owners = transfer_actor.call("GET", "/api/v1/project-owner-options")
    supplier_actor.call("GET", "/api/v1/project-owner-options", expected=403)
    check("project owner options require transfer permission and reject supplier accounts",
          any(item["id"] == actor_user["id"] for item in owners))

    actor.call(
        "PUT",
        f"/api/v1/projects/{project_id}/responsible",
        {"responsibleUserId": transfer_user["id"]},
        expected=403,
    )
    # Holding project:transfer is not enough for someone else's project outside one's organization.
    transfer_actor.call(
        "PUT",
        f"/api/v1/projects/{project_id}/responsible",
        {"responsibleUserId": transfer_user["id"]},
        expected=403,
    )
    # An explicit project:delete grant is a deletion override only: it never makes someone a transferer.
    delete_role_id = _new_role(admin, ["project:view", "project:transfer", "project:delete"])
    delete_user, delete_actor = _new_internal(
        admin, Client, conn, delete_role_id, "路由合同删除授权员", section_id
    )
    admin.call("PUT", f"/api/v1/admin/users/{delete_user['id']}/data-scopes",
               {"scopes": [{"domain": "project", "scope": "ALL"}]})
    seen_by_delete_holder = delete_actor.call("GET", f"/api/v1/projects/{project_id}")
    denied = delete_actor.call(
        "PUT",
        f"/api/v1/projects/{project_id}/responsible",
        {"responsibleUserId": transfer_user["id"]},
        expected=403,
    )
    seen_by_admin = admin.call("GET", f"/api/v1/projects/{project_id}")
    check("an explicit project:delete grant does not allow transferring someone else's project",
          seen_by_delete_holder["canTransfer"] is False and seen_by_admin["canTransfer"] is True
          and "仅项目负责人、所属组织主管或系统管理员" in denied.get("message", ""))
    transferred = admin.call(
        "PUT",
        f"/api/v1/projects/{project_id}/responsible",
        {"responsibleUserId": transfer_user["id"]},
    )
    check("responsible transfer requires transfer permission and owner, leader or administrator authority",
          transferred["responsibleUserId"] == transfer_user["id"])
    # Hand it back so the original owner can keep writing below.
    admin.call("PUT", f"/api/v1/projects/{project_id}/responsible", {"responsibleUserId": actor_user["id"]})

    dictionary = admin.call("POST", "/api/v1/project-dictionaries", {
        "type": "PRIORITY",
        "name": "路由合同优先级-" + suffix,
        "parentId": None,
        "sortNo": 9876,
        "enabled": True,
    })
    updated_payload = {
        "type": "PRIORITY",
        "name": dictionary["name"] + "-更新",
        "parentId": None,
        "sortNo": 9877,
        "enabled": False,
    }
    actor.call("PUT", f"/api/v1/project-dictionaries/{dictionary['id']}", updated_payload, expected=403)
    updated = admin.call("PUT", f"/api/v1/project-dictionaries/{dictionary['id']}", updated_payload)
    actor.call("DELETE", f"/api/v1/project-dictionaries/{dictionary['id']}", expected=403)
    deleted = admin.call("DELETE", f"/api/v1/project-dictionaries/{dictionary['id']}")
    check("dictionary update and delete require dict management permission",
          updated["name"] == updated_payload["name"] and not updated["enabled"]
          and deleted == {})

    actor.call("GET", "/api/v1/robot-part-supplier-options", expected=403)
    supplier_options = admin.call("GET", "/api/v1/robot-part-supplier-options")
    check("robot-part supplier options require dict management permission",
          any(item["id"] == supplier["id"] for item in supplier_options))

    # Creating the project started it, so the responsible user can post right away.
    message = actor.call("POST", f"/api/v1/projects/{project_id}/messages", {
        "content": "路由合同消息-" + suffix,
    })
    receipts = actor.call(
        "GET", f"/api/v1/projects/{project_id}/message-receipts?ids={message['id']}"
    )
    check("project message receipt summary is available to a project participant",
          len(receipts) == 1 and receipts[0]["id"] == message["id"])

    actor.call("POST", f"/api/v1/projects/{project_id}/copy", {
        "name": "复制独立授权检查-" + suffix, "idempotencyKey": secrets.token_hex(16),
    }, expected=403)
    history = actor.call("GET", f"/api/v1/projects/{project_id}/copy-history")
    check("project copy history route returns an empty typed history for a new owned project",
          history["source"] is None and history["copies"] == [])

    with conn.cursor() as cursor:
        cursor.execute(
            "SELECT c.id,c.source_project_id,p.supplier_id FROM project_copies c "
            "JOIN projects p ON p.id=c.source_project_id ORDER BY c.id DESC LIMIT 1"
        )
        latest_copy = cursor.fetchone()
    if latest_copy is None:
        raise AssertionError("background copy fixture must run before recent route contracts")
    copy_id, source_project_id, copy_supplier_id = latest_copy
    if copy_supplier_id == supplier["id"]:
        raise AssertionError("background copy fixture must belong to another supplier")
    source_history = admin.call("GET", f"/api/v1/projects/{source_project_id}/copy-history")
    copy_files = admin.call("GET", f"/api/v1/project-copies/{copy_id}/files?page=1&pageSize=20")
    # Every internal account sees every project; another supplier sees neither side of the copy.
    colleague_files = actor.call("GET", f"/api/v1/project-copies/{copy_id}/files?page=1&pageSize=20")
    supplier_actor.call("GET", f"/api/v1/project-copies/{copy_id}/files?page=1&pageSize=20", expected=404)
    check("copy history and file mappings are exposed only when both projects are visible",
          any(item["copyId"] == copy_id for item in source_history["copies"])
          and copy_files["total"] >= 1 and colleague_files["total"] == copy_files["total"])

    actor.call("POST", "/api/v1/admin/system/mail-retry", expected=403)
    supplier_actor.call("POST", "/api/v1/admin/system/mail-retry", expected=403)
    retried = admin.call("POST", "/api/v1/admin/system/mail-retry")
    with conn.cursor() as cursor:
        cursor.execute(
            "SELECT detail FROM audit_logs WHERE action='EMAIL_RETRY_NOW' ORDER BY id DESC LIMIT 1"
        )
        retry_audit = cursor.fetchone()
    check("mail retry-now requires explicit mail retry permission and is audited",
          isinstance(retried.get("rescheduled"), int) and retried["rescheduled"] >= 0
          and retry_audit is not None
          and json.loads(retry_audit[0])["rescheduled"] == retried["rescheduled"])
