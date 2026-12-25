"""Exercise real backup/restore clients against owned local schemas, never IIS."""
import hashlib
import html
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile
from urllib.parse import unquote, urlsplit
import uuid

if not __debug__:
    raise SystemExit("Do not run the maintenance suite with Python assertions disabled (-O/PYTHONOPTIMIZE).")

import pymysql

source = Path(__file__).resolve().parents[2]
test_root = source / ".artifacts" / "tests"
test_temp_root = test_root / "tmp"
test_temp_root.mkdir(parents=True, exist_ok=True)
url = urlsplit(os.environ.get("YF_TEST_DATABASE_URL", ""))
if url.scheme != "mysql" or url.hostname not in ("localhost", "127.0.0.1", "::1"):
    raise SystemExit("Set YF_TEST_DATABASE_URL to an explicit local test-management connection")
connection = pymysql.connect(host=url.hostname, port=url.port or 3306,
                             user=unquote(url.username or ""), password=unquote(url.password or ""),
                             charset="utf8mb4", autocommit=True)
schemas = ["yf_test_maintenance_" + secrets.token_hex(8) for _ in range(4)]
created = []
report = None
try:
    with connection.cursor() as cursor:
        for schema in schemas:
            cursor.execute(f"CREATE DATABASE `{schema}` CHARACTER SET utf8mb4")
            created.append(schema)
        cursor.execute(f"CREATE TABLE `{schemas[0]}`.evidence(id INT PRIMARY KEY,content TEXT,payload LONGBLOB)")
        payload = bytes(range(256)) * 100
        cursor.execute(f"INSERT INTO `{schemas[0]}`.evidence VALUES(1,%s,%s)", ("中文备份；quotes ' \"", payload))
        cursor.execute(f"CREATE TABLE `{schemas[0]}`.system_configs(cfg_key VARCHAR(100) PRIMARY KEY,cfg_value TEXT NOT NULL)")
        cursor.execute(f"INSERT INTO `{schemas[0]}`.system_configs VALUES('oem.storage.reconcile_required','')")
        # Definitions owned by an account that does not exist where the backup is restored, and data that looks like one.
        absent = "DEFINER=`yf_absent_definer`@`192.0.2.1`"
        cursor.execute(f"INSERT INTO `{schemas[0]}`.evidence VALUES(2,%s,NULL)", (f"x\nCREATE {absent} PROCEDURE p()",))
        cursor.execute(f"USE `{schemas[0]}`")
        cursor.execute(f"CREATE {absent} TRIGGER kept_trigger BEFORE UPDATE ON evidence FOR EACH ROW SET NEW.payload=NULL")
        cursor.execute(f"CREATE {absent} PROCEDURE kept_routine() SELECT 1")
        cursor.execute(f"CREATE {absent} EVENT kept_schedule ON SCHEDULE EVERY 1 DAY STARTS CURRENT_TIMESTAMP + INTERVAL 1 DAY DO SET @x=1")
        cursor.execute(f"CREATE {absent} SQL SECURITY INVOKER VIEW kept_view AS SELECT id FROM evidence")
        # The records a restore onto a reused OEM root compares the files with.
        recorded_oem_file, later_oem_file = str(uuid.uuid4()), str(uuid.uuid4())
        cursor.execute(f"CREATE TABLE `{schemas[0]}`.oem_transfer_files(id INT PRIMARY KEY,stored_name CHAR(36) NOT NULL,payload_status VARCHAR(32) NOT NULL)")
        cursor.execute(f"INSERT INTO `{schemas[0]}`.oem_transfer_files VALUES(1,%s,'AVAILABLE')", (recorded_oem_file,))
        cursor.execute(f"CREATE TABLE `{schemas[0]}`.oem_upload_sessions(id VARCHAR(36) PRIMARY KEY,status VARCHAR(16) NOT NULL)")
        cursor.execute(f"CREATE PROCEDURE `{schemas[2]}`.keep_procedure() SELECT 'preserve-procedure'")
        cursor.execute(f"""CREATE EVENT `{schemas[2]}`.keep_event
                        ON SCHEDULE EVERY 1 DAY STARTS CURRENT_TIMESTAMP + INTERVAL 1 DAY
                        DO SET @yf_maintenance_guard = 1""")
        cursor.execute("""SELECT ROUTINE_DEFINITION FROM information_schema.routines
                        WHERE routine_schema=%s AND routine_name='keep_procedure'""", (schemas[2],))
        procedure_before = cursor.fetchone()[0]
        cursor.execute("""SELECT event_definition,status FROM information_schema.events
                        WHERE event_schema=%s AND event_name='keep_event'""", (schemas[2],))
        event_before = cursor.fetchone()
    with tempfile.TemporaryDirectory(prefix="yf_maintenance_", dir=test_temp_root) as directory:
        root = Path(directory)
        app = root / "application"
        (app / "wwwroot").mkdir(parents=True)
        (app / "Yf.Api.dll").write_bytes(b"isolated application payload")
        config_path = root / "source.json"
        web_config = f"""<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <location path="." inheritInChildApplications="false">
    <system.webServer>
      <handlers><add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" /></handlers>
      <aspNetCore processPath="dotnet" arguments=".\\Yf.Api.dll" hostingModel="inprocess" stdoutLogEnabled="false">
        <environmentVariables>
          <environmentVariable name="YF_CONFIG_PATH" value="{html.escape(str(config_path), quote=True)}" />
          <environmentVariable name="ASPNETCORE_ENVIRONMENT" value="Production" />
        </environmentVariables>
      </aspNetCore>
    </system.webServer>
  </location>
</configuration>
"""
        (app / "web.config").write_text(web_config, encoding="utf-8")
        (app / "wwwroot/index.html").write_text("<p>本机隔离恢复</p>", encoding="utf-8")
        storage = root / "source-storage"
        (storage / "files").mkdir(parents=True)
        (storage / "files/中文 file.bin").write_bytes(payload)
        (storage / "empty-directory").mkdir()
        # The live OEM root is never backed up; Restore may reuse it for reconciliation.
        live_oem = root / "oem-live"
        for name, content in ((recorded_oem_file, b"live oem content"), (later_oem_file, b"uploaded after the backup")):
            (live_oem / "available" / name[:2]).mkdir(parents=True, exist_ok=True)
            (live_oem / "available" / name[:2] / name).write_bytes(content)
        (root / "oem-fixture.json").write_text(
            json.dumps({"recorded": recorded_oem_file, "later": later_oem_file}), encoding="utf-8")
        def quote(value):
            return '"' + str(value).replace('"', '""') + '"'
        for name, schema, path in (("source", schemas[0], storage),
                                   ("target", schemas[1], root / "target-storage"),
                                   ("second", schemas[1], root / "second-storage"),
                                   ("guarded", schemas[2], root / "guarded-storage"),
                                   ("reuse", schemas[3], root / "reuse-storage")):
            cs = (f"Server={quote(url.hostname)};Port={url.port or 3306};Database={schema};"
                  f"User ID={quote(unquote(url.username or ''))};Password={quote(unquote(url.password or ''))};SslMode=Preferred")
            app_config = {
                "ConnectionString": cs, "StorageRoot": str(path),
                "WebBaseUrl": "https://isolated.invalid", "CookieSecure": True
            }
            if name == "reuse":
                app_config["OemStorageRoot"] = str(live_oem)
            (root / (name + ".json")).write_text(json.dumps({"App": app_config}), encoding="utf-8")
        command = ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                   str(source / "server_dotnet/scripts/test-maintenance.ps1"), "-FixtureRoot", str(root)]
        child_env = os.environ.copy()
        # A Python child of PowerShell 7 may inherit incompatible PS7 modules.
        # Keep this change in the Windows PowerShell 5.1 test process only.
        child_env["PSModulePath"] = os.pathsep.join([
            str(Path(os.environ["WINDIR"]) / "System32/WindowsPowerShell/v1.0/Modules"),
            str(Path(os.environ["ProgramFiles"]) / "WindowsPowerShell/Modules"),
        ])
        try:
            result = subprocess.run(command, env=child_env, capture_output=True, text=True,
                                    encoding="utf-8", errors="replace", timeout=1800)
        except subprocess.TimeoutExpired:
            raise SystemExit("Maintenance PowerShell fixture timed out after 1800 seconds")
        print(result.stdout, end="")
        if result.returncode:
            # The script suppresses database diagnostics that could contain credentials.
            print(result.stderr)
            raise SystemExit(result.returncode)
        with connection.cursor() as cursor:
            for schema in schemas[:2]:
                cursor.execute(f"SELECT content,payload FROM `{schema}`.evidence WHERE id=1")
                text, recovered = cursor.fetchone()
                assert text == "中文备份；quotes ' \"" and recovered == payload
                cursor.execute(f"SELECT content FROM `{schema}`.evidence WHERE id=2")
                assert cursor.fetchone()[0] == f"x\nCREATE {absent} PROCEDURE p()"
            cursor.execute("SELECT CURRENT_USER()")
            restoring_account = cursor.fetchone()[0]
            for schema, expected in ((schemas[0], "yf_absent_definer@192.0.2.1"), (schemas[1], restoring_account)):
                cursor.execute("""SELECT trigger_name,definer FROM information_schema.triggers WHERE trigger_schema=%s
                                UNION ALL SELECT routine_name,definer FROM information_schema.routines WHERE routine_schema=%s
                                UNION ALL SELECT event_name,definer FROM information_schema.events WHERE event_schema=%s
                                UNION ALL SELECT table_name,definer FROM information_schema.views WHERE table_schema=%s""", (schema,) * 4)
                assert dict(cursor.fetchall()) == dict.fromkeys(
                    ("kept_trigger", "kept_routine", "kept_schedule", "kept_view"), expected), "Unexpected definers after restore"
            for schema in (schemas[1], schemas[3]):
                cursor.execute(f"SELECT cfg_value FROM `{schema}`.system_configs WHERE cfg_key='oem.storage.reconcile_required'")
                assert cursor.fetchone()[0] == "RESTORED", "Restore did not mark OEM storage for reconciliation"
            cursor.execute(f"SELECT cfg_value FROM `{schemas[0]}`.system_configs WHERE cfg_key='oem.storage.reconcile_required'")
            assert cursor.fetchone()[0] == "", "Backup changed the source OEM reconcile marker"
            cursor.execute("""SELECT ROUTINE_DEFINITION FROM information_schema.routines
                            WHERE routine_schema=%s AND routine_name='keep_procedure'""", (schemas[2],))
            assert cursor.fetchone()[0] == procedure_before
            cursor.execute("""SELECT event_definition,status FROM information_schema.events
                            WHERE event_schema=%s AND event_name='keep_event'""", (schemas[2],))
            assert cursor.fetchone() == event_before
        assert (root / "target-storage/empty-directory").is_dir()
        report = {"realMySqlBackupRestore": True, "originalSchemaUnchanged": True,
                  "restoredUnicodeAndBinaryExact": True, "emptyDirectoryPreserved": True,
                  "tablelessRoutineAndEventPreserved": True,
                  "definersReplacedByRestoringAccount": True,
                  "payloadSha256": hashlib.sha256(payload).hexdigest(),
                  "targetIisTested": False}
finally:
    # Each owned schema is dropped independently so one failure cannot leave the others behind.
    cleanup_errors = []
    for schema in created:
        try:
            if not schema.startswith("yf_test_maintenance_"):
                raise RuntimeError("Unexpected cleanup schema")
            with connection.cursor() as cursor:
                cursor.execute(f"DROP DATABASE `{schema}`")
        except Exception as error:  # noqa: BLE001 - keep cleaning, report below
            cleanup_errors.append(f"{schema}: {type(error).__name__}")
    try:
        connection.close()
    except Exception as error:  # noqa: BLE001
        cleanup_errors.append(f"close: {type(error).__name__}")
    if cleanup_errors:
        print("CLEANUP FAILURE " + "; ".join(cleanup_errors))
    else:
        print("Owned maintenance test schemas removed")

if cleanup_errors:
    raise SystemExit("Maintenance cleanup failed: " + "; ".join(cleanup_errors))

if report is None:
    raise RuntimeError("Maintenance checks completed without evidence")
report_path = test_root / "maintenance-results.json"
report_path.parent.mkdir(parents=True, exist_ok=True)
report_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
print("PASS real database rows, UTF-8 and binary bytes; IIS was not used")
