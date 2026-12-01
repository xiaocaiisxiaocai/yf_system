import importlib.util
import re
import subprocess
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / ".github/scripts/classify-changes.py"
WORKFLOW = ROOT / ".github/workflows/verify.yml"

spec = importlib.util.spec_from_file_location("classify_changes", SCRIPT)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
classify = module.classify

ALL = {"backend": True, "web": True}
NOTHING = {"backend": False, "web": False}
WEB_ONLY = {"backend": False, "web": True}


class ClassifyChangesTests(unittest.TestCase):
    def test_documentation_only_skips_everything(self):
        self.assertEqual(NOTHING, classify([
            "README.md", "CLAUDE.md", "HANDOFF.md", "docs/README.md", "docs/history/x.md",
            "server_dotnet/docs/项目协作契约-2026-11-09.md", "web/README.md", "web/CLAUDE.md",
            "server_dotnet/README.md", "server_dotnet/Yf.Api/Modules/Oem/CLAUDE.md",
            "docs/系統環境與連線說明.pdf",
        ]))

    def test_web_changes_run_only_the_web_part(self):
        self.assertEqual(WEB_ONLY, classify(["web/src/App.tsx", "web/package-lock.json", "README.md"]))
        self.assertEqual(WEB_ONLY, classify(["web/vendor/vue-office-pdf/SOURCE.md"]))

    def test_anything_else_runs_everything(self):
        for paths in (
            ["server_dotnet/Yf.Api/Modules/Outsource/OutsourceItemService.cs"],
            ["server_dotnet/tests/Contracts/api-v1.json"],
            ["server_dotnet/scripts/restart-dev.ps1"],
            [".github/workflows/verify.yml"],
            [".github/scripts/classify-changes.py"],
            ["server_dotnet/global.json"],
            ["web/src/App.tsx", "server_dotnet/Yf.Api/Program.cs"],
            ["docs/README.md", "web/src/App.tsx", ".github/workflows/verify.yml"],
            ["some-new-top-level-file.txt"],
        ):
            self.assertEqual(ALL, classify(paths), paths)

    def test_markdown_that_code_reads_is_not_documentation(self):
        for path in ("server_dotnet/THIRD-PARTY-NOTICES.md", "server_dotnet/deploy/README.md"):
            self.assertEqual(ALL, classify([path]), path)

    def test_empty_or_blank_input_fails_closed(self):
        self.assertEqual(ALL, classify([]))
        self.assertEqual(ALL, classify(["", ""]))

    def test_cli_reads_nul_separated_utf8_paths(self):
        data = "docs/中文.md\0README.md\0".encode("utf-8")
        completed = subprocess.run([sys.executable, str(SCRIPT)], input=data, capture_output=True, timeout=20)
        self.assertEqual(0, completed.returncode, completed.stderr)
        self.assertEqual("backend=false\nweb=false\n", completed.stdout.decode().replace("\r\n", "\n"))


class WorkflowWiringTests(unittest.TestCase):
    def setUp(self):
        self.workflow = WORKFLOW.read_text(encoding="utf-8")

    def test_every_part_waits_for_the_classifier_and_the_gate_knows_what_to_expect(self):
        for job in ("dotnet-tests", "http-contract", "dotnet-dependency-scan", "web-check", "web-tests", "deploy-security"):
            block = re.search(rf"^  {re.escape(job)}:\n(.*?)(?=^  \S|\Z)", self.workflow, re.M | re.S)
            self.assertIsNotNone(block, job)
            self.assertIn("needs: changes", block.group(1), job)
            self.assertRegex(block.group(1), r"if: needs\.changes\.outputs\.(backend|web) == 'true'", job)
        gate = re.search(r"^  non-browser-gates:\n(.*?)(?=^  \S|\Z)", self.workflow, re.M | re.S).group(1)
        self.assertIn("needs: [changes, dotnet-tests, http-contract, dotnet-dependency-scan, web-check, web-tests, browser-e2e]", gate)
        # The browser shards run whenever the backend or web part does, and the gate requires them then.
        self.assertIn('"browser-e2e": "true" if "true" in (outputs.get("backend"), outputs.get("web")) else "false"', gate)
        # A skipped part passes only when the classifier said it was not needed; a needed part must succeed.
        self.assertIn('"skipped"', gate)
        self.assertIn("always()", gate)

    def test_classifier_failure_runs_everything(self):
        self.assertIn("backend=true", self.workflow)
        self.assertIn("web=true", self.workflow)
        self.assertIn("fetch-depth: 0", self.workflow)

    def test_scheduled_full_run_exists(self):
        self.assertIn("schedule:", self.workflow)


if __name__ == "__main__":
    unittest.main()
