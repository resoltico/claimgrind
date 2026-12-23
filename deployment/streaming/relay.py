"""Disposable SMTP fixture. It counts protocol stages and discards all addresses and data."""

import socketserver
import ssl
import time
from pathlib import Path

CONTROL = Path("/relay/fault")


def cut(stage):
    print(stage, flush=True)
    deadline = time.monotonic() + 70
    while CONTROL.is_file() and time.monotonic() < deadline:
        fault = CONTROL.read_text(encoding="ascii").strip()
        if fault == f"close-{stage}":
            return False
        if fault != f"hold-{stage}":
            break
        time.sleep(0.1)
    return True


class Relay(socketserver.StreamRequestHandler):
    def reply(self, text):
        self.wfile.write(text)
        self.wfile.flush()

    def handle(self):
        self.connection.settimeout(75)
        if not cut("greeting"):
            return
        self.reply(b"220 synthetic relay\r\n")
        while line := self.rfile.readline(2049):
            if len(line) > 2048:
                return
            verb = line.split(maxsplit=1)[0].upper() if line.strip() else b""
            if verb in (b"EHLO", b"HELO"):
                self.reply(b"250 synthetic relay\r\n")
            elif verb in (b"MAIL", b"RCPT", b"RSET", b"NOOP"):
                self.reply(b"250 ok\r\n")
            elif verb == b"DATA":
                self.reply(b"354 end with dot\r\n")
                for _ in range(512):
                    body = self.rfile.readline(2049)
                    if body == b".\r\n":
                        break
                    if not body or len(body) > 2048:
                        return
                else:
                    return
                if not cut("acknowledgement"):
                    return
                self.reply(b"250 accepted\r\n")
            elif verb == b"QUIT":
                self.reply(b"221 closing\r\n")
                return
            else:
                self.reply(b"500 unsupported\r\n")


class Server(socketserver.TCPServer):
    allow_reuse_address = True

    def get_request(self):
        connection, address = super().get_request()
        try:
            connection.settimeout(75)
            context = tls
            context.minimum_version = ssl.TLSVersion.TLSv1_2
            return context.wrap_socket(connection, server_side=True), address
        except OSError:
            connection.close()
            raise

    def handle_error(self, request, client_address):
        print("connection-ended", flush=True)


tls = ssl.create_default_context(ssl.Purpose.CLIENT_AUTH)
tls.minimum_version = ssl.TLSVersion.TLSv1_2
tls.load_cert_chain("/relay/server.pem", "/relay/server.key")
with Server(("0.0.0.0", 1465), Relay) as relay:
    relay.serve_forever()
