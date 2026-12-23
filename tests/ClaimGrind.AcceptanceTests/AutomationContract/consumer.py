"""Independent HTTPS and subprocess consumer for the disposable published ClaimGrind fixture."""
import csv
import errno
from hashlib import sha256
from http.client import HTTPSConnection
import io
import json
import os
import pty
from pathlib import Path
import re
import select
import signal
import ssl
import subprocess
import sys
import termios
import time
from urllib.parse import urlsplit
import uuid

import regex
from jsonschema import Draft202012Validator, FormatChecker, ValidationError, validators


def assert_pattern(validator, pattern, value, schema):
    if isinstance(value, str) and not regex.search(pattern, value):
        yield ValidationError("string disagrees with its published pattern")


Validator = validators.extend(Draft202012Validator, {"pattern": assert_pattern})
fixture = json.load(sys.stdin)
origin = urlsplit(fixture["origin"])
assert origin.scheme == "https" and origin.hostname == "localhost"
backend = urlsplit(fixture["backend"])
assert backend.scheme == "https" and backend.hostname == "localhost"
root = Path(fixture["root"])
contract = json.loads((root / "contracts/openapi.json").read_bytes())
identity = re.search(r'consumerContractIdentity = "([0-9a-f]{64})";',
                     (root / "contracts/client.ts").read_text())[1]
schema_components = contract["components"]
env = {**os.environ, **fixture["environment"], "CLAIMGRIND_LANGUAGE": "en",
       "XDG_CONFIG_HOME": str(Path(fixture["directory"]) / "probe-config"),
       "XDG_STATE_HOME": str(Path(fixture["directory"]) / "probe-state")}
tls = ssl.create_default_context(cafile=env["CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE"])
tls.minimum_version = ssl.TLSVersion.TLSv1_2
# Keep CA and hostname checks. The disposable backend certificate predates strict AKI checking.
tls.verify_flags &= ~ssl.VERIFY_X509_STRICT
installation = None
json_replies = 0


def encode(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode()


def strict_object(members):
    result = dict(members)
    assert len(result) == len(members), "duplicate JSON members"
    return result


def not_integer(token):
    raise AssertionError(f"non-integer token {token}")


def integer(token):
    value = int(token)
    assert abs(value) <= 9007199254740991
    return value


def decode(body):
    return json.loads(body.decode("utf-8"), object_pairs_hook=strict_object,
                      parse_float=not_integer, parse_constant=not_integer, parse_int=integer)


def http(endpoint, payload=None, *, raw=None, headers=(), method="POST", chunked=False, bind_installation=True):
    global json_replies
    path = endpoint if endpoint.startswith("/") else "/api/" + endpoint
    raw = encode(payload) if payload is not None else raw
    defaults = {"Host": origin.netloc, "Authorization": "Bearer " + fixture["token"], "ClaimGrind-Contract": identity}
    if bind_installation and installation is not None:
        defaults["ClaimGrind-Installation"] = installation
    if raw is not None:
        defaults["Content-Type"] = "application/json"
        if chunked:
            defaults["Transfer-Encoding"] = "chunked"
        else:
            defaults["Content-Length"] = str(len(raw))
    supplied = {name.lower() for name, _ in headers}
    connection = HTTPSConnection("localhost", backend.port, context=tls, timeout=30)
    try:
        connection.putrequest(method, path, skip_host=True, skip_accept_encoding=True)
        for name, value in [(key, value) for key, value in defaults.items() if key.lower() not in supplied] + list(headers):
            connection.putheader(name, value)
        if chunked:
            connection.endheaders(iter([raw[:1024], raw[1024:]]), encode_chunked=True)
        else:
            connection.endheaders(raw)
        response = connection.getresponse()
        status, media, metadata, body = response.status, response.headers.get_content_type(), response.headers, response.read()
    finally:
        connection.close()
    if media == "application/json":
        json_replies += 1
        body = decode(body)
        methods = contract["paths"].get(path.split("?", 1)[0], {})
        operation = methods.get(method.lower()) or next(iter(methods.values()), None)
        if operation:
            entry = operation["responses"][str(status)]
            if "$ref" in entry:
                entry = schema_components["responses"][entry["$ref"].rsplit("/", 1)[1]]
            schema = entry["content"][media]["schema"]
            Validator({**schema, "components": schema_components}, format_checker=FormatChecker()).validate(body)
    return status, media, metadata, body


def host(reply, status, code, *, problem=None):
    assert reply[0] == status and reply[1] == "application/json", reply[:2]
    failure = {"code": code, "phase": "NOT_STARTED"}
    if problem is not None:
        failure["problem"] = problem
    assert reply[3] == {"hostFailure": failure}, reply[3]


def header_problem(name, reason):
    return {"location": "HEADER", "name": name, "reason": reason}


def body_problem(reason, pointer=""):
    return {"location": "BODY", "pointer": pointer, "reason": reason}


def outcome(reply, kind="SUCCEEDED"):
    assert reply[:2] == (200, "application/json"), reply[:2]
    value = reply[3]["outcome"]
    assert value["kind"] == kind, value["kind"]
    return value


def cli(args, source=b"", environment=env, stdout=subprocess.PIPE):
    return subprocess.run(["dotnet", fixture["cli"], *args], cwd=fixture["directory"],
                          env=environment, input=source, stdout=stdout, stderr=subprocess.PIPE, timeout=45)


def wait_for_prompt(child):
    guidance = bytearray()
    deadline = time.monotonic() + 30
    while b" to confirm: " not in guidance:
        remaining = max(0, deadline - time.monotonic())
        ready, _, _ = select.select([child.stderr], [], [], remaining)
        assert ready, "confirmation prompt did not arrive"
        chunk = os.read(child.stderr.fileno(), 4096)
        assert chunk, "CLI closed stderr before its confirmation prompt"
        guidance.extend(chunk)
        assert len(guidance) < 65536, "confirmation guidance exceeded the probe budget"
    return bytes(guidance)


def terminal_command(*args):
    launcher = Path(__file__).resolve().parent.parent / "PtyChild.py"
    return [sys.executable, "-I", str(launcher), "dotnet", fixture["cli"], *args]


def terminal_cli(args, answer, environment=env, *, interrupt=None, before_signal=wait_for_prompt):
    master, slave = pty.openpty()
    try:
        with subprocess.Popen(
            terminal_command(*args),
            cwd=fixture["directory"], env=environment, stdin=slave,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        ) as child:
            os.close(slave)
            slave = None
            try:
                guidance = b""
                if answer == b"\x04":
                    guidance = wait_for_prompt(child)
                    # .NET reads terminal input in noncanonical mode. A Ctrl-D sent
                    # before that transition can be consumed by the PTY line discipline.
                    deadline = time.monotonic() + 5
                    while termios.tcgetattr(master)[3] & termios.ICANON:
                        assert child.poll() is None and time.monotonic() < deadline, "terminal read did not start"
                        time.sleep(0.01)
                if answer is not None:
                    os.write(master, answer)
                if interrupt is not None:
                    guidance += before_signal(child)
                    child.send_signal(interrupt)
                stdout, stderr = child.communicate(timeout=45 if interrupt is None else 8)
            except BaseException:
                child.kill()
                child.communicate()
                raise
            return subprocess.CompletedProcess(args, child.returncode, stdout, guidance + stderr)
    finally:
        if slave is not None:
            os.close(slave)
        os.close(master)


def success_frame(result, code):
    assert result.returncode == code, (result.returncode, result.stderr[:100])
    assert result.stdout.endswith(b"\n") and len(result.stdout.splitlines()) == 1, (result.stdout[:400], result.stderr[:600])
    return decode(result.stdout)


passed_groups = 0


def note(label):
    global passed_groups
    passed_groups += 1
    print(f"PASS {label}", flush=True)


def host_status_schema(status):
    response = schema_components["responses"][f"Host{status}"]
    schema = response["content"]["application/json"]["schema"]
    return Validator({**schema, "components": schema_components})


for code, expected_phase in (
    ("SESSION_STORE_UNAVAILABLE", "NOT_STARTED"),
    ("LOGOUT_UNCONFIRMED", None),
    ("RUNTIME_STOPPING", "NOT_STARTED"),
    ("WITNESS_UNAVAILABLE", "NOT_STARTED"),
    ("WITNESS_INACTIVE", "NOT_STARTED"),
    ("REGISTER_UNAVAILABLE", "NOT_STARTED"),
):
    envelope = {"hostFailure": {"code": code, "phase": expected_phase}}
    assert host_status_schema(503).is_valid(envelope)
    assert not host_status_schema(500).is_valid(envelope)
    wrong = {"hostFailure": {"code": code, "phase": "STARTED_UNCONFIRMED"}}
    assert not host_status_schema(503).is_valid(wrong)
note("new host refusals agree with status and authoritative phase")

def endpoint_status_schema(endpoint, method, status):
    entry = contract["paths"][endpoint][method]["responses"][str(status)]
    if "$ref" in entry:
        entry = schema_components["responses"][entry["$ref"].rsplit("/", 1)[1]]
    schema = entry["content"]["application/json"]["schema"]
    return Validator({**schema, "components": schema_components}, format_checker=FormatChecker())


temporary_reply = {"outcome": {"kind": "FAILED", "fault": {
    "code": "CORE_STORE_UNAVAILABLE",
    "messageId": "fault.CORE_STORE_UNAVAILABLE",
    "action": "RETRY_SAFE",
}}}
assert endpoint_status_schema("/api/session", "get", 503).is_valid(temporary_reply)
assert not endpoint_status_schema("/api/session", "get", 200).is_valid(temporary_reply)
assert endpoint_status_schema("/api/session", "get", 503).is_valid({
    "hostFailure": {"code": "SESSION_STORE_UNAVAILABLE", "phase": "NOT_STARTED"},
})
note("HTTP 503 keeps application failure separate from a pre-invocation host refusal")

context = outcome(http("context", {}))["data"]
installation = context.get("installationId") or context["terminationScope"]["installationId"]
assert installation
missing = {"target": {"kind": "ID", "caseId": "00000000-0000-4000-8000-000000000001"}}
req = {"limit": 1}
assert http("case.list", req)[3]["representation"] == "DATA"
assert http("case.list", req, headers=(("cLaImGrInD-RePrEsEnTaTiOn", " HUMAN\t"),))[3]["representation"] == "HUMAN"
representation_header = "ClaimGrind-Representation"
for values, reason in ((("human",), "INVALID"), (("DATA, DATA",), "INVALID"),
                       (("DATA", "DATA"), "DUPLICATE"), (("DATA", "HUMAN"), "DUPLICATE")):
    host(http("case.list", req, headers=tuple((representation_header, value) for value in values)),
         400, "INPUT_INVALID", problem=header_problem(representation_header, reason))
installation_header = "ClaimGrind-Installation"
lookup = {"operationId": str(uuid.uuid7())}
for values, reason in (((), "MISSING"), (("invalid",), "INVALID"), ((installation, installation), "DUPLICATE")):
    host(http("operation.get", lookup, bind_installation=False,
              headers=tuple((installation_header, value) for value in values)),
         400, "INPUT_INVALID", problem=header_problem(installation_header, reason))
for endpoint in ("export", "attachment.download", "attachment.preview"):
    host(http(endpoint, {}, headers=(("ClaimGrind-Representation", "DATA"),)), 400, "INPUT_INVALID")
    assert all(item["name"] != "ClaimGrind-Representation" for item in contract["paths"]["/api/" + endpoint]["post"]["parameters"])
host(http("session", method="GET", headers=(("ClaimGrind-Representation", "DATA"),)), 400, "INPUT_INVALID")
note("API-5 canonical singleton, default, duplicates and inapplicable selectors")

for media in ("application/json", "Application/JSON; Charset=UTF-8", 'application/json; charset="UTF-8"'):
    outcome(http("case.list", req, headers=(("Content-Type", media),)))
for values in [("text/plain",), ("application/json; nonsense",), ("application/json; charset=utf-16",),
               ("application/json; charset=utf-8; charset=utf-8",), ("application/json, application/json",),
               ("application/json", "application/json")]:
    host(http("case.list", req, headers=tuple(("Content-Type", value) for value in values)), 415, "MEDIA_TYPE_REJECTED")
note("API-6 bare, parameterized and quoted media with typed malformed-media controls")

profile = contract["x-claimgrind-json-profile"]
assert [profile[key] for key in ("maximumRequestBytes", "maximumResponseBytes", "maximumDepth")] == [65536, 4194304, 32]
raw = '{"limit":1,"text":"Rīga"}'.encode()
for chunked in (False, True):
    exact = http("case.list", raw=raw.ljust(65536, b" "), chunked=chunked)
    assert exact[0] == 200, (chunked, exact[0])
    outcome(exact)
    host(http("case.list", raw=raw.ljust(65537, b" "), chunked=chunked), 413, "BODY_TOO_LARGE")
for raw, reason in ((b'{"limit":1,"\\u006cimit":2}', "DUPLICATE"), (b'{"limit":1,"limit":1}', "DUPLICATE"),
                    (b'{"limit":1.0}', "NUMBER"), (b'{"limit":1e0}', "NUMBER"),
                    (b'{"limit":9007199254740992}', "NUMBER"), (b'\xef\xbb\xbf{"limit":1}', "BOM"),
                    (b'{"limit":1}{}', "NOT_JSON")):
    host(http("case.list", raw=raw), 400, "INPUT_INVALID", problem=body_problem(reason))
host(http("case.list", {"limit": "private-canary"}), 400, "INPUT_INVALID", problem=body_problem("SCHEMA", "/limit"))
host(http("case.list", {"private-canary": 1}), 400, "INPUT_INVALID", problem=body_problem("MEMBER_UNKNOWN"))
note("API-3 declared and chunked request bounds, BYTE-1 HTTP lexical controls")

for endpoint, allowed in (
    ("case.get", "POST"), ("session", "GET"), ("session.logout", "POST"), ("export", "POST"),
    ("attachment.upload", "POST"), ("attachment.download", "POST"), ("attachment.preview", "POST"),
    ("/health/live", "GET"), ("/health/ready", "GET"),
    ("/attachment-preview/viewer", "GET, HEAD"),
):
    result = http(endpoint, method="GET" if allowed == "POST" else "POST")
    host(result, 405, "METHOD_REJECTED")
    methods = [value.strip() for value in ",".join(result[2].get_all("Allow", [])).split(",")]
    assert methods == allowed.split(", "), (endpoint, methods)
# Dependency detail is answered only on the writer's private health socket.
for private in ("/health/primary", "/health/recovery", "/health/identity", "/health/started"):
    host(http(private, method="GET"), 404, "ENDPOINT_MISSING")
for alias in ("CASE.GET", "missing", "case.get/", "%63ase.get"):
    host(http(alias, method="GET"), 404, "ENDPOINT_MISSING")
assert outcome(http("case.get?test=1", missing), "REJECTED")["rejection"]["code"] == "RESOURCE_UNAVAILABLE"
note("API-4 exact paths, query handling and 13 Allow controls")

for path in ("/api-extra", "/api/missing.endpoint", "/healthz", "/health/unknown"):
    host(http(path, method="GET"), 404, "ENDPOINT_MISSING")
assert http("/case%00s", method="GET")[0] == 400
note("reserved prefixes and HTTP/1.1 malformed-path rejection")

wrong = http("case.get", missing, headers=(("ClaimGrind-Contract", "9810a217c7712f84c76f102f2d9868629c26bf8b85180fd3fa310515300bee9c"),))
host(wrong, 409, "CONTRACT_MISMATCH")
assert wrong[2]["ClaimGrind-Host-Contract"] == identity
assert decode(cli(["version", "--json"]).stdout)["contractIdentity"] == identity
for schema, size in (("invocation", 131072), ("response", None)):
    result = cli(["schema", schema])
    assert result.returncode == 0
    framing = decode(result.stdout)["x-claimgrind-cli-framing"]
    assert framing["maximumDepth"] == 33 and framing["payloadProfile"] == profile
    assert framing["maximumBytes"] == size if size else framing["maximumBytes"] > 4194304
note("END-1 same fingerprint, stale rejection, CLI schema bounds")

good = encode({"endpoint": "case.list", "input": req})
bad = encode({"endpoint": "case.get", "input": missing})
invalid_frame = b'{"endpoint":'
result = cli(["batch"], b"\n".join([good, invalid_frame, bad, good]) + b"\n")
assert result.returncode == 64 and result.stdout.count(b"\n") == 4
first, malformed, refused, last = (decode(line) for line in result.stdout.splitlines())
assert [item["delivery"] for item in (first, malformed, refused, last)] == [
    "DELIVERED", "NOT_SENT", "DELIVERED", "DELIVERED"]
assert first["result"]["outcome"]["kind"] == last["result"]["outcome"]["kind"] == "SUCCEEDED"
assert malformed["delivery"] == "NOT_SENT" and malformed["result"]["localFailure"]["reason"] == "NOT_JSON"
assert refused["result"]["outcome"]["rejection"]["code"] == "RESOURCE_UNAVAILABLE"
assert cli(["batch"]).returncode == 0
normal = cli(["batch"], good + b"\n" + good)
assert normal.returncode == 0 and normal.stdout.count(b"\n") == 2
pending = encode({"endpoint": "operation.get", "input": {"operationId":str(uuid.uuid7())}})
result = cli(["batch"], b"\n".join([good, invalid_frame, bad, pending, good]) + b"\n")
assert result.returncode == 4 and result.stdout.count(b"\n") == 5
first, malformed, refused, waiting, last = (decode(line) for line in result.stdout.splitlines())
assert [item["delivery"] for item in (first, malformed, refused, waiting, last)] == [
    "DELIVERED", "NOT_SENT", "DELIVERED", "DELIVERED", "DELIVERED"]
assert malformed["result"]["localFailure"]["reason"] == "NOT_JSON"
assert [item["result"]["outcome"]["kind"] for item in (first, refused, waiting, last)] == [
    "SUCCEEDED", "REJECTED", "PENDING", "SUCCEEDED"]
note("CLI-1 mixed, empty and all-good batches, CLI-2 pending read continues")

minted = encode({"endpoint": "operation.execute", "input": {
    "task": "case.open", "binding": {"kind": "CASE", "expectedRevision": 0}, "inputs": {},
}})
generated = cli(["batch"], minted + b"\n" + minted + b"\n")
assert generated.returncode == 0
generated_replies = [decode(line) for line in generated.stdout.splitlines()]
assert len(generated_replies) == 2
generated_ids = [reply["operationId"] for reply in generated_replies]
assert generated_ids[0] != generated_ids[1]
assert all(uuid.UUID(value).version == 7 for value in generated_ids)
assert generated.stderr == b"".join(
    b"operation-id " + value.encode("ascii") + b"\n" for value in generated_ids
)
note("CLI pre-dispatch batch operation IDs match the two delivered frames")


outsider = {k: v for k, v in env.items() if not k.startswith("CLAIMGRIND_")}
outsider.update(fixture["outsider"])
outsider["CLAIMGRIND_LANGUAGE"] = "en"
context_reply = success_frame(cli(["call"], encode({"endpoint": "context", "input": {}}), outsider), 0)
assert context_reply["result"]["outcome"]["data"]["requester"]["kind"] == "NOT_REGISTERED"
operation = str(uuid.uuid7())
request = {"operationId": operation, "task": "case.open", "binding": {"kind": "CASE", "expectedRevision": 0}, "inputs": {}}
for endpoint in ("operation.execute", "operation.preview"):
    result = cli(["call"], encode({"endpoint": endpoint, "input": request}), outsider)
    reply = success_frame(result, 2)
    assert not result.stderr
    assert (reply["endpoint"], reply["operationId"], reply["delivery"]) == (endpoint, operation, "NOT_SENT")
    assert reply["result"] == {"preparationFailure": {"step": "CONTEXT", "cause": {
        "kind": "REQUESTER", "requester": {"state": "NOT_REGISTERED", "action": "REQUEST_ACCESS"}}}}
assert outcome(http("operation.get", {"operationId": operation}), "PENDING")["kind"] == "PENDING"
note("CLI-4 unregistered direct context and both correlated NOT_SENT outcomes")


def open_case(policy, amount=None):
    fields = {"field:policyNumber": policy, "field:receivedDate": "2026-08-03",
              "field:incidentDescription": "Rīga العربية 🙂"}
    if amount is not None:
        fields.update({"field:claimedAmount": amount, "field:claimedCurrency": "EUR"})
    request = {"task":"case.open", "operationId":str(uuid.uuid7()),
               "binding":{"kind":"CASE","expectedRevision":0}, "inputs":fields}
    preview = http("operation.preview", request)
    assert preview[3]["operationId"] == request["operationId"]
    outcome(preview, "REVIEWED")
    accepted = outcome(http("operation.execute", request), "ACCEPTED")
    outcome(http("operation.execute", request), "ALREADY_ACCEPTED")
    return {"kind": "ID", "caseId": accepted["data"]["subject"]["caseId"]}


precision_probe = {"task": "case.open", "operationId": str(uuid.uuid7()),
                   "binding": {"kind": "CASE", "expectedRevision": 0},
                   "inputs": {"field:claimedAmount": "999999999999999999.999",
                              "field:claimedCurrency": "EUR"}}
precision_refusal = outcome(http("operation.preview", precision_probe), "REJECTED")
assert b"MONEY_FRACTION_DIGITS" in encode(precision_refusal)
target = open_case("PROBE-exact", "999999999999999999.99")
open_case("PROBE-zero", "0")
read = outcome(http("case.get", {"target": target}))["data"]
assert "999999999999999999.99" in encode(read).decode() and "Rīga العربية 🙂" in encode(read).decode()
assert re.fullmatch(r".*\.\d{6}Z", read["changedAt"])
export_contract = contract["paths"]["/api/export"]["post"]["responses"]["200"]["headers"]
csv_only = ("ClaimGrind-Installation", "Content-Encoding", "Content-Disposition", "ClaimGrind-Export-Complete")
for name in csv_only:
    assert export_contract[name]["x-claimgrind-csv-required"] is True
    assert export_contract[name]["x-claimgrind-csv-success-only"] is True
    assert not export_contract[name].get("required", False)
installation_schema = export_contract["ClaimGrind-Installation"]["schema"]
if "$ref" in installation_schema:
    installation_schema = schema_components["schemas"][installation_schema["$ref"].rsplit("/", 1)[1]]
assert installation_schema["format"] == "uuid"
assert export_contract["ClaimGrind-Export-Next"]["x-claimgrind-csv-required-when-continuing"] is True
export = {"query":"case.list","selection":{"text":"PROBE-"}}
final_status, final_media, final_headers, final_bytes = http("export", export)
assert (final_status, final_media) == (200, "text/csv")
assert final_headers.get_all("ClaimGrind-Installation") == [installation]
assert final_headers["Content-Encoding"] == "identity"
assert final_headers["Content-Disposition"]
assert final_headers["ClaimGrind-Export-Complete"] == "true"
assert final_headers["ClaimGrind-Export-Next"] is None
assert int(final_headers["Content-Length"]) == len(final_bytes)

status, media, headers, first = http("export", export, headers=(("ClaimGrind-Export-Page-Size", "1"),))
assert (status, media) == (200, "text/csv") and int(headers["Content-Length"]) == len(first)
assert len(list(csv.DictReader(io.StringIO(first.decode())))) == 1
assert headers.get_all("ClaimGrind-Installation") == [installation]
assert headers["ClaimGrind-Export-Complete"] == "false"
cursor = headers["ClaimGrind-Export-Next"]
first_json = outcome(http("case.list", {"limit":1,"text":"PROBE-","consistentSnapshot":True}))["data"]
open_case("PROBE-inserted")
second = outcome(http("case.list", {"limit":1,"text":"PROBE-","consistentSnapshot":True,"cursor":first_json["nextCursor"]}), "REJECTED")
refusal = http("export", export, headers=(("ClaimGrind-Export-Page-Size", "1"), ("ClaimGrind-Export-After", cursor)))
details = outcome(refusal, "REJECTED")["rejection"]
assert details["diagnostic"]["code"] == second["rejection"]["code"] == "TRAVERSAL_CHANGED"
assert details["advice"]["action"] == "READ_CURRENT"
assert all(refusal[2][name] is None for name in (*csv_only, "ClaimGrind-Export-Next"))
note("API-1 typed CSV/DATA traversal change, END-1 preview, exact replay, decimal, Unicode and UTC")

for arguments, source in ((["call"], good), (["case", "list", "--all", "--format", "json"], b""),
                          (["case", "list", "--all", "--format", "csv"], b"")):
    reader, writer = os.pipe()
    os.close(reader)
    try:
        closed = cli(arguments, source, stdout=writer)
    finally:
        os.close(writer)
    assert closed.returncode == 3, (arguments, closed.returncode, closed.stderr[:100])
note("CLI-3 broken stdout on structured read, paged JSON and CSV")

attachment = str(uuid.uuid7())
file = b"synthetic file without a renderable preview\n"
boundary = "claimgrind-synthetic-probe"
manifest = {"operationId": attachment, "task":"attachment.add", "binding":{"kind":"ATTACHMENT","target":target},
            "inputs":{"input:attachmentName":"probe.txt","input:attachmentLength":str(len(file)),
                      "input:attachmentDigest":sha256(file).hexdigest()}}
parts = [
    ("manifest", "manifest.json", "application/json", encode(manifest)),
    ("file", "payload.bin", "application/octet-stream", file),
]
multipart = b"".join(f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"; filename="{filename}"\r\nContent-Type: {media}\r\n\r\n'.encode()
                     + data + b"\r\n" for name, filename, media, data in parts) + f"--{boundary}--\r\n".encode()
media = ("Content-Type", f"multipart/form-data; boundary={boundary}")
host(http("attachment.upload", raw=multipart, headers=(media, ("ClaimGrind-Representation","data"))), 400, "INPUT_INVALID")
for representation in ("DATA", "HUMAN"):
    refused = http("attachment.upload", raw=multipart, headers=(media, ("ClaimGrind-Representation", representation)))
    assert refused[3]["representation"] == representation
    rejected = outcome(refused, "REJECTED")["rejection"]
    if representation == "DATA":
        assert rejected["code"] == "HUMAN_ACCOUNT_REQUIRED"
        assert rejected["capability"] == "MANAGE_CASE_WORK"
        assert rejected["action"] == "NONE_REQUIRED"

editor = {k: v for k, v in env.items() if not k.startswith("CLAIMGRIND_")}
editor.update(fixture["editor"])
editor["CLAIMGRIND_LANGUAGE"] = "en"
steward = {k: v for k, v in env.items() if not k.startswith("CLAIMGRIND_")}
steward.update(fixture["steward"])
steward["CLAIMGRIND_LANGUAGE"] = "en"
synthetic_file = Path(fixture["directory"]) / "probe.txt"
synthetic_file.write_bytes(file)
arguments = ["attachment", "add", read["caseReference"], "--file", str(synthetic_file),
             "--confirm", "yes", "--operation-id", attachment, "--format", "json"]
# Arm both application dispatch paths. A preview can run without consuming the sentinel.
def declined(args, answer=None, environment=env, path="/api/operation.execute", *, interrupt=None):
    identity = str(uuid.uuid7())
    control = Path(fixture["directory"]) / "redirect-control.json"
    evidence = Path(fixture["directory"]) / "redirect-evidence.json"
    before = evidence.read_bytes() if evidence.exists() else None
    control.write_bytes(encode({"id": str(uuid.uuid4()), "path": path, "status": -1}))
    arguments = args + ["--operation-id", identity, "--format=json", "--language", "en"]
    result = (cli(arguments, environment=environment) if answer is None and interrupt is None
              else terminal_cli(arguments, answer, environment, interrupt=interrupt))
    reply = success_frame(result, 130)
    assert (reply["endpoint"], reply["operationId"], reply["delivery"]) == (
        "operation.execute", identity, "NOT_SENT")
    assert reply["result"] == {"preparationFailure": {
        "step": "CONFIRMATION", "cause": {"kind": "LOCAL_FAILURE", "localFailure": {"code": "CANCELLED"}}}}
    assert b"Not recorded." in result.stderr
    if answer is not None or interrupt is not None:
        assert b"Type " in result.stderr or b"Continue" in result.stderr or b"Record" in result.stderr, result.stderr[:120]
    assert (evidence.read_bytes() if evidence.exists() else None) == before, "declined action reached write transport"
    outcome(http("operation.get", {"operationId": identity}), "PENDING")
    control.write_bytes(encode({"id": str(uuid.uuid4()), "path": "/unused", "status": -1}))


def invalid_consent(args, first_path, expected_line, environment=env):
    identity = str(uuid.uuid7())
    control = Path(fixture["directory"]) / "redirect-control.json"
    evidence = Path(fixture["directory"]) / "redirect-evidence.json"
    before = evidence.read_bytes() if evidence.exists() else None
    control.write_bytes(encode({"id": str(uuid.uuid4()), "path": first_path, "status": -1}))
    try:
        result = cli(args + ["--operation-id", identity, "--format=json", "--language", "en"],
                     environment=environment)
        assert result.returncode == 64 and result.stdout == b"", result.returncode
        lines = result.stderr.splitlines()
        assert len(lines) == 2 and expected_line in lines[0], lines
        assert b"Run claimgrind help " in lines[1], lines[1]
        assert (evidence.read_bytes() if evidence.exists() else None) == before, (
            "invalid consent reached its first application request"
        )
    finally:
        control.write_bytes(encode({"id": str(uuid.uuid4()), "path": "/unused", "status": -1}))
    outcome(http("operation.get", {"operationId": identity}), "PENDING")


reference_confirmation = ["case", "erase", read["caseReference"], "--expected-revision", "8",
                          "--erasure-review-token", "synthetic-review-token"]
erase = ["case", "erase", read["caseReference"]]
preview_args = erase + ["--preview", "--format", "json"]
assert success_frame(cli(preview_args, environment=steward), 0)["result"]["outcome"]["kind"] == "REVIEWED"
stale_preview = success_frame(cli(preview_args + ["--expected-revision", "99"], environment=steward), 2)
assert stale_preview["result"]["outcome"]["rejection"]["code"] == "REVISION_CONFLICT"
acquired = success_frame(cli(["case", "get", read["caseReference"], "--format", "json"], environment=steward), 0)
token_path = Path(fixture["directory"]) / "review-token.txt"
try:
    with os.fdopen(os.open(token_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "w", encoding="utf-8") as token_file:
        token_file.write(acquired["result"]["outcome"]["data"]["erasureReviewToken"] + "\n")
    stale = success_frame(cli(erase + ["--expected-revision", "99", "--erasure-review-token-file", str(token_path),
                                      "--confirm", read["caseReference"], "--format", "json"], environment=steward), 2)
    assert stale["result"]["outcome"]["rejection"]["code"] == "REVISION_CONFLICT"
finally:
    token_path.unlink(missing_ok=True)
note("CLI erasure preview acquires a token, and both preview and token-file automation preserve explicit revisions")
declined(reference_confirmation, b"wrong\n")
declined(reference_confirmation, b"\x04")
for interrupt in (signal.SIGINT, signal.SIGTERM):
    declined(reference_confirmation, interrupt=interrupt)
invalid_consent(reference_confirmation, "/api/context",
                f'Use --confirm {read["caseReference"]}.'.encode())
invalid_consent(reference_confirmation + ["--confirm", "wrong"], "/api/context",
                b"Invalid value wrong for --confirm")
invalid_consent(["case","erase","--case-id",target["caseId"],"--expected-revision","8",
                 "--erasure-review-token","synthetic-review-token"],
                "/api/operation.preview", b"Use --confirm CASE-REFERENCE.")
invalid_consent(["attachment","add",read["caseReference"],"--file",str(synthetic_file)],
                "/api/operation.preview", b"Use --confirm yes.", editor)
declined(["people","admit","--principal-kind","human","--issuer","https://identity.example/",
          "--subject","synthetic-new-principal","--name","Synthetic candidate","--grant",
          '{"role":"case-handler","scope":"installation"}'], b"wrong\n")
declined(["attachment","add",read["caseReference"],"--file",str(synthetic_file)],
         b"no\n", editor, path="/api/attachment.upload")
note("CLI named JSON declines and SIGINT/SIGTERM at the PTY prompt send no mutation")
note("CLI noninteractive consent usage rejects before an application request")

confirmed_id = str(uuid.uuid7())
confirmed_text = "Synthetic note recorded before its closed output"
reader, writer = os.pipe()
os.close(reader)
try:
    closed = cli(["note", "add", read["caseReference"], "--text", confirmed_text,
                  "--operation-id", confirmed_id, "--format", "json", "--language", "en"],
                 environment=editor, stdout=writer)
finally:
    os.close(writer)
assert closed.returncode == 3, (closed.returncode, closed.stderr[:180])
assert f"Change recorded ({confirmed_id}).".encode() in closed.stderr, closed.stderr[:180]
assert b"UNCERTAIN" not in closed.stderr
outcome(http("operation.get", {"operationId": confirmed_id}), "ACCEPTED")
notes = outcome(http("case.notes", {"target": target, "limit": 20}))["data"]
assert confirmed_text.encode() in encode(notes)
note("CLI-3 closed stdout after an accepted write reports the recorded identity")

def shell_decline(interrupt):
    operation = str(uuid.uuid7())
    control = Path(fixture["directory"]) / "redirect-control.json"
    evidence = Path(fixture["directory"]) / "redirect-evidence.json"
    before = evidence.read_bytes() if evidence.exists() else None
    control.write_bytes(encode({"id": str(uuid.uuid4()), "path": "/api/operation.execute", "status": -1}))
    command = ("case erase " + read["caseReference"]
               + " --expected-revision 8 --erasure-review-token synthetic-review-token"
               + " --format=json --language en --operation-id " + operation + "\n")
    input_master, input_slave = pty.openpty()
    output_master, output_slave = pty.openpty()
    guidance, frames = bytearray(), bytearray()
    streams = {input_master: guidance, output_master: frames}

    def collect(timeout):
        ready, _, _ = select.select(list(streams), [], [], timeout)
        for descriptor in ready:
            try:
                chunk = os.read(descriptor, 4096)
            except OSError as error:
                if error.errno != errno.EIO:
                    raise
                chunk = b""
            if chunk:
                streams[descriptor].extend(chunk)
                assert len(streams[descriptor]) < 65536, "shell output exceeded the probe budget"
            else:
                del streams[descriptor]

    def wait_for(marker, start=0):
        deadline = time.monotonic() + 20
        while marker not in guidance[start:]:
            assert time.monotonic() < deadline and streams, f"missing shell marker {marker!r}"
            collect(0.05)
        return guidance.index(marker, start) + len(marker)

    try:
        with subprocess.Popen(
            terminal_command("shell"),
            cwd=fixture["directory"], env={**editor, "TERM": "xterm-256color"},
            stdin=input_slave, stdout=output_slave, stderr=input_slave,
            # Deliver signals directly. Two terminal streams need no controlling terminal.
            start_new_session=True,
        ) as child:
            os.close(input_slave)
            os.close(output_slave)
            input_slave = output_slave = None
            try:
                start = wait_for(b"claimgrind> ")
                os.write(input_master, command.encode())
                start = wait_for(b" to confirm: ", start)
                if interrupt is not None:
                    child.send_signal(interrupt)
                else:
                    os.write(input_master, b"wrong\n")

                start = wait_for(b"Exit code: 130", start)
                if interrupt != signal.SIGTERM:
                    start = wait_for(b"claimgrind> ", start)
                    os.write(input_master, b"help exit-codes\n")
                    start = wait_for(b"Exit code: 0", start)
                    wait_for(b"claimgrind> ", start)
                    os.write(input_master, b"exit\n")
                assert child.wait(timeout=8) == (130 if interrupt == signal.SIGTERM else 0)
                deadline = time.monotonic() + 2
                while streams:
                    assert time.monotonic() < deadline, "shell retained a terminal after exit"
                    collect(0.05)
            finally:
                if child.poll() is None:
                    child.kill()
                    child.wait(timeout=5)
    finally:
        for descriptor in (input_master, input_slave, output_master, output_slave):
            if descriptor is not None:
                os.close(descriptor)

    replies = [decode(line[line.index(b"{"):]) for line in frames.splitlines() if b'"delivery":' in line]
    assert len(replies) == 1, (interrupt, len(replies))
    assert (replies[0]["endpoint"], replies[0]["operationId"], replies[0]["delivery"]) == (
        "operation.execute", operation, "NOT_SENT")
    assert replies[0]["result"] == {"preparationFailure": {
        "step": "CONFIRMATION", "cause": {"kind": "LOCAL_FAILURE", "localFailure": {"code": "CANCELLED"}}}}
    assert b'"localFailure"' not in guidance
    assert (evidence.read_bytes() if evidence.exists() else None) == before, "shell cancellation reached write transport"
    outcome(http("operation.get", {"operationId": operation}), "PENDING")
    control.write_bytes(encode({"id": str(uuid.uuid4()), "path": "/unused", "status": -1}))


for interrupt in (None, signal.SIGINT, signal.SIGTERM):
    shell_decline(interrupt)
note("CLI split-PTY shell cancellation emits one correlated frame; Ctrl-C resumes and SIGTERM exits")

for verdict in ("ACCEPTED", "ALREADY_ACCEPTED"):
    uploaded = success_frame(cli(arguments, environment=editor), 0)
    assert uploaded["operationId"] == attachment and uploaded["delivery"] == "DELIVERED"
    assert uploaded["result"]["outcome"]["kind"] == verdict
selection = {"target":target,"attachmentId":attachment}
preview = outcome(http("attachment.preview", selection), "REJECTED")["rejection"]
assert preview["diagnostic"]["code"] == "ATTACHMENT_PREVIEW_UNAVAILABLE"
assert preview["advice"]["action"] == "NONE_REQUIRED"
for endpoint in ("attachment.download", "attachment.preview"):
    denied = outcome(http(endpoint, {**selection, "attachmentId":str(uuid.uuid7())}), "REJECTED")["rejection"]
    assert denied["diagnostic"] == {"code":"RESOURCE_UNAVAILABLE","action":"ASK_FOR_ACCESS"}
status, media, header, content = http("attachment.download", selection)
assert (status, media, content) == (200, "application/octet-stream", file)
assert int(header["Content-Length"]) == len(file) and header["ClaimGrind-Attachment"] == attachment
assert header["ClaimGrind-Case"] == target["caseId"] and header["ClaimGrind-Installation"] == installation
assert header["Content-Encoding"] == "identity" and header["Content-Digest"].startswith("sha-256=:")
note("API-2/API-5/END-1 attachment negotiation, exact replay, scoped refusals and complete bytes")
loss_id = str(uuid.uuid7())
record = {"operationId": loss_id, "task": "case.open",
          "binding":{"kind":"CASE","expectedRevision":0},
          "inputs":{"field:policyNumber":"PROBE-lost-confirmation","field:receivedDate":"2026-08-03"}}
frozen = encode({"endpoint":"operation.execute","input":record})
control = Path(fixture["directory"]) / "redirect-control.json"
control.write_bytes(encode({"id": str(uuid.uuid4()), "path": "/api/operation.execute", "status": -1}))
loss = cli(["batch"], frozen + b"\n" + good + b"\n")
unconfirmed = success_frame(loss, 4)
assert unconfirmed["delivery"] == "UNCERTAIN" and unconfirmed["operationId"] == loss_id
assert b"claimgrind operation get" in loss.stderr
exact_retry = decode(loss.stderr.splitlines()[-1])
assert exact_retry["input"] == record
assert outcome(http("operation.get", {"operationId":loss_id}), "ACCEPTED")["data"]
note("CLI-2 lost acknowledgement stops a batch and preserves exact settlement information")
# Answer a real attachment prompt and interrupt only after the backend accepts the upload.
# The relay withholds its reply so the CLI still needs the recovery journal.
late_id = str(uuid.uuid7())
late_file = Path(fixture["directory"]) / "late-signal.txt"
late_file.write_bytes(b"synthetic attachment accepted before acknowledgement")
evidence = Path(fixture["directory"]) / "redirect-evidence.json"
control.write_bytes(encode({"id": str(uuid.uuid4()), "path": "/api/attachment.upload", "status": -3}))


def accepted_before_signal(child):
    deadline = time.monotonic() + 40
    while time.monotonic() < deadline:
        if child.poll() is not None:
            raise AssertionError("the CLI exited before the held upload could be interrupted")
        try:
            observed = json.loads(evidence.read_bytes()).get("reply") or {}
        except (FileNotFoundError, json.JSONDecodeError):
            observed = {}
        if observed.get("operationId") == late_id:
            assert observed["outcome"]["kind"] == "ACCEPTED", observed["outcome"]["kind"]
            return b""
        time.sleep(0.05)
    raise AssertionError("the relay did not observe the accepted upload")


late = terminal_cli(
    ["attachment", "add", read["caseReference"], "--file", str(late_file),
     "--operation-id", late_id, "--format", "json", "--language", "en"],
    b"yes\n", editor, interrupt=signal.SIGTERM, before_signal=accepted_before_signal,
)
assert late.returncode == 4 and late.stdout == b"", (late.returncode, late.stdout[:100], late.stderr[-200:])
assert b"claimgrind operation get " + late_id.encode() in late.stderr
journal = success_frame(cli(["recovery", "list", "--format", "json"], environment=editor), 0)
assert journal["status"] == "NOT_CHECKED"
assert any(attempt["operationId"] == late_id for attempt in journal["recovery"])
assert outcome(http("operation.get", {"operationId": late_id}), "ACCEPTED")["data"]
note("CLI late signal after affirmative confirmation preserves recovery journal and original receipt")
print(f"SUMMARY {passed_groups} groups passed, {json_replies} JSON replies independently admitted", flush=True)
