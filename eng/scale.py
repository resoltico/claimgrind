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
import time
from urllib.parse import urlencode, urlsplit


ROOT = Path(__file__).resolve().parents[1]
BATCH = 200
REPEATS = 5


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
            inputs["field:receivedDate"] = f"2026-07-{1 + index % 28:02d}"
            inputs["input:parties"][0]["input:partyName"] = f"Synthetic claimant {index:07d}"
            frames.append(encoded(frame))

        replies = run([cli, "batch"], env=environment, source=b"\n".join(frames) + b"\n").splitlines()
        if len(replies) != last - first or any(
            json.loads(reply)["result"]["outcome"]["kind"] != "ACCEPTED" for reply in replies
        ):
            raise ValueError("The synthetic batch did not record every requested case.")


def request(origin, tls, path, headers, body):
    target = urlsplit(origin)
    if target.scheme != "https" or target.hostname not in ("localhost", "identity.localhost"):
        raise ValueError("The probe requires a loopback HTTPS evaluation installation.")
    # The evaluation identity listens on the local port and presents an identity.localhost SAN.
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


def growth_failures(low, high):
    """Bound allocation-independent growth using end-to-end wall time in the same installation."""
    multiplier = high["cases"] / low["cases"]
    failures = []
    for metric, ceiling, floor in [
        ("writeSeconds", 2, 1),
        # Counts, snapshot traversal, summaries and export can process every accessible case.
        ("readSeconds", multiplier * 1.5, 0.1),
        ("csvSeconds", multiplier * 1.5, 0.5),
        ("verifySeconds", multiplier * 1.5, 0.5),
    ]:
        if low[metric] is None or high[metric] is None:
            continue
        bound = low[metric] * ceiling + floor
        if high[metric] > bound:
            failures.append(f"{metric}: {high[metric]:.3f}s exceeds {bound:.3f}s.")
    return failures


def measure(config, cli, profile, environment, public_environment, size, write_seconds, browser):
    data, send, sign_in = service(config, profile)
    page = {"limit": json.loads((ROOT / "contracts/catalog.json").read_bytes())["limits"]["defaultPageSize"]}
    case_counts = data("case.list", {"view": "ALL", "limit": 1})["viewCounts"]
    views = [count["view"] for count in case_counts]
    timings = {}
    probes = [(f"list/{view}", "case.list", {**page, "view": view}) for view in views]
    probes.extend([
        ("list/search", "case.list", {**page, "view": "ALL", "text": "synthetic claimant"}),
        ("list/snapshot", "case.list", {**page, "view": "NEEDS_ATTENTION", "consistentSnapshot": True}),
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
    paged_csv_seconds = None
    bounded_refusal = json.loads(content).get("outcome", {}).get("kind") if media == "application/json" else None
    if bounded_refusal == "LIMIT_EXCEEDED":
        csv_limit_seconds, csv_seconds = csv_seconds, None
        content, paged_csv_seconds = elapsed(
            lambda: run([cli, "case", "list", "--all", "--format", "csv"], env=environment)
        )
    elif media != "text/csv":
        raise ValueError("The bounded CSV returned an unexpected media type or failure.")

    if sum(1 for _ in csv.reader(io.StringIO(content.decode()))) != size + 1:
        raise ValueError("The complete CSV did not include every synthetic case.")

    administration = [
        "docker", "compose", "--env-file", str(config / "compose.env"),
        "-f", str(ROOT / "deployment/compose.yaml"), "run", "--rm", "--no-deps", "-T",
        "administration",
    ]
    _, verify_seconds = elapsed(lambda: run([*administration, "verify"], env=public_environment))
    row = dict(cases=size, writeSeconds=write_seconds, writesPerSecond=BATCH / write_seconds,
               requestSeconds=timings, readSeconds=max(timings.values()), signInSeconds=sign_in,
               csvSeconds=csv_seconds, csvLimitSeconds=csv_limit_seconds, pagedCsvSeconds=paged_csv_seconds,
               verifySeconds=verify_seconds)
    if browser:
        origin = profile["CLAIMGRIND_SERVICE_URL"]["value"].rstrip("/")
        row.update(json.loads(run(["node", str(ROOT / "eng/scale-browser.mjs"), str(config), origin])))
    return row


def benchmark(config, cli, sizes, browser, seed_only):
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
        _, seconds = elapsed(lambda: seed(cli, environment, 0, seed_only))
        print(json.dumps({"cases": seed_only, "seedSeconds": seconds}))
        return
    previous = 0
    measurements = []
    for size in sizes:
        seed(cli, environment, previous, size - previous - BATCH)
        _, write_seconds = elapsed(lambda: seed(cli, environment, size - BATCH, BATCH))
        previous = size

        row = measure(config, cli, profile, environment, public_environment, size, write_seconds, browser)
        print(json.dumps(row, sort_keys=True), flush=True)
        measurements.append(row)
    check_growth(measurements)


def check_growth(measurements):
    comparisons = [(measurements[0], measurements[-1])]
    bounded = [row for row in measurements if row["csvSeconds"] is not None]
    if len(bounded) < 2:
        raise ValueError("Export growth needs measurements at two sizes that fit in a bounded CSV.")
    if bounded[-1] is not measurements[-1]:
        comparisons.append((bounded[0], bounded[-1]))
    for low, high in comparisons:
        if failures := growth_failures(low, high):
            raise ValueError("Scale growth exceeded the bound. " + " ".join(failures))



def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", type=Path, required=True, help="Disposable evaluation configuration.")
    parser.add_argument("--cli", type=Path, required=True, help="Path to the corresponding claimgrind apphost.")
    parser.add_argument("--sizes", type=int, nargs="+", default=[2000, 12000, 20000])
    parser.add_argument("--seed-only", type=int, help="Record this many synthetic cases without timing reads.")
    parser.add_argument("--browser", action="store_true", help="Measure the signed-in Firefox worklist.")
    args = parser.parse_args()
    if args.seed_only is not None and args.seed_only < 1:
        parser.error("Provide a positive number of cases.")
    if args.seed_only is None and (len(args.sizes) < 2
            or args.sizes[-1] < 10 * args.sizes[0]
            or any(next_size - size < BATCH for size, next_size in zip([0, *args.sizes], args.sizes))):
        parser.error("Provide increasing sizes with a tenfold span and at least 200 new cases per size.")
    try:
        benchmark(args.config.resolve(), args.cli.resolve(), args.sizes, args.browser, args.seed_only)
    except (ValueError, KeyError, OSError, subprocess.TimeoutExpired) as error:
        # Avoid printing arbitrary reply text or configuration contents.
        if type(error) is ValueError:
            sys.exit(str(error))
        sys.exit(f"Scale probe failed ({type(error).__name__}). Check the evaluation profile and service.")


if __name__ == "__main__":
    main()
