#!/usr/bin/env python3
"""Measure a fresh synthetic evaluation installation and check growth through public interfaces."""

import argparse
import csv
import http.client
import io
import json
import os
from pathlib import Path
import re
import ssl
import statistics
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlencode, urlsplit


ROOT = Path(__file__).resolve().parents[1]
BATCH = 200
SCALE_SIZES = (2000, 12000, 20200)
REPEATS = 5
# One account's changes have a budget that holds 1,024 small ones and refills slowly. Only the writer's
# memory keeps it, so a restart before each group times the register and not the budget.
CHANGES_PER_START = 1000
# The stdlib reader accepts quotes inside unquoted fields even in strict mode.
CSV_FIELD = rb'(?:[^",\r\n]*|"(?:[^"]|"")*")'
CSV_RECORD = re.compile(CSV_FIELD + rb'(?:,' + CSV_FIELD + rb')*(?:\r\n|[\r\n]|\Z)')


def encoded(value):
    return json.dumps(value, separators=(",", ":")).encode()


def elapsed(action):
    start = time.monotonic()
    value = action()
    return value, time.monotonic() - start


def run(arguments, *, env=None, source=None, timeout=300):
    result = subprocess.run(arguments, env=env, input=source, capture_output=True, timeout=timeout)
    if result.returncode:
        # CLI output may contain a retry frame. Keep the payload and all credentials private.
        raise ValueError(f"{Path(arguments[0]).name} exited with status {result.returncode}.")
    return result.stdout


def seed(cli, environment, start, count):
    frame = json.loads((ROOT / "examples/01-open.json").read_bytes())
    inputs = frame["input"]["inputs"]
    for first in range(start, start + count, BATCH):
        frames = []
        last = min(first + BATCH, start + count)
        for index in range(first, last):
            inputs["field:policyNumber"] = f"SYN-{index:07d}"
            if index % 10 == 0:
                inputs.pop("field:receivedDate", None)
            else:
                inputs["field:receivedDate"] = f"2026-07-{1 + index % 28:02d}"
            inputs["input:parties"][0]["input:partyName"] = f"Synthetic claimant {index:07d}"
            frames.append(encoded(frame))

        replies = run([cli, "batch"], env=environment, source=b"\n".join(frames) + b"\n").splitlines()
        if len(replies) != last - first or any(
            json.loads(reply)["result"]["outcome"]["kind"] != "ACCEPTED" for reply in replies
        ):
            raise ValueError("The synthetic batch did not record every requested case.")


def compose(config):
    return ["docker", "compose", "--env-file", str(config / "compose.env"),
            "-f", str(ROOT / "deployment/compose.yaml")]


def restart_writer(config, environment):
    run([*compose(config), "restart", "writer"], env=environment)
    run([*compose(config), "up", "--detach", "--no-build", "--no-deps", "--no-recreate",
         "--wait", "--wait-timeout", "240", "writer", "web"], env=environment)


def grow(config, cli, environment, public_environment, previous, size):
    """Seeds up to size and returns the seconds of the last batch, which follows a warm-up."""
    # A shorter group comes first, so the last one always warms the writer before the timing.
    for last in reversed(range(size, previous, -CHANGES_PER_START)):
        restart_writer(config, public_environment)
        first = max(previous, last - CHANGES_PER_START)
        timed = max(first, last - BATCH)
        seed(cli, environment, first, timed - first)
        _, seconds = elapsed(lambda: seed(cli, environment, timed, last - timed))
    return seconds


def request(origin, tls, path, headers, body):
    target = urlsplit(origin)
    if target.scheme != "https" or target.hostname not in ("claimgrind.localhost", "identity.localhost"):
        raise ValueError("The probe requires a loopback HTTPS evaluation installation.")
    # Both evaluation services listen on local ports and present their own names.
    with_connection = http.client.HTTPSConnection(target.hostname, target.port, context=tls, timeout=300)
    try:
        with_connection.request("POST", target.path + path, body=body, headers=headers)
        response = with_connection.getresponse()
        data = response.read()
        if response.status != 200:
            raise ValueError(f"{path} returned HTTP {response.status}.")
        return response.headers.get_content_type(), data
    finally:
        with_connection.close()


def service(config, profile):
    tls = ssl.create_default_context(cafile=str(config / "ca.pem"))
    tls.minimum_version = ssl.TLSVersion.TLSv1_2
    issuer = profile["CLAIMGRIND_OIDC_ISSUER"]["value"]
    origin = profile["CLAIMGRIND_SERVICE_URL"]["value"].rstrip("/")
    secret = (config / "service-client.secret").read_text().strip()
    body = urlencode({
        "grant_type": "client_credentials",
        "client_id": profile["CLAIMGRIND_OIDC_CLIENT_ID"]["value"],
        "client_secret": secret,
    }).encode()
    (_, response), sign_in = elapsed(lambda: request(
        issuer, tls, "/protocol/openid-connect/token",
        {"Content-Type": "application/x-www-form-urlencoded"}, body,
    ))
    access = json.loads(response)["access_token"]
    contract = re.search(r'consumerContractIdentity = "([0-9a-f]{64})";',
                         (ROOT / "contracts/client.ts").read_text())[1]
    headers = {
        "Content-Type": "application/json",
        "Authorization": "Bearer " + access,
        "ClaimGrind-Contract": contract,
    }

    def send(endpoint, payload):
        return request(origin, tls, "/api/" + endpoint, headers, encoded(payload))

    def data(endpoint, payload):
        _, raw = send(endpoint, payload)
        outcome = json.loads(raw)["outcome"]
        if outcome["kind"] != "SUCCEEDED":
            raise ValueError(f"{endpoint} returned {outcome['kind']}.")
        return outcome["data"]

    context = data("context", {})
    headers["ClaimGrind-Installation"] = context.get("installationId") or context["terminationScope"]["installationId"]
    return data, send, sign_in


def plan_nodes(plan):
    yield plan
    for child in plan.get("Plans", []):
        yield from plan_nodes(child)


def visited_rows(node):
    return sum(node.get(field, 0) for field in (
        "Actual Rows", "Rows Removed by Filter", "Rows Removed by Index Recheck",
    )) * node["Actual Loops"]


def page_scan_rows(plan, expected_index):
    """Count work at the base case scan. A sort can conceal a scan that grows with the register."""
    all_nodes = list(plan_nodes(plan))
    scans = [node for node in all_nodes if node.get("Relation Name") == "cases"]
    if (len(scans) != 1 or scans[0].get("Index Name") != expected_index
            or scans[0].get("Node Type") not in {"Index Scan", "Index Only Scan"}
            or any(node["Node Type"] in {"Sort", "Incremental Sort"} for node in all_nodes)):
        raise ValueError(f"The indexed page must use {expected_index} without sorting the case set.")
    return visited_rows(scans[0])


def deep_page_rows(plan, page_size):
    """Allow ordering a bounded union of candidate ranges, including small bitmap scans."""
    lookahead = page_size + 1
    # Three disjoint ranges need at most one lookahead window each. Allow another
    # window per range for small bitmap scans at ties, without allowing a prefix scan.
    bound = 6 * lookahead
    nodes = list(plan_nodes(plan))
    scans = [node for node in nodes if node.get("Relation Name") == "cases"]
    rows = sum(visited_rows(node) for node in scans)
    bitmap_rows = sum(visited_rows(child) for scan in scans for child in plan_nodes(scan)
                      if child["Node Type"] == "Bitmap Index Scan")
    sort_inputs = [sum(child["Actual Rows"] * child["Actual Loops"] for child in node["Plans"])
                   for node in nodes if node["Node Type"] in {"Sort", "Incremental Sort"}]
    if not scans or plan["Actual Rows"] != lookahead:
        raise ValueError("The deep page must read a complete lookahead window.")
    if max(rows, bitmap_rows, *sort_inputs) > bound:
        raise ValueError(f"The deep page exceeds {bound} candidate rows of work.")
    return rows


def page_plans(compose, sql, environment):
    raw = run([
        *compose, "exec", "-T", "postgres", "psql", "-XqAtw", "-v", "ON_ERROR_STOP=1",
        "-h", "/var/run/postgresql", "-U", "postgres", "-d", "claimgrind",
    ], env=environment, source=sql).decode()
    expected = {"NEEDS_ATTENTION": "cases_follow_up", "UNASSIGNED": "cases_received", "ALL": "cases_recent"}
    decoder = json.JSONDecoder()
    evidence = {}
    for view, index in expected.items():
        plan, consumed = decoder.raw_decode(raw.lstrip())
        raw = raw.lstrip()[consumed:]
        root = plan[0]["Plan"]
        evidence[view] = {"index": index, "rowsVisited": page_scan_rows(root, index),
                          "executionMilliseconds": plan[0]["Execution Time"]}
    page_size = json.loads((ROOT / "contracts/catalog.json").read_bytes())["limits"]["maximumPageSize"]
    for view in ("RECENT_DEEP", "RECEIVED_DEEP", "RECEIVED_NULL_DEEP", "REMINDER_NULL_DEEP"):
        plan, consumed = decoder.raw_decode(raw.lstrip())
        raw = raw.lstrip()[consumed:]
        evidence[view] = {"rowsVisited": deep_page_rows(plan[0]["Plan"], page_size),
                          "executionMilliseconds": plan[0]["Execution Time"]}
    if raw.strip():
        raise ValueError("Unexpected additional page plan evidence.")
    return evidence


def page_sql():
    project = "tests/ClaimGrind.IntegrationTests"
    # This producer uses only local source and fixed synthetic inputs. Let the
    # compiler and test runner print diagnostics without passing profile settings.
    environment = {key: value for key, value in os.environ.items() if not key.startswith("CLAIMGRIND_")}
    with tempfile.TemporaryDirectory(prefix="claimgrind-scale-plan-") as directory:
        path = Path(directory) / "probe.sql"
        try:
            subprocess.run(["dotnet", "restore", project, "--locked-mode"],
                           env=environment, check=True, timeout=300)
            subprocess.run(
                ["dotnet", "test", "--project", project, "--configuration", "Release", "--no-restore",
                 "--zero-tests-policy=strict", "--filter", "FullyQualifiedName=write the scale page plan probe"],
                env={**environment, "CLAIMGRIND_SCALE_PLAN_FILE": str(path)}, check=True, timeout=300,
            )
        except subprocess.CalledProcessError:
            raise ValueError("The scale page plan could not be generated. See the local .NET diagnostics above.") from None
        return path.read_bytes()


def growth_failures(low, high):
    """Bound indexed page work, batch costs, and separately measured selection-wide work."""
    multiplier = high["cases"] / low["cases"]
    failures = []
    for view, baseline in low["pagePlans"].items():
        rows = high["pagePlans"][view]["rowsVisited"]
        bound = 2 * baseline["rowsVisited"]
        if view.endswith("_DEEP"):
            # The structural ceiling is checked per plan, even when the planner switches paths.
            continue
        if rows > bound:
            failures.append(f"{view} page rows: {rows} exceeds {bound}.")
    for metric, before in low["requestSeconds"].items():
        after = high["requestSeconds"][metric]
        bound = before * multiplier * 1.5 + 0.1
        if after > bound:
            failures.append(f"{metric}: {after:.3f}s exceeds {bound:.3f}s.")
    for metric, ceiling, floor in [
        ("writeSeconds", 2, 1),
        ("csvSeconds", multiplier * 1.5, 0.5),
        ("pagedCsvSeconds", multiplier * 1.5, 1),
        ("verifySeconds", multiplier * 1.5, 0.5),
    ]:
        if metric == "csvSeconds" and high[metric] is None:
            continue
        bound = low[metric] * ceiling + floor
        if high[metric] > bound:
            failures.append(f"{metric}: {high[metric]:.3f}s exceeds {bound:.3f}s.")
    return failures


def check_csv_cases(content, size):
    """Both export paths must contain each seeded policy number exactly once."""
    offset = 0
    while offset < len(content):
        record = CSV_RECORD.match(content, offset)
        if record is None:
            raise ValueError("The case CSV has malformed quoting.")
        offset = record.end()

    try:
        rows = csv.reader(io.StringIO(content.decode(), newline=""), strict=True)
        header = next(rows, [])
        if header.count("policyNumber") != 1:
            raise ValueError("The case CSV must have one policyNumber column.")
        policy_column = header.index("policyNumber")
        missing = {f"SYN-{index:07d}" for index in range(size)}
        for row in rows:
            if len(row) != len(header):
                raise ValueError("A case CSV record has a different width from the header.")
            number = row[policy_column]
            if number not in missing:
                raise ValueError("The case CSV contains a duplicate or unexpected synthetic policy number.")
            missing.remove(number)
    except (csv.Error, UnicodeDecodeError):
        raise ValueError("The case CSV is malformed or is not UTF-8.") from None
    if missing:
        raise ValueError("The case CSV is missing synthetic policy numbers.")


def measure(config, cli, profile, environment, public_environment, size, write_seconds, browser, sql):
    data, send, sign_in = service(config, profile)
    page = {"limit": json.loads((ROOT / "contracts/catalog.json").read_bytes())["limits"]["defaultPageSize"]}
    case_counts = data("case.list", {"view": "ALL", "limit": 1})["viewCounts"]
    views = [count["view"] for count in case_counts]
    timings = {}
    probes = [(f"list/{view}", "case.list", {**page, "view": view}) for view in views]
    probes.extend([
        ("list/search", "case.list", {**page, "view": "ALL", "text": "synthetic claimant"}),
        ("summary", "case.summary", page),
        ("views", "work.views", {}),
    ])
    for label, endpoint, payload in probes:
        data(endpoint, payload)
        timings[label] = statistics.median(
            elapsed(lambda: data(endpoint, payload))[1] for _ in range(REPEATS)
        )

    (media, content), csv_seconds = elapsed(lambda: send("export", {"query": "case.list", "selection": {}}))
    csv_limit_seconds = None
    bounded_refusal = json.loads(content).get("outcome", {}).get("kind") if media == "application/json" else None
    if bounded_refusal == "LIMIT_EXCEEDED":
        csv_limit_seconds, csv_seconds = csv_seconds, None
    elif media != "text/csv":
        raise ValueError("The bounded CSV returned an unexpected media type or failure.")

    if csv_seconds is not None:
        check_csv_cases(content, size)
    content, paged_csv_seconds = elapsed(
        lambda: run([cli, "case", "list", "--all", "--format", "csv"], env=environment)
    )
    check_csv_cases(content, size)

    indexed = page_plans(compose(config), sql, public_environment)
    administration = [*compose(config), "run", "--rm", "--no-deps", "-T", "administration"]
    _, verify_seconds = elapsed(lambda: run([*administration, "verify"], env=public_environment))
    row = dict(cases=size, writeSeconds=write_seconds, writesPerSecond=BATCH / write_seconds,
               pagePlans=indexed, requestSeconds=timings, signInSeconds=sign_in,
               csvSeconds=csv_seconds, csvLimitSeconds=csv_limit_seconds, pagedCsvSeconds=paged_csv_seconds,
               verifySeconds=verify_seconds)
    if browser:
        origin = profile["CLAIMGRIND_SERVICE_URL"]["value"].rstrip("/")
        row.update(json.loads(run(["node", str(ROOT / "eng/scale-browser.mjs"), str(config), origin])))
    return row


def benchmark(config, cli, browser, seed_only):
    public_environment = {
        key: value for key, value in os.environ.items()
        if not key.startswith(("CLAIMGRIND_", "COMPOSE_"))
    }
    environment = dict(
        public_environment,
        XDG_CONFIG_HOME=str(config / "automation-cli"),
        XDG_STATE_HOME=str(config / "automation-state"),
        CLAIMGRIND_OIDC_CLIENT_SECRET_FILE=str(config / "service-client.secret"),
        CLAIMGRIND_LANGUAGE="en",
    )
    profile = json.loads(run([cli, "configure", "--show", "--format", "json"], env=environment))["settings"]

    data, _, _ = service(config, profile)
    counts = data("case.list", {"view": "ALL", "limit": 1})["viewCounts"]
    if next(count["count"] for count in counts if count["view"] == "ALL") != 0:
        raise ValueError("Use a fresh evaluation installation with no cases.")
    if seed_only is not None:
        _, seconds = elapsed(lambda: grow(config, cli, environment, public_environment, 0, seed_only))
        print(json.dumps({"cases": seed_only, "seedSeconds": seconds}))
        return
    sql = page_sql()
    previous = 0
    measurements = []
    for size in SCALE_SIZES:
        write_seconds = grow(config, cli, environment, public_environment, previous, size)
        previous = size

        row = measure(config, cli, profile, environment, public_environment, size, write_seconds, browser, sql)
        print(json.dumps(row, sort_keys=True), flush=True)
        measurements.append(row)
    check_growth(measurements)


def check_growth(measurements):
    comparisons = [(measurements[0], high) for high in measurements[1:]]
    bounded = [row for row in measurements if row["csvSeconds"] is not None]
    if len(bounded) < 2:
        raise ValueError("Export growth needs measurements at two sizes that fit in a bounded CSV.")
    for low, high in comparisons:
        if failures := growth_failures(low, high):
            raise ValueError("Scale growth exceeded the bound. " + " ".join(failures))



def main():
    sizes = ", ".join(f"{size:,}" for size in SCALE_SIZES)
    parser = argparse.ArgumentParser(description=f"Measure a fresh synthetic register at {sizes} cases.")
    parser.add_argument("--config", type=Path, required=True, help="Disposable evaluation configuration.")
    parser.add_argument("--cli", type=Path, required=True, help="Path to the corresponding claimgrind apphost.")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--seed-only", type=int, help="Record any positive number of synthetic cases without timing.")
    mode.add_argument("--browser", action="store_true", help="Measure the signed-in Firefox worklist.")
    args = parser.parse_args()
    if args.seed_only is not None and args.seed_only < 1:
        parser.error("Provide a positive number of cases.")
    try:
        benchmark(args.config.resolve(), args.cli.resolve(), args.browser, args.seed_only)
    except (ValueError, KeyError, OSError, subprocess.TimeoutExpired) as error:
        # Avoid printing arbitrary reply text or configuration contents.
        if type(error) is ValueError:
            sys.exit(str(error))
        sys.exit(f"Scale probe failed ({type(error).__name__}). Check the evaluation profile and service.")


if __name__ == "__main__":
    main()
