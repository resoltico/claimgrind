"""Select qualification work and validate the required GitHub check."""

import json
import os
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET


ALWAYS_REQUIRED = {"configuration", "lint", "unit", "release_artifacts"}
PRODUCT_CHECKS = {"integration", "server", "frontend", "acceptance_native", "acceptance"}
CONDITIONAL_CHECKS = {"advisories", "compose_restart"}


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
        or path.startswith(".github/actions/toolchain/")
    )


def compose_input(path):
    # The image restores the entire solution before publishing the server and browser.
    return package_input(path) or path.startswith(
        ("deployment/", "db/", "src/", "web/", "contracts/", "eng/licenses/", "eng/ClaimGrind.ContractGenerator/")
    ) or path in {
        ".dockerignore", "eng/compose-restart-smoke.sh", "eng/source-archive.sh", "eng/prepare-browser-catalogs.sh", "eng/ci_policy.py",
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


def check_dotnet_servicing(sdk, dockerfile, workflow, packages):
    """Keep the .NET runtime, container SDKs and runtime-band packages on one patch."""
    feature_band = re.fullmatch(r"([0-9]+\.[0-9]+)\.1([0-9]{2})", sdk)
    if not feature_band:
        raise ValueError(f"Expected a stable .NET SDK in the 1xx feature band, got {sdk}.")
    band, patch = feature_band.groups()
    runtime = f"{band}.{int(patch)}"

    for location, source, image, expected in (
        ("deployment/Dockerfile", dockerfile, "sdk", sdk),
        ("deployment/Dockerfile", dockerfile, "aspnet", runtime),
        (".github/workflows/ci.yml", workflow, "sdk", sdk),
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


def browser_matrix(full, playwright_changed):
    """Run Firefox on PRs that change the bundled browser toolchain."""
    # Playwright shards by file. Six shards put attachment transport and the design matrix
    # in separate suite budgets for the current inventory.
    browser_shards = {"chromium": 6}
    if full or playwright_changed:
        browser_shards["firefox"] = 1
    if full:
        # A full WebKit run hit the suite deadline before the last case could run.
        browser_shards["webkit"] = 2
    return [
        {"engine": engine, "shard": f"{index}/{shards}"}
        for engine, shards in browser_shards.items()
        for index in range(1, shards + 1)
    ]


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
    platforms = [{"os": "ubuntu-24.04", "rid": "linux-x64"}]
    if full:
        platforms += [{"os": "ubuntu-24.04", "rid": "linux-musl-x64"}, {"os": "macos-15", "rid": "osx-arm64"}]
    dockerfile = Path("deployment/Dockerfile").read_text(encoding="utf-8")
    check_dotnet_servicing(
        json.loads(Path("global.json").read_text(encoding="utf-8"))["sdk"]["version"],
        dockerfile,
        Path(".github/workflows/ci.yml").read_text(encoding="utf-8"),
        ET.parse("Directory.Packages.props"),
    )
    images = re.findall(r"^FROM (node:[^\s]+@sha256:[0-9a-f]{64}) AS node$", dockerfile, re.M)
    if len(images) != 1:
        raise ValueError("Expected one pinned Node stage in deployment/Dockerfile.")
    outputs = {key: str(value).lower() for key, value in qualification(event, paths).items()}
    outputs.update(
        platforms=json.dumps({"include": platforms}, separators=(",", ":")),
        engines=json.dumps({"include": browser_matrix(full, playwright_changed)}, separators=(",", ":")),
        node_image=images[0],
    )
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        for key, value in outputs.items():
            output.write(f"{key}={value}\n")


def gate():
    scope = {}
    for key in ("docs_only", *sorted(CONDITIONAL_CHECKS)):
        value = os.environ[key.upper()]
        if value not in ("true", "false"):
            raise ValueError(f"Invalid configuration output for {key}.")
        scope[key] = value == "true"
    failures = gate_failures(json.loads(os.environ["RESULTS"]), scope)
    if failures:
        sys.exit("\n".join(failures))


if __name__ == "__main__":
    if sys.argv[1:] == ["plan"]:
        plan()
    elif sys.argv[1:] == ["gate"]:
        gate()
    else:
        sys.exit("Usage: python3 eng/ci_policy.py plan|gate")
