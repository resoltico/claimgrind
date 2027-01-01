import contextlib
from copy import deepcopy
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

from action_scripts import UnsupportedStep, run_scripts, write_scripts
from acceptance_shards import BROWSER_CASE, JOB_MINUTES, SESSION_MINUTES, manifest, plan as check_shards
from scale import check_csv_cases, check_growth, deep_page_rows, growth_failures, main as scale_main, page_scan_rows

from compose_smoke import Refused, SCRIPTS, Stack, list_faults, listed_checks, run_all, with_predecessors
from ci_policy import (
    BROWSER_SESSION_LIMITS_MINUTES, BROWSER_SHARD_PLAYWRIGHT_MINUTES, BROWSER_SHARD_RUN_MINUTES, browser_matrix, browser_stage_minutes,
    check_dotnet_servicing, gate_failures, native_platforms, platform_failures,
    pinned_node_image, qualification, release_targets,
)
from rerun_unassigned_jobs import blockers
from validate_advisories import expected_frameworks, findings


class ActionScriptTests(unittest.TestCase):
    ACTION = """runs:
  using: composite
  steps:
    # A comment between steps.
    - name: One line
      shell: bash
      run: echo "${{ inputs.rid }}"
    - uses: actions/cache@v4
      with:
        path: x
    - name: Block
      shell: bash
      env:
        A: b
      run: |
        set -e
        # kept

        echo done
    - name: After
      shell: bash
      run: true
"""

    def test_every_run_step_is_written_with_expressions_masked(self):
        self.assertEqual(
            run_scripts(self.ACTION),
            [
                (7, 'echo "' + "_" * len("${{ inputs.rid }}") + '"\n'),
                (15, "set -e\n# kept\n\necho done\n"),
                (22, "true\n"),
            ],
        )

    def test_forms_the_reader_cannot_check_are_refused(self):
        for old, new in [
            ("      run: |\n        set -e", "      run: >\n        set -e"),
            ("      run: true", "      run: 'true'"),
            ("      shell: bash\n      run: true", "      shell: sh\n      run: true"),
            ("      shell: bash\n      run: true", "      run: true"),
            ("      run: true", '      "run": true'),
            ("      run: true", "      run : true"),
            ("      run: true", "      run: echo one\n        two"),
            ("      run: true", "      run: echo one\n\n        two"),
            ("    - name: After\n      shell: bash\n      run: true", "    - {shell: bash, run: true}"),
            (
                "    - name: After\n      shell: bash\n      run: true",
                "    -   name: After\n        shell: bash\n        run: true",
            ),
        ]:
            with self.subTest(new=new), self.assertRaises(UnsupportedStep):
                self.assertIn(old, self.ACTION)
                run_scripts(self.ACTION.replace(old, new, 1))

    def test_every_project_action_step_and_the_control_are_written(self):
        actions = sorted(Path(".github/actions").glob("*/action.yml"))
        control = Path("eng/gate-controls/apostrophe-in-quoted-script.yml")
        with tempfile.TemporaryDirectory() as output:
            for action in [*actions, control]:
                runs = len(re.findall(r"^ *run:", action.read_text(encoding="utf-8"), re.MULTILINE))
                self.assertGreater(runs, 0)
                self.assertEqual(len(write_scripts(output, [action])), runs, action)


COMPOSE_SMOKE = ["eng/compose_smoke.py", *(
    path.relative_to(SCRIPTS.parents[1]).as_posix() for path in SCRIPTS.rglob("*") if path.is_file()
)]


def files_reached(starts, read):
    """The repository files that scripts name in their code, and those that the eng/ scripts among them
    name. `read` answers a path's text, or None if there is no such file."""
    reached, waiting = set(), list(starts)
    while waiting:
        script = waiting.pop()
        code = "\n".join(line for line in read(script).splitlines() if not line.lstrip().startswith("#"))
        for path in re.findall(r"\beng/[^\s\"',;)]*", code):
            if read(path) is None:
                raise ValueError(f"{script} names {path}, which is not a file. Write the path in full.")
        for name in re.findall(r"[\w./-]*\w\.\w+", code):
            for path in (name.lstrip("/"), os.path.normpath(f"{os.path.dirname(script)}/{name.lstrip('/')}")):
                if path in starts or path in reached or read(path) is None:
                    continue
                reached.add(path)
                if path.startswith("eng/"):
                    waiting.append(path)
    return reached


def repository_text(path):
    file = Path(__file__).resolve().parents[1] / path
    return file.read_text() if file.is_file() else None


class QualificationTests(unittest.TestCase):
    def test_dispatch_plan_uses_the_pinned_node_from_the_deployment_dockerfile(self):
        root = Path(__file__).resolve().parents[1]
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "outputs"
            subprocess.run(
                [sys.executable, "eng/ci_policy.py", "plan"],
                cwd=root,
                env=os.environ | {"EVENT_NAME": "workflow_dispatch", "GITHUB_OUTPUT": str(output)},
                check=True,
            )
            outputs = dict(line.split("=", 1) for line in output.read_text(encoding="utf-8").splitlines())

        version = (root / ".node-version").read_text(encoding="utf-8").strip()
        self.assertRegex(outputs["node_image"], rf"^node:{re.escape(version)}(?:-[^@]+)?@sha256:[0-9a-f]{{64}}$")
        self.assertIn(outputs["node_image"], (root / "deployment/Dockerfile").read_text(encoding="utf-8"))
        self.assertEqual(outputs["compose_restart"], "true")
        self.assertEqual(json.loads(outputs["native_acceptance"]), {"shard": list(manifest())})
        self.assertEqual(int(outputs["native_acceptance_job_minutes"]), JOB_MINUTES)

    def test_native_acceptance_matrix_matches_manifest(self):
        shards = manifest()
        self.assertEqual(len(shards), 4)
        self.assertGreaterEqual(JOB_MINUTES - SESSION_MINUTES, 5)

    def test_native_coverage_rejects_missing_overlapping_and_stale_tests(self):
        tests = ["one", "two", BROWSER_CASE]
        check_shards({"a": ["one"], "b": ["two"]}, tests)
        for assignments, failure in (
            ({"a": ["one"]}, r"Unassigned=\['two'"),
            ({"a": ["one", "two"], "b": ["one"]}, r"multiply assigned=\['one'"),
            ({"a": ["one", "two", "retired"]}, r"undiscovered=\['retired'"),
        ):
            with self.subTest(assignments=assignments):
                with self.assertRaisesRegex(ValueError, failure):
                    check_shards(assignments, tests)

    def test_scale_csv_rejects_a_duplicate_and_an_omission_at_the_correct_row_count(self):
        check_csv_cases(b"policyNumber\r\nSYN-0000001\r\nSYN-0000000\r\n", 2)
        with self.assertRaisesRegex(ValueError, "duplicate or unexpected"):
            check_csv_cases(b"policyNumber\nSYN-0000000\nSYN-0000000\n", 2)
        with self.assertRaisesRegex(ValueError, "missing"):
            check_csv_cases(b"policyNumber\nSYN-0000000\n", 2)

    def test_scale_csv_requires_well_formed_records_with_the_header_width(self):
        check_csv_cases(b'policyNumber,claimant\r\nSYN-0000000,"First ""quoted"" line\r\nSecond line"\r\n', 1)
        for record, failure in (
            (b'SYN-0000000,"unterminated', "malformed"),
            (b'SYN-0000000,Alpha"Beta\r\n', "malformed"),
            (b'SYN-0000000,Alpha,EXTRA\n', "different width"),
            (b'SYN-0000000\n', "different width"),
        ):
            with self.subTest(record=record), self.assertRaisesRegex(ValueError, failure):
                check_csv_cases(b"policyNumber,claimant\n" + record, 1)

    def test_scale_rejects_unqualified_samples_before_accessing_storage(self):
        for sizes in (["200", "2000"], ["2000", "20200"]):
            arguments = ["scale", "--config", "config", "--cli", "claimgrind", "--sizes", *sizes]
            with (self.subTest(sizes=sizes), patch.object(sys, "argv", arguments),
                  patch("scale.benchmark") as benchmark, contextlib.redirect_stderr(io.StringIO()) as errors,
                  self.assertRaises(SystemExit) as failure):
                scale_main()
            self.assertEqual(failure.exception.code, 2)
            self.assertIn("unrecognized arguments: --sizes", errors.getvalue())
            benchmark.assert_not_called()

    def test_scale_can_seed_one_case_without_benchmarking(self):
        args = ["scale", "--config", "config", "--cli", "claimgrind", "--seed-only", "1"]
        with patch.object(sys, "argv", args), patch("scale.benchmark") as benchmark:
            scale_main()
        benchmark.assert_called_once_with(Path("config").resolve(), Path("claimgrind").resolve(), False, 1)

    def test_scale_checks_indexed_work_separately_from_aggregate_growth(self):
        def sample(cases, requests, page_rows=51, paged=3, bounded=2):
            return {"cases": cases, "writeSeconds": 10, "verifySeconds": 6 * cases / 2000,
                    "pagePlans": {"ALL": {"rowsVisited": page_rows}},
                    "requestSeconds": {"list/ALL": requests, "summary": requests},
                    "pagedCsvSeconds": paged, "csvSeconds": bounded}

        small = sample(2000, .1)
        middle = sample(12000, .6, paged=18, bounded=12)
        large = sample(20200, 1, paged=30, bounded=None)
        check_growth([small, middle, large])
        with self.assertRaisesRegex(ValueError, "ALL page rows"):
            check_growth([small, middle, {**large, "pagePlans": {"ALL": {"rowsVisited": 510}}}])
        with self.assertRaisesRegex(ValueError, "pagedCsvSeconds"):
            check_growth([small, middle, {**large, "pagedCsvSeconds": 2500}])
        with self.assertRaisesRegex(ValueError, "csvSeconds"):
            check_growth([small, {**middle, "csvSeconds": 72}, large])
        with self.assertRaisesRegex(ValueError, "two sizes"):
            check_growth([small, large])

    def test_scale_page_plan_checks_actual_scan_work(self):
        index_scan = {"Node Type": "Index Scan", "Relation Name": "cases",
                      "Index Name": "cases_recent", "Actual Rows": 51,
                      "Rows Removed by Filter": 8, "Actual Loops": 1}
        self.assertEqual(page_scan_rows({"Node Type": "Limit", "Plans": [index_scan]}, "cases_recent"), 59)
        with self.assertRaisesRegex(ValueError, "without sorting"):
            page_scan_rows({"Node Type": "Sort", "Plans": [index_scan]}, "cases_recent")
        with self.assertRaisesRegex(ValueError, "must use cases_recent"):
            page_scan_rows({**index_scan, "Node Type": "Seq Scan"}, "cases_recent")

    def test_scale_deep_page_allows_a_bounded_sort_and_rejects_prefix_scanning(self):
        scan = {"Node Type": "Index Scan", "Relation Name": "cases",
                "Actual Rows": 51, "Actual Loops": 1}
        sort = {"Node Type": "Sort", "Actual Rows": 51, "Actual Loops": 1, "Plans": [scan]}
        page = {"Node Type": "Limit", "Actual Rows": 51, "Actual Loops": 1, "Plans": [sort]}
        self.assertEqual(deep_page_rows(page, 50), 51)
        with self.assertRaisesRegex(ValueError, "exceeds .* candidate"):
            deep_page_rows({**page, "Plans": [{**sort, "Plans": [
                {**scan, "Rows Removed by Filter": 20000},
            ]}]}, 50)
        with self.assertRaisesRegex(ValueError, "exceeds .* candidate"):
            deep_page_rows({**page, "Plans": [{**sort, "Plans": [
                {"Node Type": "Nested Loop", "Actual Rows": 20000, "Actual Loops": 1, "Plans": [scan]},
            ]}]}, 50)

    def test_node_image_requires_one_digest_pinned_stage(self):
        digest = "a" * 64
        pinned = f"FROM --platform=$BUILDPLATFORM node:26.15.0-bookworm@sha256:{digest} AS node"
        unpinned = pinned.replace(f"@sha256:{digest}", "")
        for dockerfile in (
            pinned.replace(" AS node", " AS another_stage"),
            pinned + "\n" + pinned,
            pinned + "\n" + unpinned,
            unpinned,
            pinned.replace(digest, "a" * 63),
        ):
            with self.subTest(dockerfile=dockerfile):
                with self.assertRaisesRegex(ValueError, "Expected one digest-pinned Node stage"):
                    pinned_node_image(dockerfile)

    def test_playwright_updates_require_complete_firefox_qualification(self):
        def firefox(playwright_changed):
            return [row["shard"] for row in browser_matrix(False, playwright_changed) if row["engine"] == "firefox"]

        self.assertEqual(firefox(True), ["1/2", "2/2"])
        self.assertEqual(firefox(False), [])

    def test_browser_stage_bound_covers_every_shard_it_runs(self):
        shards = browser_matrix(True, False)

        def short(stage_minutes):
            found = []
            for engine in [None, *sorted({shard["engine"] for shard in shards})]:
                runs = [shard["shard"] for shard in shards if engine in (None, shard["engine"])]
                selections = [(None, len(runs))] + ([(runs[-1], 1)] if engine else [])
                for selected, count in selections:
                    if stage_minutes(engine, selected) < count * BROWSER_SHARD_RUN_MINUTES:
                        found.append((engine, selected))
            return found

        self.assertEqual(short(browser_stage_minutes), [])
        # The control: the hand-set bounds the stage had cannot hold an unsharded engine.
        self.assertIn(("chromium", None), short(lambda engine, shard: 45 if engine else 130))
        # Each Playwright process gets one minute more than its tests.
        playwright = BROWSER_SHARD_PLAYWRIGHT_MINUTES + 1 + BROWSER_SESSION_LIMITS_MINUTES + 1
        self.assertGreater(BROWSER_SHARD_RUN_MINUTES, playwright)
        stage = Path("eng/verify.sh").read_text(encoding="utf-8").split("acceptance-browser() {", 1)[1]
        stage = stage.split("\n}\n", 1)[0]
        self.assertIn("ci_policy.py browser-stage-minutes", stage)
        self.assertIsNone(re.search(r"browser_timeout=[0-9]+m", stage))

    def test_dotnet_servicing_rejects_mismatched_images_and_packages(self):
        dockerfile = (
            "FROM mcr.microsoft.com/dotnet/sdk:11.0.102 AS sdk\n"
            "FROM mcr.microsoft.com/dotnet/aspnet:11.0.2-alpine3.24-extra AS runtime"
        )
        alpine = (
            "image: mcr.microsoft.com/dotnet/sdk:11.0.102-alpine3.24@sha256:0\n"
            "runtime: mcr.microsoft.com/dotnet/runtime:11.0.2-alpine3.24-extra@sha256:0"
        )
        props = (
            '<Project><PackageVersion Include="Microsoft.Extensions.Configuration" Version="11.0.2" />'
            '<PackageVersion Include="Microsoft.OpenApi" Version="3.11.1" /></Project>'
        )
        check_dotnet_servicing("11.0.102", dockerfile, alpine, ET.fromstring(props))

        for invalid_dockerfile, invalid_alpine, invalid_props, message in (
            (dockerfile.replace("11.0.102", "11.0.101"), alpine, props, "Dockerfile: expected one .NET sdk image"),
            (dockerfile.replace("11.0.2-", "11.0.1-"), alpine, props, "Dockerfile: expected one .NET aspnet image"),
            (dockerfile, alpine.replace("11.0.102", "11.0.101"), props, "action.yml: expected one .NET sdk image"),
            (dockerfile, alpine.replace("11.0.2-", "11.0.1-"), props, "action.yml: expected one .NET runtime image"),
            (dockerfile, alpine + "\nmcr.microsoft.com/dotnet/runtime:11.0.2", props, "expected one .NET runtime"),
            (dockerfile, alpine, props.replace("11.0.2", "11.0.1"), "expected Microsoft.Extensions.Configuration"),
        ):
            with self.subTest(message=message):
                with self.assertRaisesRegex(ValueError, message):
                    check_dotnet_servicing(
                        "11.0.102", invalid_dockerfile, invalid_alpine, ET.fromstring(invalid_props)
                    )

    def test_every_release_target_runs_on_its_native_platform(self):
        targets = release_targets(
            "<PropertyGroup><RuntimeIdentifiers>linux-musl-x64;linux-musl-arm64;osx-arm64</RuntimeIdentifiers>"
        )
        self.assertEqual(targets, ["linux-musl-x64", "linux-musl-arm64", "osx-arm64"])
        x64 = {"rid": "linux-musl-x64", "os": "ubuntu-24.04", "container": "alpine", "platform": "linux/amd64"}
        arm64 = {
            "rid": "linux-musl-arm64", "os": "ubuntu-24.04-arm", "container": "alpine", "platform": "linux/arm64",
        }
        mac = {
            "rid": "osx-arm64", "os": "macos-15", "container": "", "platform": "", "stages": "unit distribution",
        }
        unit = [x64 | {"stages": "unit disclosure"}, arm64 | {"stages": "unit"}]
        linux = [x64 | {"stages": "distribution"}, arm64 | {"stages": "distribution"}]

        def matrices(unit_rows, distribution_rows):
            return {"unit": {"include": unit_rows}, "distribution": {"include": distribution_rows}}

        self.assertEqual(native_platforms(False, targets), matrices(unit, linux))
        # One macOS job: every further one is another wait for a scarce runner.
        self.assertEqual(native_platforms(True, targets), matrices(unit, [*linux, mac]))

        for invalid in (
            targets + ["linux-x64"], targets + ["linux-arm64"], targets + ["osx-arm64"], [],
        ):
            with self.subTest(targets=invalid), self.assertRaises(ValueError):
                if not invalid:
                    release_targets("<Project />")
                else:
                    native_platforms(True, invalid)

        self.assertEqual(platform_failures(matrices(unit, linux), False, targets), [])
        self.assertEqual(platform_failures(matrices(unit, [*linux, mac]), True, targets), [])
        for platforms, full in (
            (matrices(unit, linux[:1]), False),
            (matrices(unit[:1], linux), False),
            (matrices(unit, linux), True),
            # A macOS job without its unit tests, or without the release archive.
            (matrices(unit, [*linux, mac | {"stages": "distribution"}]), True),
            (matrices(unit, [*linux, mac | {"stages": "unit"}]), True),
            (matrices([x64 | {"stages": "unit"}, unit[1]], linux), False),
            (matrices(unit, [linux[0], linux[1] | {"os": "ubuntu-24.04"}]), False),
            (matrices(unit, [linux[0], linux[1] | {"platform": "linux/amd64"}]), False),
            (matrices(unit, linux[::-1]), False),
            ({"unit": {"include": unit}}, False),
        ):
            with self.subTest(platforms=platforms, full=full):
                self.assertTrue(platform_failures(platforms, full, targets))
        # Removing a target from the CLI project removes its qualification but never passes a stale matrix.
        self.assertTrue(platform_failures(matrices(unit, linux), False, ["linux-musl-x64"]))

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
            qualification("pull_request", [".github/actions/alpine/action.yml"]),
            {"docs_only": False, "advisories": True, "compose_restart": False},
        )
        for path in ("eng/check-server-image.sh", "eng/capture-image-evidence.sh"):
            with self.subTest(path=path):
                self.assertEqual(
                    qualification("pull_request", [path]),
                    {"docs_only": False, "advisories": False, "compose_restart": True},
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

    def test_every_file_of_the_compose_smoke_selects_it(self):
        reached = files_reached(COMPOSE_SMOKE, repository_text)
        self.assertLessEqual(
            {"eng/source-archive.sh", "eng/check-server-image.sh", "deployment/reset-sign-in.mjs"}, reached,
        )
        for path in sorted(reached.union(COMPOSE_SMOKE)):
            with self.subTest(path=path):
                self.assertTrue(
                    qualification("pull_request", [path])["compose_restart"],
                    f"Add {path} to compose_input in eng/ci_policy.py: the Compose smoke uses it.",
                )

    def test_files_are_found_through_the_scripts_that_use_them(self):
        files = {
            "eng/start.sh": '# See eng/gone.sh.\nbash "${root}/eng/direct.sh"\ncp "${root}/LICENSE.md" x\n',
            "eng/direct.sh": 'python3 "$(dirname "$0")/beside.py"\n',
            "eng/beside.py": "",
            "LICENSE.md": "eng/unread.sh",
        }
        self.assertEqual(files_reached(["eng/start.sh"], files.get), {"eng/direct.sh", "eng/beside.py", "LICENSE.md"})
        files["eng/direct.sh"] = 'bash "${root}/eng/${name}.sh"\n'
        with self.assertRaisesRegex(ValueError, "Write the path in full"):
            files_reached(["eng/start.sh"], files.get)

    def test_gate_rejects_missing_and_incomplete_jobs(self):
        success = {
            name: {"result": "success"}
            for name in (
                "configuration", "format_and_workflows", "unit", "release_artifacts", "distribution", "integration", "server",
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
            # How a job ends that GitHub never gave a runner.
            for unfinished in ("cancelled", "skipped", "failure"):
                self.assertEqual(
                    gate_failures(success | {"distribution": {"result": unfinished}}, full),
                    [f"distribution must be success, got {unfinished}."],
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


class RerunTests(unittest.TestCase):
    NOTE = "The job was not acquired by Runner of type hosted even after multiple attempts"
    PASSED = {"name": "Unit", "conclusion": "success", "runner_id": 7, "steps": [{}]}
    GATE = {"name": "Gate", "conclusion": "failure", "runner_id": 8, "steps": [{}]}
    LOST = {"name": "Mac", "conclusion": "cancelled", "runner_id": 0, "steps": []}

    def blocked(self, *jobs, note=NOTE):
        return blockers([self.PASSED, self.GATE, *jobs], lambda job: [{"message": note}])

    def test_only_a_job_without_a_runner_is_rerun(self):
        self.assertEqual(self.blocked(self.LOST), [])
        self.assertEqual(self.blocked(self.LOST, {"name": "After", "conclusion": "skipped"}), [])

    def test_a_failure_or_a_cancellation_stops_the_rerun(self):
        failed = {"name": "Server", "conclusion": "failure", "runner_id": 9, "steps": [{}]}
        self.assertEqual(self.blocked(failed), ["Server"])
        self.assertEqual(self.blocked(self.LOST, failed), ["Server"])
        for change in ({"runner_id": 9}, {"steps": [{}]}, {"conclusion": "timed_out"}):
            with self.subTest(change=change):
                self.assertEqual(self.blocked(self.LOST | change), ["Mac"])
        # A person or a failed sibling cancelled the job before it had a runner.
        self.assertEqual(self.blocked(self.LOST, note="The operation was canceled."), ["Mac"])
        # A failing Gate alone is a failure of its own.
        self.assertEqual(len(self.blocked()), 1)


class AdvisoryTests(unittest.TestCase):
    def test_solution_owns_expected_projects_and_lockfiles_own_frameworks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            project = root / "src" / "Test.fsproj"
            project.parent.mkdir()
            solution = root / "Example.slnx"
            solution.write_text('<Solution><Project Path="src/Test.fsproj" /></Solution>', encoding="utf-8")
            targets = {"net11.0": {}, "net11.0/linux-musl-x64": {}, "net10.0": {}}
            project.with_name("packages.lock.json").write_text(
                json.dumps({"dependencies": targets}), encoding="utf-8"
            )
            self.assertEqual(expected_frameworks(solution), {project.resolve(): {"net10.0", "net11.0"}})
            targets["net11.0/linux-musl-x64"]["Example.Dependency"] = {"type": "Transitive", "resolved": "1.0.0"}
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


def ignored_failures(script):
    """The lines of a shell script that are only a condition, whose failure `set -e` does not turn into
    the script's: the Bash of macOS goes on after [[ ]] and (( )), and every Bash after `!`. It reads single
    lines: a condition after a `;`, or one that spans several lines, is not found."""
    alone = r"^\s*(?:\[\[.*\]\]|\(\(.*\)\)|! (?!.*(?:\|\||&&|; then)).*[^\\])$"
    return [line.strip() for line in re.findall(alone, script, re.MULTILINE)]


class ShellScriptTests(unittest.TestCase):
    def test_no_script_ignores_a_failed_condition(self):
        root = Path(__file__).resolve().parents[1]
        listed = subprocess.run(
            ["git", "ls-files", "*.sh", "eng/hooks"], cwd=root, check=True, capture_output=True, text=True,
        ).stdout.split()
        self.assertLessEqual({"eng/verify.sh", "eng/hooks/pre-push", "deployment/configure-local.sh"}, set(listed))
        for path in listed:
            with self.subTest(path=path):
                self.assertEqual(ignored_failures((root / path).read_text()), [], 'Write CONDITION || fail "...".')

    def test_each_ignored_form_is_found(self):
        for planted in ("[[ a == b ]]", "(( 1 > 2 ))", "! grep x file"):
            for script in (f"set -e\n{planted}\necho on\n", f"f() {{\n  {planted}\n  echo on\n}}\n"):
                with self.subTest(script=script):
                    self.assertEqual(ignored_failures(script), [planted])
        for sound in (
            "[[ a == b ]] || fail no\n", "[[ a == b ]] ||\n  fail no\n", "if [[ a == b ]]; then\n",
            "(( failed == 0 )) || exit 1\n", "    ! grep x file; then\n", "! grep x file || break\n",
        ):
            with self.subTest(sound=sound):
                self.assertEqual(ignored_failures(sound), [])


class ComposeSmokeTests(unittest.TestCase):
    """That a check cannot be forgotten, end early or run on a stack that is gone. No Docker."""

    def listed(self, *names, **changes):
        return [{"name": name, "stack": "evaluation", "leaves": "unchanged"} | changes for name in names]

    def test_the_list_and_the_scripts_agree(self):
        self.assertGreater(len(listed_checks()), 20)
        sound = self.listed("a", "b")
        self.assertEqual(list_faults(sound, {"a", "b"}), [])
        for checks, scripts, fault in (
            (sound, {"a", "b", "c"}, "c has a script but is not listed."),
            (sound, {"a"}, "b is listed but has no script."),
            ([*sound, *self.listed("a")], {"a", "b"}, "a is listed twice."),
            ([*self.listed("a", after=["b"]), *self.listed("b")], {"a", "b"}, "a needs b, which is not listed before it."),
            ([*self.listed("a", leaves="destroyed"), *self.listed("b")], {"a", "b"},
             "b follows a check that destroys the stack."),
            (self.listed("a", leaves="nothing"), {"a"}, "a has an unknown stack or effect."),
            (self.listed("a", needs=["b"]), set(), "a: an entry has name, stack and leaves, and may have after."),
            ([], set(), "There are no checks."),
        ):
            with self.subTest(fault=fault):
                self.assertEqual(list_faults(checks, scripts), [fault])

    @contextlib.contextmanager
    def stack(self, platform="darwin", **bodies):
        with tempfile.TemporaryDirectory() as parent:
            scripts, directory = Path(parent) / "compose-smoke", Path(parent) / "stack"
            (scripts / "checks").mkdir(parents=True)
            directory.mkdir()
            for shared in ("stack.sh", "check.sh"):
                (scripts / shared).write_text((SCRIPTS / shared).read_text())
            (directory / "stack.env").touch()
            for name, body in bodies.items():
                (scripts / "checks" / f"{name}.sh").write_text(
                    'source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"\n' + body
                )
            stack = Stack(directory, scripts, platform)
            stack.note(serves="evaluation", passed=[], spent=False, doubtful=None)
            with contextlib.redirect_stdout(io.StringIO()):
                yield stack

    def test_a_check_passes_only_by_saying_so(self):
        for body, platform, refusal in (
            ("passed yes\n", "linux", None),
            ("not_checked here\n", "darwin", None),
            ("not_checked here\n", "linux", "must be checked on Linux"),
            ("true\n", "darwin", "ended without saying that it passed"),
            ("exit 0\npassed yes\n", "darwin", "ended without saying that it passed"),
            ("[[ 1 == 2 ]] || fail no 2>/dev/null\npassed yes\n", "darwin", "failed with status 1"),
            ("found=$(false)\npassed yes\n", "darwin", "failed with status 1"),
            ("false | cat\npassed yes\n", "darwin", "failed with status 1"),
            ('echo "${unknown}"\npassed yes\n', "darwin", "failed with status 1"),
            ("passed yes\nfalse\n", "darwin", "failed with status 1"),
            ("passed yes\npassed twice 2>/dev/null\n", "darwin", "failed with status 1"),
        ):
            with self.subTest(body=body, platform=platform), self.stack(platform, a=body) as stack:
                if refusal is None:
                    stack.check(*self.listed("a"))
                    self.assertEqual((stack.state["passed"], stack.state["doubtful"]), (["a"], None))
                else:
                    with self.assertRaisesRegex(Refused, refusal):
                        stack.check(*self.listed("a"))
                    self.assertEqual((stack.state["passed"], stack.state["doubtful"]), ([], "a"))

    def test_an_outcome_of_an_earlier_run_does_not_count(self):
        with self.stack(a='[[ ! -e "${stack}/once" ]] || exit 0\ntouch "${stack}/once"\npassed yes\n') as stack:
            stack.check(*self.listed("a"))
            with self.assertRaisesRegex(Refused, "ended without saying"):
                stack.check(*self.listed("a"))

    def test_the_full_run_needs_every_check_and_stops_at_the_first_fault(self):
        with self.stack(a="passed yes\n", b="not_checked here\n") as stack:
            self.assertEqual(run_all(stack, self.listed("a", "b")), ["b"])
            with self.assertRaisesRegex(Refused, "not the listed ones"):
                run_all(stack, self.listed("a"))
        with self.stack(a="exit 3\n", b="passed yes\n") as stack:
            with self.assertRaisesRegex(Refused, "a failed with status 3"):
                run_all(stack, self.listed("a", "b"))
            self.assertEqual(stack.outcomes(), {})

    def test_a_destroyed_stack_serves_no_other_check(self):
        with self.stack(a="passed yes\n", b="exit 1\n", c="passed yes\n") as stack:
            with self.assertRaises(Refused):
                stack.check(*self.listed("b", leaves="destroyed"))
            with self.assertRaisesRegex(Refused, "an earlier check destroyed this stack"):
                stack.check(*self.listed("a"))
            stack.check(*self.listed("c", leaves="destroyed"))

    def test_a_single_check_brings_what_it_follows(self):
        checks = [*self.listed("a"), *self.listed("b", after=["a"]), *self.listed("c", after=["b"]), *self.listed("d")]
        def names(wanted, passed):
            return [check["name"] for check in with_predecessors(wanted, checks, passed)]
        self.assertEqual(names(["c"], []), ["a", "b", "c"])
        self.assertEqual(names(["c"], ["b"]), ["c"])
        self.assertEqual(names(["d", "a"], ["a"]), ["a", "d"])
        with self.assertRaisesRegex(Refused, "Unknown: e"):
            names(["e"], [])


def limits_inside_a_group(configuration):
    """Name the update entries whose own limit makes GitHub refuse the whole Dependabot file."""
    entries = re.split(r"(?m)^  - package-ecosystem: ", configuration)[1:]
    return [
        entry.split("\n", 1)[0] for entry in entries
        if "\n    multi-ecosystem-group:" in entry and "\n    open-pull-requests-limit:" in entry
    ]


class DependabotTests(unittest.TestCase):
    def test_only_the_group_limits_its_pull_requests(self):
        # GitHub shows a refused file only on the repository's Dependabot page, and updates just stop.
        configuration = (Path(__file__).parents[1] / ".github/dependabot.yml").read_text()
        self.assertEqual(limits_inside_a_group(configuration), [])
        membership = "    multi-ecosystem-group: dotnet\n"
        self.assertEqual(configuration.count(membership), 3)
        broken = configuration.replace(membership, membership + "    open-pull-requests-limit: 5\n", 1)
        self.assertEqual(limits_inside_a_group(broken), ["nuget"])


if __name__ == "__main__":
    unittest.main()
