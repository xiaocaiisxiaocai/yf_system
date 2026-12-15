"""Black-box safety/reporting checks; reject before any restore, build or database access."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import unittest


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "server_dotnet/scripts/verify-all.ps1"


class VerificationConfigurationContracts(unittest.TestCase):
    def test_web_quality_configuration_is_explicit(self):
        web = ROOT / "web"
        package = json.loads((web / "package.json").read_text(encoding="utf-8"))
        lint = package["scripts"]["lint"]
        self.assertIn("--deny-warnings", lint)
        bundled = {"dayjs", "docx-preview", "exceljs", "lodash", "pako", "pptx-preview", "tinycolor2", "xlsx"}
        self.assertTrue(bundled.issubset(package["dependencies"]))
        self.assertEqual(
            bundled,
            set(package["yfDependencyPolicy"]["bundledPreviewRuntimeDependencies"]),
        )
        self.assertIn("bundled into production", package["yfDependencyPolicy"]["reason"])

        oxlint = json.loads((web / ".oxlintrc.json").read_text(encoding="utf-8"))
        self.assertEqual("error", oxlint["rules"]["react-hooks/exhaustive-deps"])
        self.assertEqual("error", oxlint["rules"]["react/no-array-index-key"])
        for name in ("tsconfig.app.json", "tsconfig.node.json"):
            config = (web / name).read_text(encoding="utf-8")
            self.assertRegex(config, r'"strict"\s*:\s*true')

        vite = (web / "vite.config.ts").read_text(encoding="utf-8")
        self.assertIn("chunkSizeWarningLimit: 600", vite)
        self.assertIn("knownLargeChunks", vite)
        self.assertIn("Unexpected JavaScript chunk exceeds 600 KiB", vite)

    def test_development_scripts_keep_credentials_out_of_environment_and_handle_native_stderr(self):
        scripts = ROOT / "server_dotnet/scripts"
        restart = (scripts / "restart-dev.ps1").read_text(encoding="utf-8-sig")
        self.assertNotIn("MYSQL_PWD", restart)
        self.assertIn("--defaults-file=", restart)
        self.assertIn("@('user id', 'user', 'uid')", restart)
        self.assertLess(restart.index("$buildExit ="), restart.index("Stopping backend pid"))
        # Servers must not inherit the script's own output handles (see the detached-start test below).
        self.assertNotIn("-RedirectStandard", restart)
        self.assertEqual(2, restart.count("$runRoot 'backend.stdout.log'") + restart.count("$runRoot 'frontend.stdout.log'"))
        self.assertEqual(3, restart.count("Start-DetachedLogged"))
        check_dev = (scripts / "check-dev.ps1").read_text(encoding="utf-8-sig")
        self.assertIn("$ErrorActionPreference = 'Continue'", check_dev)
        self.assertIn("$buildExitCode = $LASTEXITCODE", check_dev)

    @unittest.skipUnless(os.name == "nt", "Windows PowerShell")
    def test_restart_dev_rotation_removes_staged_builds_and_expired_runs_only(self):
        restart = (ROOT / "server_dotnet/scripts/restart-dev.ps1").read_text(encoding="utf-8-sig")
        function = re.search(r"^function Remove-OldRestartRuns\(.*?^\}\r?$", restart, re.M | re.S)
        self.assertIsNotNone(function)
        # The rotation must run after the new servers are up, so the previous run's api\ is no longer locked.
        self.assertGreater(restart.index("Remove-OldRestartRuns (Split-Path"), restart.index("Frontend ready"))
        names = ["20261101-000000-001", "20261102-000000-001", "20261103-000000-001",
                 "20261104-000000-001", "20261105-000000-001"]
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp, "restart-dev")
            for name in names:
                (root / name / "api").mkdir(parents=True)
                (root / name / "api" / "Yf.Api.dll").write_text("x")
                (root / name / "result.json").write_text("{}")
            (root / "keep-me-not-timestamped" / "api").mkdir(parents=True)
            snippet = function.group(0) + f"""
Remove-OldRestartRuns '{root}' '{root / names[-1]}' 3
"""
            completed = subprocess.run(
                ["powershell", "-NoProfile", "-NonInteractive", "-Command", snippet],
                capture_output=True, text=True, timeout=60)
            self.assertEqual(0, completed.returncode, completed.stderr)
            # Keep 3 = the current run plus the two newest older ones; the two oldest are gone completely.
            self.assertFalse((root / names[0]).exists())
            self.assertFalse((root / names[1]).exists())
            # Older kept runs lose only the staged build; the current run is untouched.
            for name in names[2:4]:
                self.assertTrue((root / name / "result.json").exists())
                self.assertFalse((root / name / "api").exists())
            self.assertTrue((root / names[4] / "api" / "Yf.Api.dll").exists())
            # Anything that is not a timestamped run directory is never touched.
            self.assertTrue((root / "keep-me-not-timestamped" / "api").exists())

    @unittest.skipUnless(os.name == "nt", "Windows PowerShell handle inheritance")
    def test_restart_dev_detached_server_does_not_hold_captured_output_open(self):
        restart = (ROOT / "server_dotnet/scripts/restart-dev.ps1").read_text(encoding="utf-8-sig")
        function = re.search(r"^function Start-DetachedLogged\(.*?^\}\r?$", restart, re.M | re.S)
        self.assertIsNotNone(function)
        with tempfile.TemporaryDirectory() as temp:
            stdout_log, stderr_log = Path(temp, "child.stdout.log"), Path(temp, "child.stderr.log")
            snippet = function.group(0) + f"""
$child = Start-DetachedLogged '{temp}' 'ping -n 30 127.0.0.1' '{stdout_log}' '{stderr_log}'
Write-Output "child=$($child.Id)"
"""
            # The caller captures stdout like a pipe/CI/agent would; it must return while the child still runs.
            completed = subprocess.run(
                ["powershell", "-NoProfile", "-NonInteractive", "-Command", snippet],
                capture_output=True, text=True, timeout=20)
            self.assertEqual(0, completed.returncode, completed.stderr)
            child = int(re.search(r"child=(\d+)", completed.stdout).group(1))
            try:
                running = subprocess.run(["tasklist", "/FI", f"PID eq {child}", "/NH"],
                                         capture_output=True, text=True, timeout=20).stdout
                self.assertIn(str(child), running)
                for _ in range(50):
                    if stdout_log.exists() and stdout_log.stat().st_size > 0:
                        break
                    time.sleep(0.1)
                self.assertGreater(stdout_log.stat().st_size, 0)
            finally:
                subprocess.run(["taskkill", "/PID", str(child), "/T", "/F"], capture_output=True, timeout=20)
                for _ in range(50):
                    try:
                        stdout_log.unlink(missing_ok=True)
                        stderr_log.unlink(missing_ok=True)
                        break
                    except PermissionError:
                        time.sleep(0.1)

    def test_full_gate_declares_all_non_browser_checks(self):
        source = SCRIPT.read_text(encoding="utf-8-sig")
        for gate in (
            "dotnet-tool-restore",
            "http-audit-contracts",
            "http-signalr-contracts",
            "python-script-self-tests",
            "npm-test-precompression",
        ):
            self.assertIn("'" + gate + "'", source)
        self.assertIn("[switch]$AllowSkips", source)
        self.assertIn("if (-not $AllowSkips -and -not $fullCoverage)", source)
        self.assertIn("scripts/test_audit_contracts.py", source)
        self.assertIn("scripts/test_signalr_contracts.py", source)
        coverage = source.split("$coverageRequiredSteps = switch ($Part)", 1)[1].split("$coverageSkips =", 1)[0]
        for mode in ("'http'", "default"):
            decision = next(line for line in coverage.splitlines() if line.strip().startswith(mode))
            self.assertIn("'http-signalr-contracts'", decision)
        self.assertIn("'YF_TEST_API_DIR'", source)
        # npm ci must be preceded by the preflight that refuses to run while a process
        # (e.g. a Vite dev server) still references web/node_modules.
        self.assertIn("Get-ProcessesReferencingNodeModules", source)
        self.assertLess(source.index("Invoke-NpmCiNativeBindingPreflight -NodeModulesRoot"),
                        source.index("-Name 'npm-ci' -FilePath"))

    def test_http_runner_records_probe_failures_and_bypasses_proxies(self):
        source = (ROOT / "server_dotnet/scripts/test-isolated.py").read_text(encoding="utf-8")
        self.assertIn("urllib.request.ProxyHandler({})", source)
        self.assertIn("lastProbe={last_failure}", source)
        self.assertIn("target={target}", source)
        self.assertIn('"ASPNETCORE_URLS": base', source)
        self.assertNotIn('"URLS": base', source)
        self.assertIn('["dotnet", str(DLL), "--urls", base]', source)

    def test_standalone_http_contract_scripts_bypass_proxies(self):
        for name in ("test_audit_contracts.py", "test_signalr_contracts.py"):
            source = (ROOT / "server_dotnet/scripts" / name).read_text(encoding="utf-8")
            self.assertIn("urllib.request.ProxyHandler({})", source, name)
            self.assertIn('"ASPNETCORE_URLS": base', source, name)
            self.assertNotIn('"URLS": base', source, name)

    def test_verify_all_output_root_and_ipv6_loopback_are_supported(self):
        source = SCRIPT.read_text(encoding="utf-8-sig")
        self.assertIn("[string]$OutputRoot", source)
        self.assertIn("$env:YF_VERIFY_ALL_OUTPUT_ROOT", source)
        # [Uri]::Host returns "[::1]" for IPv6 literals; the guard must strip brackets.
        self.assertIn("$testDatabaseUri.Host.Trim('[', ']')", source)
        self.assertIn("[Net.IPAddress]::TryParse($databaseHost", source)


@unittest.skipUnless(os.name == "nt", "Windows PowerShell entry point")
class VerifyAllGuards(unittest.TestCase):
    """Guard runs write their (intentionally failed) summaries to a private temp
    output root so they never pollute the real .artifacts/tests/verify-all."""

    def setUp(self):
        temp_root = ROOT / ".artifacts/tests/tmp"
        temp_root.mkdir(parents=True, exist_ok=True)
        self._output = tempfile.TemporaryDirectory(prefix="yf_verify_guard_out_", dir=temp_root)
        self.addCleanup(self._output.cleanup)
        self.output_root = Path(self._output.name)

    def environment(self, overrides=None):
        env = os.environ.copy()
        env.pop("YF_TEST_DATABASE_URL", None)
        env.pop("YF_UPDATE_OPENAPI", None)
        env["YF_VERIFY_ALL_OUTPUT_ROOT"] = str(self.output_root)
        env.update(overrides or {})
        return env

    def load_report(self, run):
        match = re.search(r"Report: (.+summary\.json)", run.stdout)
        self.assertIsNotNone(match, run.stdout + run.stderr)
        path = Path(match.group(1).strip()).resolve()
        self.assertTrue(path.is_relative_to(self.output_root.resolve()), path)
        return json.loads(path.read_text(encoding="utf-8-sig"))

    def reject(self, overrides, step):
        env = self.environment(overrides)
        temp_root = ROOT / ".artifacts/tests/tmp"
        with tempfile.TemporaryDirectory(prefix="yf_verify_guard_", dir=temp_root) as cwd:
            run = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(SCRIPT)],
                env=env, cwd=cwd, capture_output=True, text=True, errors="replace", timeout=30)
        self.assertEqual(1, run.returncode, run.stdout + run.stderr)
        self.assertNotIn("Argument types do not match", run.stderr)
        report = self.load_report(run)
        self.assertEqual("failed", report["status"])
        self.assertFalse(report["fullCoverage"])
        self.assertEqual("failed", next(row for row in report["steps"] if row["name"] == step)["status"])
        for row in report["steps"]:
            if row["name"].startswith(("restore-", "build-", "npm-")):
                self.assertEqual("skipped", row["status"])

    def test_npm_ci_preflight_blocks_locked_bindings_and_running_processes(self):
        # Fixture-only self-test: it never touches web/node_modules and stops only its own child.
        run = subprocess.run(
            ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(SCRIPT), "-SelfTestNpmCiPreflight"],
            env=self.environment(), cwd=ROOT, capture_output=True, text=True, errors="replace", timeout=90)
        self.assertEqual(0, run.returncode, run.stdout + run.stderr)
        self.assertIn("blocks a running process that references node_modules", run.stdout)
        self.assertIn("blocks a real locked file without changing it", run.stdout)

    def test_verification_cannot_rewrite_openapi_snapshot(self):
        snapshot = ROOT / "server_dotnet/tests/Contracts/openapi-v1.json"
        before = hashlib.sha256(snapshot.read_bytes()).digest()
        self.reject({"YF_UPDATE_OPENAPI": "1"}, "openapi-update-guard")
        self.assertEqual(before, hashlib.sha256(snapshot.read_bytes()).digest())

    def test_remote_test_database_is_rejected_with_failure_report(self):
        self.reject({"YF_TEST_DATABASE_URL": "mysql://fixture:synthetic-only@db.example.invalid:3306/ignored"},
                    "database-configuration")

    def test_missing_database_fails_closed_before_restore(self):
        env = self.environment()
        run = subprocess.run(
            ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(SCRIPT)],
            env=env,
            cwd=ROOT,
            capture_output=True,
            text=True,
            errors="replace",
            timeout=30,
        )
        self.assertEqual(1, run.returncode, run.stdout + run.stderr)
        report = self.load_report(run)
        self.assertEqual("failed", report["status"])
        self.assertFalse(report["fullCoverage"])
        self.assertFalse(report["allowSkips"])
        self.assertEqual(
            "skipped",
            next(row for row in report["steps"] if row["name"] == "database-configuration")["status"],
        )
        self.assertEqual(
            "skipped",
            next(row for row in report["steps"] if row["name"] == "restore-api")["status"],
        )


if __name__ == "__main__":
    unittest.main()
