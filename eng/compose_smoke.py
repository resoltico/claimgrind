"""Builds the Compose evaluation stack from this checkout and runs the checks in checks.json against it.

Usage: python3 eng/compose_smoke.py                      every check on a stack of its own, then removes it
       python3 eng/compose_smoke.py up DIRECTORY         builds a stack and leaves it standing
       python3 eng/compose_smoke.py check DIRECTORY NAME...   runs single checks against that stack
       python3 eng/compose_smoke.py down DIRECTORY       removes that stack and its directory

Needs Docker Engine with Compose, OpenSSL, Node and npm. CLAIMGRIND_SMOKE_WEB_PORT and
CLAIMGRIND_SMOKE_IDENTITY_PORT choose other ports. Only the run without arguments qualifies a change.

checks.json lists the checks in their order. Each is one script in checks/ and one process:
  stack   what serves while it runs: the evaluation stack, or the production template
  leaves  unchanged: it only looks. restored: it disturbs the stack and puts it back.
          history: accounts, sign-ins or credentials remain. destroyed: no other kind can follow.
  after   the checks whose effect it uses
"""

import contextlib
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import tempfile
import time

from ci_policy import compose_input


ROOT = Path(__file__).resolve().parents[1]
SCRIPTS = Path(__file__).resolve().parent / "compose-smoke"
BROWSER_CHECKS = "web/e2e"
STACKS = {"evaluation", "production"}
EFFECTS = {"unchanged", "restored", "history", "destroyed"}


class Refused(Exception):
    pass


def list_faults(checks, scripts):
    """What is wrong with a list of checks, given the names of the scripts there are."""
    faults, seen, destroyed = [], set(), False
    for check in checks:
        name = check.get("name")
        if not {"name", "stack", "leaves"} <= check.keys() <= {"name", "stack", "leaves", "after"}:
            faults.append(f"{name}: an entry has name, stack and leaves, and may have after.")
            continue
        if name in seen:
            faults.append(f"{name} is listed twice.")
        if name not in scripts:
            faults.append(f"{name} is listed but has no script.")
        if check["stack"] not in STACKS or check["leaves"] not in EFFECTS:
            faults.append(f"{name} has an unknown stack or effect.")
        for earlier in check.get("after", []):
            if earlier not in seen:
                faults.append(f"{name} needs {earlier}, which is not listed before it.")
        if destroyed and check["leaves"] != "destroyed":
            faults.append(f"{name} follows a check that destroys the stack.")
        destroyed = destroyed or check["leaves"] == "destroyed"
        seen.add(name)
    faults.extend(f"{name} has a script but is not listed." for name in sorted(scripts - seen))
    if not checks:
        faults.append("There are no checks.")
    return faults


def listed_checks(scripts=SCRIPTS):
    checks = json.loads((scripts / "checks.json").read_text())
    faults = list_faults(checks, {path.stem for path in (scripts / "checks").iterdir()})
    if faults:
        raise Refused("\n".join(faults))
    return checks


def environment():
    # Compose gives inherited variables precedence over --env-file, so none of another installation may
    # reach it. The two ports are this command's own settings.
    ports = {"CLAIMGRIND_SMOKE_WEB_PORT", "CLAIMGRIND_SMOKE_IDENTITY_PORT"}
    compose = {"COMPOSE_ENV_FILES", "COMPOSE_FILE", "COMPOSE_PROJECT_NAME", "COMPOSE_PROFILES"}
    return {
        name: value for name, value in os.environ.items()
        if name in ports or not (name.startswith("CLAIMGRIND_") or name in compose)
    }


def run(script, *arguments):
    """The exit status of a script, which is ended with everything it started if this process is."""
    child = subprocess.Popen(["bash", script, *map(str, arguments)], env=environment(), start_new_session=True)
    try:
        return child.wait()
    except BaseException:
        with contextlib.suppress(ProcessLookupError):
            os.killpg(child.pid, signal.SIGTERM)
        try:
            child.wait(20)
        except subprocess.TimeoutExpired:
            os.killpg(child.pid, signal.SIGKILL)
            child.wait()
        raise


def inputs_digest():
    """Of the files that a standing stack was built from; the checks themselves may change under it."""
    scripts = SCRIPTS.relative_to(ROOT).as_posix()
    listed = subprocess.run(["git", "ls-files", "-z"], cwd=ROOT, check=True, capture_output=True).stdout
    digest = hashlib.sha256()
    for path in sorted(filter(None, listed.decode().split("\0"))):
        checking = path.startswith((f"{scripts}/", f"{BROWSER_CHECKS}/", ".github/")) or path.endswith(".py")
        if compose_input(path) and not checking:
            file = ROOT / path
            content = hashlib.sha256(file.read_bytes()).hexdigest() if file.is_file() else "absent"
            digest.update(f"{path}\0{content}\n".encode())
    return digest.hexdigest()


class Stack:
    def __init__(self, directory, scripts=SCRIPTS, platform=sys.platform):
        self.directory, self.scripts, self.platform = Path(directory), scripts, platform
        self.state_file = self.directory / "state.json"

    @property
    def state(self):
        if not self.state_file.is_file():
            raise Refused(f"{self.directory} holds no complete stack.")
        return json.loads(self.state_file.read_text())

    def note(self, **changes):
        known = json.loads(self.state_file.read_text()) if self.state_file.is_file() else {}
        self.state_file.write_text(json.dumps(known | changes))

    def build(self):
        digest = inputs_digest()
        if run(self.scripts / "set-up.sh", self.directory):
            raise Refused("Set-up failed.")
        self.note(serves="evaluation", passed=[], spent=False, doubtful=None, inputs=digest)

    def serve(self, stack):
        if self.state["serves"] != stack:
            self.note(serves="neither")
            if run(self.scripts / "serve.sh", self.directory, stack):
                raise Refused(f"The {stack} stack did not start.")
            self.note(serves=stack)

    def check(self, check):
        name, state = check["name"], self.state
        if state["spent"] and check["leaves"] != "destroyed":
            raise Refused(f"{name} cannot run: an earlier check destroyed this stack.")
        print(f"\n== {name}", flush=True)
        started = time.monotonic()
        self.note(doubtful=state["doubtful"] or name, spent=state["spent"] or check["leaves"] == "destroyed")
        self.serve(check["stack"])
        work = self.directory / "checks" / name
        shutil.rmtree(work, ignore_errors=True)
        work.mkdir(mode=0o700, parents=True)
        status = run(self.scripts / "checks" / f"{name}.sh", self.directory, work)
        outcome = self.outcomes().get(name)
        if status:
            raise Refused(f"{name} failed with status {status}.")
        if outcome is None:
            raise Refused(f"{name} ended without saying that it passed.")
        if outcome != "passed" and self.platform == "linux":
            raise Refused(f"{name} must be checked on Linux.")
        self.note(doubtful=state["doubtful"], passed=sorted({*state["passed"], name}))
        print(f"== {name}: {outcome}, {time.monotonic() - started:.0f} s", flush=True)

    def outcomes(self):
        return {path.parent.name: path.read_text().strip() for path in self.directory.glob("checks/*/outcome")}

    def remove(self):
        if run(self.scripts / "tear-down.sh", self.directory):
            raise Refused(f"Clean-up failed. Inspect what is left in {self.directory}.")


def run_all(stack, checks):
    for check in checks:
        stack.check(check)
    outcomes = stack.outcomes()
    if outcomes.keys() != {check["name"] for check in checks}:
        raise Refused("The checks that ran are not the listed ones.")
    return [name for name, outcome in outcomes.items() if outcome != "passed"]


def qualify():
    checks = listed_checks()
    started = time.monotonic()
    stack = Stack(tempfile.mkdtemp(prefix="claimgrind-smoke."))
    try:
        stack.build()
        skipped = run_all(stack, checks)
    finally:
        # Whatever ended the run, nothing may cut its clean-up short.
        for interruption in (signal.SIGINT, signal.SIGTERM):
            signal.signal(interruption, signal.SIG_IGN)
        stack.remove()
    print(f"\nCompose smoke passed: {len(checks) - len(skipped)} checks, {time.monotonic() - started:.0f} s.")
    for name in skipped:
        print(f"Not checked on this machine: {name}.")


def build_standing(directory):
    listed_checks()
    directory.mkdir(mode=0o700, parents=True, exist_ok=True)
    if any(directory.iterdir()):
        raise Refused(f"{directory} is not empty.")
    Stack(directory).build()
    print(f"\nThe stack stands. Check it with: python3 eng/compose_smoke.py check {directory} NAME")


def with_predecessors(names, checks, passed):
    known = {check["name"]: check for check in checks}
    unknown = [name for name in names if name not in known]
    if unknown:
        raise Refused(f"Unknown: {', '.join(unknown)}. The checks are: {', '.join(known)}.")
    needed = set(names)
    waiting = list(names)
    while waiting:
        earlier = set(known[waiting.pop()].get("after", [])) - needed - set(passed)
        needed |= earlier
        waiting.extend(earlier)
    return [check for check in checks if check["name"] in needed]


def check_standing(directory, names):
    checks, stack = listed_checks(), Stack(directory)
    if stack.state["inputs"] != inputs_digest():
        raise Refused("The files that this stack was built from have changed. Build another one.")
    shutil.copytree(ROOT / BROWSER_CHECKS, directory / "source" / BROWSER_CHECKS, dirs_exist_ok=True)
    doubtful = stack.state["doubtful"]
    for check in with_predecessors(names, checks, stack.state["passed"]):
        stack.check(check)
    if doubtful:
        print(f"\n{doubtful} failed on this stack before, so what it left may have changed these results.")


def interrupted(number, _frame):
    raise SystemExit(128 + number)


def main(arguments):
    for interruption in (signal.SIGINT, signal.SIGTERM):
        signal.signal(interruption, interrupted)
    try:
        match_command(arguments)
    except Refused as refusal:
        print(f"\n{refusal}", file=sys.stderr)
        return 1
    return 0


def match_command(arguments):
    command, directory, *names = [*arguments, None, None] if len(arguments) < 2 else arguments
    if not arguments:
        qualify()
    elif command == "up" and directory and not names:
        build_standing(Path(directory).resolve())
    elif command == "check" and names:
        check_standing(Path(directory).resolve(), names)
    elif command == "down" and directory and not names:
        Stack(Path(directory).resolve()).remove()
    else:
        print(__doc__, file=sys.stderr)
        raise SystemExit(64)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
