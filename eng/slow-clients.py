"""Holds many slow requests against the front from one host, as an attacker would.

Usage: python3 -I slow-clients.py HOST PORT CA_FILE AUTHORITY CONNECTIONS SECONDS

HOST and PORT are where the front listens; AUTHORITY is its public origin's host and port, which
the front requires as the TLS server name and Host header.

Each connection sends a POST that announces a 65000-byte JSON body and then sends 300 bytes a
second. A connection the front closes or refuses is opened again until SECONDS pass. Prints one
JSON line: how many requests the front refused as busy (429), how many it closed while their body
was still arriving (with 408 or no answer), how many got any other answer, and the most requests
held open at once.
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
context = ssl.create_default_context(cafile=ca)
stop = time.monotonic() + seconds
lock = threading.Lock()
counts = {"refused": 0, "closed": 0, "other": 0, "held": 0, "mostHeld": 0}


def count(name, change=1):
    with lock:
        counts[name] += change
        counts["mostHeld"] = max(counts["mostHeld"], counts["held"])


def request():
    raw = socket.create_connection((host, port), timeout=30)
    stream = context.wrap_socket(raw, server_hostname=server_name)
    stream.settimeout(1)
    stream.sendall(
        b"POST /api/operation.execute HTTP/1.1\r\nHost: %s\r\n"
        b"Content-Type: application/json\r\nContent-Length: 65000\r\n"
        b"Origin: https://%s\r\nSec-Fetch-Site: same-origin\r\n\r\n{"
        % (authority.encode("ascii"), authority.encode("ascii"))
    )
    return stream


def attacker():
    while time.monotonic() < stop:
        try:
            stream = request()
        except OSError:
            time.sleep(0.2)
            continue
        count("held")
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
            count("held", -1)
            stream.close()


threads = [threading.Thread(target=attacker, daemon=True) for _ in range(connections)]
for thread in threads:
    thread.start()
for thread in threads:
    thread.join(seconds + 35)
print(json.dumps(counts, sort_keys=True), flush=True)
