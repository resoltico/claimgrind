import contextlib
from copy import deepcopy
import io
import json
from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET

from ci_policy import browser_matrix, check_dotnet_servicing, gate_failures, qualification
from validate_advisories import expected_frameworks, findings


class QualificationTests(unittest.TestCase):
    def test_playwright_updates_require_complete_firefox_qualification(self):
        firefox = {"engine": "firefox", "shard": "1/1"}
        self.assertIn(firefox, browser_matrix(False, True))
        self.assertNotIn(firefox, browser_matrix(False, False))

    def test_dotnet_servicing_rejects_mismatched_images_and_packages(self):
        dockerfile = (
            "FROM mcr.microsoft.com/dotnet/sdk:11.0.102 AS sdk\n"
            "FROM mcr.microsoft.com/dotnet/aspnet:11.0.2-resolute-chiseled-extra AS runtime"
        )
        workflow = "mcr.microsoft.com/dotnet/sdk:11.0.102-alpine3.24"
        props = (
            '<Project><PackageVersion Include="Microsoft.Extensions.Configuration" Version="11.0.2" />'
            '<PackageVersion Include="Microsoft.OpenApi" Version="3.11.1" /></Project>'
        )
        check_dotnet_servicing("11.0.102", dockerfile, workflow, ET.fromstring(props))

        for invalid_dockerfile, invalid_workflow, invalid_props, message in (
            (dockerfile.replace("11.0.102", "11.0.101"), workflow, props, "expected one .NET sdk image"),
            (dockerfile.replace("11.0.2-", "11.0.1-"), workflow, props, "expected one .NET aspnet image"),
            (dockerfile, workflow.replace("11.0.102", "11.0.101"), props, "expected one .NET sdk image"),
            (dockerfile, workflow, props.replace("11.0.2", "11.0.1"), "expected Microsoft.Extensions.Configuration"),
        ):
            with self.subTest(message=message):
                with self.assertRaisesRegex(ValueError, message):
                    check_dotnet_servicing(
                        "11.0.102", invalid_dockerfile, invalid_workflow, ET.fromstring(invalid_props)
                    )

    def test_changes_require_only_applicable_pr_checks(self):
        for path in (
            "Directory.Build.targets", "Directory.Packages.props", "NuGet.Config",
            "global.json", "tests/ClaimGrind.Tests/packages.lock.json", "web/package-lock.json",
            "eng/ci_policy.py", ".github/workflows/ci.yml",
        ):
            with self.subTest(path=path):
                self.assertEqual(
                    qualification("pull_request", [path]),
                    {"docs_only": False, "advisories": True, "compose_restart": True},
                )

        self.assertEqual(
            qualification("pull_request", ["contracts/client.ts", "web/src/main.tsx"]),
            {"docs_only": False, "advisories": False, "compose_restart": True},
        )
        self.assertEqual(
            qualification("pull_request", ["docs/contributing.md"]),
            {"docs_only": True, "advisories": False, "compose_restart": False},
        )
        self.assertEqual(
            qualification("push", ["docs/contributing.md"]),
            {"docs_only": False, "advisories": True, "compose_restart": True},
        )

    def test_gate_rejects_missing_and_incomplete_jobs(self):
        success = {
            name: {"result": "success"}
            for name in (
                "configuration", "lint", "unit", "release_artifacts", "integration", "server",
                "frontend", "acceptance_native", "acceptance", "advisories", "compose_restart",
            )
        }
        full = {"docs_only": False, "advisories": True, "compose_restart": True}
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(gate_failures(success, full), [])
            self.assertTrue(gate_failures({}, full))
            missing_compose = dict(success)
            del missing_compose["compose_restart"]
            self.assertEqual(gate_failures(missing_compose, full), ["Missing Gate dependency: compose_restart"])
            skipped_advisories = success | {"advisories": {"result": "skipped"}}
            self.assertEqual(
                gate_failures(skipped_advisories, full),
                ["advisories must be success, got skipped."],
            )
            unrelated_pr = {"docs_only": False, "advisories": False, "compose_restart": False}
            self.assertEqual(
                gate_failures(skipped_advisories | {"compose_restart": {"result": "skipped"}}, unrelated_pr),
                [],
            )
            self.assertEqual(
                gate_failures(skipped_advisories, unrelated_pr),
                ["compose_restart must be skipped, got success."],
            )


class AdvisoryTests(unittest.TestCase):
    def test_solution_owns_expected_projects_and_lockfiles_own_frameworks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            project = root / "src" / "Test.fsproj"
            project.parent.mkdir()
            solution = root / "Example.slnx"
            solution.write_text('<Solution><Project Path="src/Test.fsproj" /></Solution>', encoding="utf-8")
            targets = {"net11.0": {}, "net11.0/linux-x64": {}, "net10.0": {}}
            project.with_name("packages.lock.json").write_text(
                json.dumps({"dependencies": targets}), encoding="utf-8"
            )
            self.assertEqual(expected_frameworks(solution), {project.resolve(): {"net10.0", "net11.0"}})
            targets["net11.0/linux-x64"]["Example.Dependency"] = {"type": "Transitive", "resolved": "1.0.0"}
            project.with_name("packages.lock.json").write_text(
                json.dumps({"dependencies": targets}), encoding="utf-8"
            )
            with self.assertRaisesRegex(ValueError, "cannot cover RID-specific package"):
                expected_frameworks(solution)

    def test_advisory_report_rejects_missing_and_malformed_coverage(self):
        project = Path("/workspace/Example.fsproj")
        expected = {project: {"net11.0"}}
        report = {
            "version": 1,
            "parameters": "--vulnerable --include-transitive",
            "sources": ["https://example.invalid"],
            "projects": [
                {"path": str(project), "frameworks": [{"framework": "net11.0", "topLevelPackages": []}]},
            ],
        }
        self.assertEqual(findings(report, expected), [])

        for invalid in (
            {},
            report | {"version": 999},
            report | {"parameters": "--vulnerable"},
            report | {"sources": []},
            report | {"sources": "not a list"},
            report | {"problems": [{"text": "The advisory source was unavailable."}]},
            report | {"projects": []},
            report | {"projects": [{"path": str(project), "frameworks": []}]},
        ):
            with self.subTest(report=invalid), self.assertRaises(ValueError):
                findings(invalid, expected)

        with self.assertRaisesRegex(ValueError, "incomplete coverage"):
            findings(report, expected | {Path("/workspace/Omitted.fsproj"): {"net11.0"}})

        vulnerable = deepcopy(report)
        vulnerable["projects"][0]["frameworks"][0]["transitivePackages"] = [{
            "id": "Example.Dependency",
            "vulnerabilities": [{"severity": "Low", "advisoryurl": "https://example.invalid/advisory"}],
        }]
        self.assertEqual(
            findings(vulnerable, expected),
            ["/workspace/Example.fsproj [net11.0] Example.Dependency Low https://example.invalid/advisory"],
        )


if __name__ == "__main__":
    unittest.main()
