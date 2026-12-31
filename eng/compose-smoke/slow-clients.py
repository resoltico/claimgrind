"""Holds many slow requests against the front from one host, as someone with an account could.

Usage: python3 -I slow-clients.py HOST PORT CA_FILE AUTHORITY CONNECTIONS SECONDS

HOST and PORT are where the front listens; AUTHORITY is its public origin's host and port, which
the front requires as the TLS server name and Host header. Standard input holds three lines: an
access token, the contract identity and the installation. Without them the writer refuses from the
headers, and the front, which then never asks for a body, has nothing to hold.

Each connection sends a POST that announces a 65000-byte JSON body and then sends 300 bytes a
second. A connection the front closes or refuses is opened again until SECONDS pass. Prints one
JSON line: how many requests the front refused as busy (429), how many it closed while their body
was still arriving (with 408 or no answer), how many got any other answer, the most connections
open at once, and the most requests still unanswered 3 seconds after they were sent. The front
refuses a request beyond the client's share at once, and the writer one beyond the account's, so
those are the requests that both admitted.
"""

import json
import socket
import ssl
import sys
import threading
import time

host, port, ca, authority, connections, seconds = (
    sys.argv[1],
    int(sys.argv[2]),
    sys.argv[3],
    sys.argv[4],
    int(sys.argv[5]),
    int(sys.argv[6]),
)
server_name = authority.rsplit(":", 1)[0]
token, contract, installation = sys.stdin.buffer.read().split()
context = ssl.create_default_context(cafile=ca)
context.minimum_version = ssl.TLSVersion.TLSv1_2
stop = time.monotonic() + seconds
lock = threading.Lock()
counts = {"refused": 0, "closed": 0, "other": 0, "open": 0, "mostOpen": 0, "mostUnanswered": 0}
admitted_after = 3.0
waiting = {}


def count(name, change=1):
    with lock:
        counts[name] += change
        counts["mostOpen"] = max(counts["mostOpen"], counts["open"])


def unanswered():
    while time.monotonic() < stop:
        now = time.monotonic()
        with lock:
            held = sum(1 for sent in waiting.values() if now - sent >= admitted_after)
            counts["mostUnanswered"] = max(counts["mostUnanswered"], held)
        time.sleep(0.2)


def request():
    raw = socket.create_connection((host, port), timeout=30)
    stream = context.wrap_socket(raw, server_hostname=server_name)
    stream.settimeout(1)
    stream.sendall(
        b"POST /api/operation.execute HTTP/1.1\r\nHost: %s\r\n"
        b"Content-Type: application/json\r\nContent-Length: 65000\r\n"
        b"Authorization: Bearer %s\r\nClaimGrind-Contract: %s\r\n"
        b"ClaimGrind-Installation: %s\r\n\r\n{"
        % (authority.encode("ascii"), token, contract, installation)
    )
    return stream


def attacker():
    while time.monotonic() < stop:
        try:
            stream = request()
        except OSError:
            time.sleep(0.2)
            continue
        count("open")
        with lock:
            waiting[id(stream)] = time.monotonic()
        try:
            while time.monotonic() < stop:
                try:
                    answer = stream.recv(64)
                except socket.timeout:
                    stream.sendall(b"a" * 300)
                    continue
                if answer.startswith(b"HTTP/1.1 429"):
                    count("refused")
                elif answer == b"" or answer.startswith(b"HTTP/1.1 408"):
                    count("closed")
                else:
                    count("other")
                break
        except OSError:
            count("closed")
        finally:
            with lock:
                waiting.pop(id(stream), None)
            count("open", -1)
            stream.close()


threads = [threading.Thread(target=attacker, daemon=True) for _ in range(connections)]
threads.append(threading.Thread(target=unanswered, daemon=True))
for thread in threads:
    thread.start()
for thread in threads:
    thread.join(seconds + 35)
del counts["open"]
print(json.dumps(counts, sort_keys=True), flush=True)
