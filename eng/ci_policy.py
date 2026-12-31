"""Select qualification work and validate the required GitHub check."""

import json
import os
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET

from acceptance_shards import JOB_MINUTES, manifest


ALWAYS_REQUIRED = {"configuration", "format_and_workflows", "unit", "release_artifacts", "distribution"}
PRODUCT_CHECKS = {"integration", "server", "frontend", "acceptance_native", "acceptance"}
CONDITIONAL_CHECKS = {"advisories", "compose_restart"}


ALPINE_ACTION = ".github/actions/alpine/action.yml"
CLI_PROJECT = "src/ClaimGrind.Cli/ClaimGrind.Cli.fsproj"
# Each release target runs on its own CPU. Linux targets run in the pinned Alpine images of
# ALPINE_ACTION with the container platform matching the runner's native CPU.
NATIVE_PLATFORMS = {
    "linux-musl-x64": {"os": "ubuntu-24.04", "container": "alpine", "platform": "linux/amd64"},
    "linux-musl-arm64": {"os": "ubuntu-24.04-arm", "container": "alpine", "platform": "linux/arm64"},
    "osx-arm64": {"os": "macos-15", "container": "", "platform": ""},
}
# The eng/verify.sh stages each target runs in the unit and distribution jobs. GitHub often has no
# macOS runner to give, so that target asks for one runner only: its unit stage runs in the
# distribution job, once the Linux targets have passed theirs. What the compiler rejects does not
# depend on the platform, so the disclosure stage runs once, on Linux.
NATIVE_STAGES = {
    "linux-musl-x64": {"unit": "unit disclosure", "distribution": "distribution"},
    "linux-musl-arm64": {"unit": "unit", "distribution": "distribution"},
    "osx-arm64": {"unit": "", "distribution": "unit distribution"},
}


def documentation(path):
    if path in {"LICENSE", "PROJECT-NOTICE.md", "LICENSE-COMMERCIAL.md"}:
        return False
    return path.startswith("docs/") or (
        path.endswith(".md") and not path.startswith(("src/", "web/", "tests/"))
    )


def package_input(path):
    project_input = "/" not in path or path.startswith(("src/", "tests/", "eng/"))
    return (
        project_input and path.endswith((".fsproj", ".props", ".targets", ".slnx", ".sln", "/packages.lock.json"))
    ) or path in {
        "global.json", "NuGet.Config", ".node-version", "web/package.json",
        "web/package-lock.json", "web/.npmrc",
    }


def dependency_input(path):
    return package_input(path) or (
        path in {
            ".github/workflows/ci.yml", "eng/verify.sh", "eng/ci_policy.py", "eng/validate_advisories.py",
        }
        or path.startswith((".github/actions/toolchain/", ".github/actions/alpine/"))
    )


def compose_input(path):
    # The image restores the entire solution before publishing the server and browser.
    return package_input(path) or path.startswith(
        ("deployment/", "db/", "src/", "web/", "contracts/", "eng/licenses/", "eng/ClaimGrind.ContractGenerator/",
         "eng/compose-smoke/")
    ) or path in {
        ".dockerignore", "eng/compose_smoke.py", "eng/check-server-image.sh",
        "eng/capture-image-evidence.sh", "eng/source-archive.sh", "LICENSE-COMMERCIAL.md",
        "eng/prepare-browser-catalogs.sh", "eng/ci_policy.py",
        ".github/workflows/ci.yml", ".github/workflows/compose.yml",
    }


def qualification(event, paths):
    full = event != "pull_request"
    return {
        "docs_only": not full and bool(paths) and all(map(documentation, paths)),
        "advisories": full or any(map(dependency_input, paths)),
        "compose_restart": full or any(map(compose_input, paths)),
    }


def gate_failures(results, scope):
    required = ALWAYS_REQUIRED | (PRODUCT_CHECKS if not scope["docs_only"] else set())
    required |= {job for job in CONDITIONAL_CHECKS if scope[job]}
    expected = ALWAYS_REQUIRED | PRODUCT_CHECKS | CONDITIONAL_CHECKS
    failures = []
    for missing in sorted(expected - results.keys()):
        failures.append(f"Missing Gate dependency: {missing}")
    for extra in sorted(results.keys() - expected):
        failures.append(f"Unexpected Gate dependency: {extra}")
    for name in sorted(expected & results.keys()):
        expected_result = "success" if name in required else "skipped"
        actual = results[name].get("result")
        print(f"{name}: {actual}")
        if actual != expected_result:
            failures.append(f"{name} must be {expected_result}, got {actual}.")
    return failures


def check_dotnet_servicing(sdk, dockerfile, alpine, packages):
    """Keep the .NET runtime, container SDKs and runtime-band packages on one patch."""
    feature_band = re.fullmatch(r"([0-9]+\.[0-9]+)\.1([0-9]{2})", sdk)
    if not feature_band:
        raise ValueError(f"Expected a stable .NET SDK in the 1xx feature band, got {sdk}.")
    band, patch = feature_band.groups()
    runtime = f"{band}.{int(patch)}"

    for location, source, image, expected in (
        ("deployment/Dockerfile", dockerfile, "sdk", sdk),
        ("deployment/Dockerfile", dockerfile, "aspnet", runtime),
        (ALPINE_ACTION, alpine, "sdk", sdk),
        (ALPINE_ACTION, alpine, "runtime", runtime),
    ):
        tags = re.findall(rf"\bmcr\.microsoft\.com/dotnet/{image}:([^\s@]+)", source)
        if len(tags) != 1 or tags[0].split("-", 1)[0] != expected:
            raise ValueError(f"{location}: expected one .NET {image} image at {expected}, found {tags}.")

    for pin in packages.iter("PackageVersion"):
        name, version = pin.get("Include", ""), pin.get("Version", "")
        runtime_package = (
            name.startswith(("Microsoft.AspNetCore.", "Microsoft.Extensions."))
            or name == "Microsoft.Bcl.Cryptography"
            or (name.startswith("Microsoft.") and version.startswith(f"{band}."))
        )
        if runtime_package and version != runtime:
            raise ValueError(f"Directory.Packages.props: expected {name} {runtime}, found {version}.")


def release_targets(project):
    """The CLI release RIDs, in the order the CLI project declares them."""
    values = re.findall(r"<RuntimeIdentifiers>([^<]*)</RuntimeIdentifiers>", project)
    if len(values) != 1:
        raise ValueError(f"{CLI_PROJECT}: expected one RuntimeIdentifiers property.")
    return values[0].split(";")


def native_platforms(full, targets):
    """The native jobs of each release target. Pull requests qualify both Linux targets."""
    unknown = [rid for rid in targets if rid not in NATIVE_PLATFORMS]
    if unknown or len(set(targets)) != len(targets):
        raise ValueError(f"No single native qualification platform for CLI targets {targets}.")
    return {
        job: {"include": [
            {"rid": rid, **NATIVE_PLATFORMS[rid], "stages": NATIVE_STAGES[rid][job]}
            for rid in targets
            if NATIVE_STAGES[rid][job] and (full or NATIVE_PLATFORMS[rid]["container"] == "alpine")
        ]}
        for job in ("unit", "distribution")
    }


# Playwright shards by file. Six Chromium shards put attachment transport and the design matrix
# in separate suite budgets for the current inventory; a full WebKit run in one shard hit the suite
# deadline before the last case could run.
BROWSER_SHARDS = {"chromium": 6, "firefox": 2, "webkit": 2}
# One shard's Playwright run, which its globalTimeout bounds.
BROWSER_SHARD_PLAYWRIGHT_MINUTES = 20
# The first shard of each engine then also runs the tests that wait for a session's limits.
BROWSER_SESSION_LIMITS_MINUTES = 12
# One shard's whole run: its published fixture, bootstrap, Playwright runs and readback.
BROWSER_SHARD_RUN_MINUTES = 45


def browser_matrix(full, playwright_changed):
    """Run Firefox on PRs that change the bundled browser toolchain."""
    engines = ["chromium"]
    if full or playwright_changed:
        engines.append("firefox")
    if full:
        engines.append("webkit")
    return [
        {"engine": engine, "shard": f"{index}/{BROWSER_SHARDS[engine]}"}
        for engine in engines
        for index in range(1, BROWSER_SHARDS[engine] + 1)
    ]


def browser_stage_minutes(engine=None, shard=None):
    """The browser acceptance stage's bound: every shard it runs, one after another."""
    if shard:
        runs = 1
    else:
        runs = sum(BROWSER_SHARDS[name] for name in ([engine] if engine else BROWSER_SHARDS))
    return runs * BROWSER_SHARD_RUN_MINUTES


def pinned_node_image(dockerfile):
    stages = re.findall(
        r"^FROM(?:[ \t]+--platform=\S+)?[ \t]+(\S+)[ \t]+AS[ \t]+node[ \t]*$",
        dockerfile,
        re.M | re.I,
    )
    if len(stages) != 1 or not re.fullmatch(r"node:[^\s@]+@sha256:[0-9a-f]{64}", stages[0]):
        raise ValueError("Expected one digest-pinned Node stage in deployment/Dockerfile.")
    return stages[0]


def plan():
    event = os.environ["EVENT_NAME"]
    full = event != "pull_request"
    paths = []
    playwright_changed = False
    if not full:
        base = os.environ["BASE_SHA"]
        change = base + "..." + os.environ["HEAD_SHA"]
        raw_paths = subprocess.check_output(["git", "diff", "--name-only", "--no-renames", "-z", change])
        paths = [os.fsdecode(path) for path in raw_paths.split(b"\0") if path]
        if "web/package-lock.json" in paths:
            previous_lock = json.loads(subprocess.check_output(["git", "show", f"{base}:web/package-lock.json"]))
            current_lock = json.loads(Path("web/package-lock.json").read_text(encoding="utf-8"))
            key = "node_modules/playwright-core"
            playwright_changed = previous_lock["packages"][key]["version"] != current_lock["packages"][key]["version"]
    platforms = native_platforms(full, release_targets(Path(CLI_PROJECT).read_text(encoding="utf-8")))
    dockerfile = Path("deployment/Dockerfile").read_text(encoding="utf-8")
    check_dotnet_servicing(
        json.loads(Path("global.json").read_text(encoding="utf-8"))["sdk"]["version"],
        dockerfile,
        Path(ALPINE_ACTION).read_text(encoding="utf-8"),
        ET.parse("Directory.Packages.props"),
    )
    outputs = {key: str(value).lower() for key, value in qualification(event, paths).items()}
    outputs.update(
        native_acceptance=json.dumps({"shard": list(manifest())}, separators=(",", ":")),
        native_acceptance_job_minutes=str(JOB_MINUTES),
        platforms=json.dumps(platforms, separators=(",", ":")),
        engines=json.dumps({"include": browser_matrix(full, playwright_changed)}, separators=(",", ":")),
        node_image=pinned_node_image(dockerfile),
    )
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        for key, value in outputs.items():
            output.write(f"{key}={value}\n")


def platform_failures(platforms, full, targets):
    """The native matrices the jobs actually expanded must be the complete policy for the event."""
    expected = native_platforms(full, targets)
    if platforms != expected:
        return [f"Native platform matrices {platforms} differ from the required {expected}."]
    return []


def gate():
    scope = {}
    for key in ("docs_only", *sorted(CONDITIONAL_CHECKS)):
        value = os.environ[key.upper()]
        if value not in ("true", "false"):
            raise ValueError(f"Invalid configuration output for {key}.")
        scope[key] = value == "true"
    failures = platform_failures(
        json.loads(os.environ["PLATFORMS"]),
        os.environ["EVENT_NAME"] != "pull_request",
        release_targets(Path(CLI_PROJECT).read_text(encoding="utf-8")),
    )
    failures += gate_failures(json.loads(os.environ["RESULTS"]), scope)
    if failures:
        sys.exit("\n".join(failures))


if __name__ == "__main__":
    command = sys.argv[1:]
    if command == ["plan"]:
        plan()
    elif command == ["gate"]:
        gate()
    elif len(command) == 2 and command[0] == "browser-shards" and command[1] in BROWSER_SHARDS:
        print(BROWSER_SHARDS[command[1]])
    elif command == ["browser-shard-playwright-minutes"]:
        print(BROWSER_SHARD_PLAYWRIGHT_MINUTES)
    elif command == ["browser-session-limits-minutes"]:
        print(BROWSER_SESSION_LIMITS_MINUTES)
    elif len(command) == 3 and command[0] == "browser-stage-minutes":
        print(browser_stage_minutes(command[1] or None, command[2] or None))
    else:
        sys.exit("Usage: python3 eng/ci_policy.py plan|gate|browser-shards ENGINE|"
                 "browser-shard-playwright-minutes|browser-session-limits-minutes|"
                 "browser-stage-minutes ENGINE SHARD")
