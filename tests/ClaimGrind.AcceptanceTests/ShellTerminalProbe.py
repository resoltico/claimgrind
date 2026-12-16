"""Bounded Unix terminal checks for the published CLI; no browser or network is needed."""

import errno
import json
import os
from pathlib import Path
import pty
import select
import signal
import subprocess
import sys
import time


class Terminal:
    def __init__(self, cli, environment, redirect_output=False, arguments=()):
        self.master, slave = pty.openpty()
        self.output = bytearray()
        self.offset = 0
        self.started = time.monotonic()
        self.signals = []

        launcher = Path(__file__).with_name("PtyChild.py")
        try:
            self.child = subprocess.Popen(
                [sys.executable, "-I", str(launcher), "--controlling-terminal",
                 "dotnet", cli, "shell", *arguments],
                stdin=slave, stdout=subprocess.PIPE if redirect_output else slave, stderr=slave,
                env=environment, start_new_session=True, close_fds=True,
            )
        except BaseException:
            os.close(self.master)
            self.master = None
            raise
        finally:
            os.close(slave)

    def read(self, timeout):
        readers = [self.master]
        if self.child.stdout is not None:
            readers.append(self.child.stdout.fileno())
        for descriptor in select.select(readers, [], [], timeout)[0]:
            try:
                chunk = os.read(descriptor, 4096)
            except OSError as error:
                if error.errno != errno.EIO:
                    raise
                chunk = b""
            self.output.extend(chunk)
        if len(self.output) > 1048576:
            raise RuntimeError("Terminal output exceeded its bound")

    def expect(self, literal):
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            found = self.output.find(literal, self.offset)
            if found >= 0:
                self.offset = found + len(literal)
                return
            if self.child.poll() is not None:
                raise RuntimeError("Shell exited before the expected terminal state")
            self.read(0.05)
        print(json.dumps({
            "terminalStateTimeout": True,
            "expected": literal.decode("utf-8", errors="replace"),
            "pid": self.child.pid,
            "childRunning": self.child.poll() is None,
            "signals": self.signals,
            "outputAfterLastMatch": self.output[self.offset:][-512:].decode("utf-8", errors="replace"),
            "outputTail": self.output[-512:].decode("utf-8", errors="replace"),
        }), file=sys.stderr)
        raise RuntimeError("Shell terminal state deadline")

    def send(self, source):
        os.write(self.master, source)

    def command(self, source, code, *, diagnostic=None, status_label="Exit code"):
        self.send(source + b"\n")
        if diagnostic is not None:
            self.expect(diagnostic.encode("utf-8"))
        self.expect(f"{status_label}: {code}".encode())
        self.expect(b"claimgrind> ")

    def signal(self, received):
        os.kill(self.child.pid, received)
        self.signals.append({"signal": received, "sentAtSeconds": time.monotonic() - self.started})

    def _wait_exit(self, timeout):
        deadline = time.monotonic() + timeout
        while self.child.poll() is None:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise subprocess.TimeoutExpired(self.child.args, timeout)
            # Keep terminal/redirected output drained while waiting for real process completion.
            self.read(min(0.05, remaining))
        return self.child.returncode

    def finish(self, expected):
        try:
            code = self._wait_exit(8)
            if code != expected:
                raise RuntimeError("Unexpected shell process exit")
        except subprocess.TimeoutExpired:
            try:
                group = os.getpgid(self.child.pid)
            except OSError:
                group = None
            print(json.dumps({"terminalExitTimeout": True, "signals": self.signals,
                              "childRunning": self.child.poll() is None, "group": group,
                              "outputTail": self.output[-512:].decode("utf-8", errors="replace")}), file=sys.stderr)
            raise
        finally:
            self.close()

    def close(self):
        if self.child.poll() is None:
            try:
                os.killpg(self.child.pid, signal.SIGKILL)
            except PermissionError as error:
                # The probe starts no subprocess commands; kill only its known owned child if group signaling is refused.
                print(json.dumps({"terminalGroupCleanupRefused": error.errno}), file=sys.stderr)
                self.child.kill()
            except ProcessLookupError:
                pass
            self._wait_exit(3)
        if self.master is not None:
            os.close(self.master)
            self.master = None
        if self.child.stdout is not None:
            self.child.stdout.close()


def run(cli, home):
    environment = {
        key: value for key, value in os.environ.items()
        if not key.upper().startswith("CLAIMGRIND_")
    }
    environment.pop("XDG_CONFIG_HOME", None)
    environment.update({
        "HOME": home, "TERM": "xterm-256color", "DOTNET_NOLOGO": "1",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "PYTHONDONTWRITEBYTECODE": "1",
        "CLAIMGRIND_SERVICE_URL": "https://claims.example.test/",
        "CLAIMGRIND_OIDC_ISSUER": "https://identity.example.test/realm",
        "CLAIMGRIND_OIDC_CLIENT_ID": "synthetic-cli",
        "CLAIMGRIND_CLI_AUTH_MODE": "interactive",
    })
    if list(Path(home).iterdir()):
        raise RuntimeError("HOME must start empty")

    # Exercise the same inherited ignore as a background test runner, plus a
    # blocked mask. The two SIGINT assertions below require both to be reset.
    previous_handler = signal.signal(signal.SIGINT, signal.SIG_IGN)
    previous_mask = signal.pthread_sigmask(signal.SIG_BLOCK, {signal.SIGINT})
    try:
        terminal = Terminal(cli, environment)
    finally:
        signal.pthread_sigmask(signal.SIG_SETMASK, previous_mask)
        signal.signal(signal.SIGINT, previous_handler)

    try:
        terminal.expect(b"claimgrind> ")
        terminal.command(b"help 'overview'", 0)
        terminal.command(b"help\toverview", 0)
        terminal.command(b"\x1b[A", 0)
        terminal.command(b"help 'unterminated", 64)
        terminal.command(b"help 'overview; touch marker'", 64)
        terminal.command("help 'synthetic\u202Etopic'".encode("utf-8"), 64)
        if "\u202E".encode("utf-8") in terminal.output or b"\\u{202E}" not in terminal.output:
            raise RuntimeError("Human terminal echo did not visibly escape directional data")
        terminal.send(b"help unfinished")
        terminal.expect(b"help unfinished")
        terminal.signal(signal.SIGINT)
        terminal.expect(b"claimgrind> ")
        terminal.signal(signal.SIGINT)
        terminal.finish(130)
    finally:
        terminal.close()

    for ending, expected in [(b"exit\n", 0), (b"\x04", 0), (None, 130)]:
        terminal = Terminal(cli, environment)
        try:
            terminal.expect(b"claimgrind> ")
            if ending is None:
                terminal.signal(signal.SIGTERM)
            else:
                terminal.send(ending)
            terminal.finish(expected)
        except subprocess.TimeoutExpired as error:
            raise RuntimeError(f"Shell did not exit for ending {ending!r}") from error
        finally:
            terminal.close()

    terminal = Terminal(cli, environment, redirect_output=True)
    try:
        terminal.expect(b"claimgrind> ")
        terminal.command(b"case close REF", 64)
        terminal.send(b"exit\n")
        terminal.finish(0)
    finally:
        terminal.close()

    for setting in ("CLAIMGRIND_LANGUAGE", "CLAIMGRIND_DISPLAY_LOCALE"):
        terminal = Terminal(cli, environment | {setting: "bad"})
        try:
            terminal.expect(setting.encode("ascii"))
            terminal.expect(("unset " + setting).encode("ascii"))
            terminal.finish(78)
            if b"claimgrind> " in terminal.output or b"localFailure" in terminal.output:
                raise RuntimeError("Invalid shell preferences must refuse admission as text")
        finally:
            terminal.close()

    overridden = environment | {"CLAIMGRIND_LANGUAGE": "bad", "CLAIMGRIND_DISPLAY_LOCALE": "bad"}
    terminal = Terminal(cli, overridden, arguments=("--language", "en", "--display-locale", "en-US"))
    try:
        terminal.expect(b"claimgrind> ")
        terminal.command(b"case list --dry-run", 0)
        terminal.send(b"exit\n")
        terminal.finish(0)
    finally:
        terminal.close()

    german = Terminal(cli, environment | {"CLAIMGRIND_LANGUAGE": "en"}, arguments=("--language", "de"))
    try:
        german.expect(b"claimgrind> ")
        german.command(b"nonsense", 64, diagnostic="Unbekannter Befehl", status_label="Exitcode")
        german.command(b"help nonsense", 64, diagnostic="Unbekanntes Hilfethema nonsense.", status_label="Exitcode")
        german.command(b"configure --show", 64, diagnostic="--show ist mit shell nicht anwendbar.", status_label="Exitcode")
        german.command(b"help 'unfinished", 64, diagnostic="Nicht geschlossenes Anführungszeichen", status_label="Exitcode")
        german.command(b"help nonsense --language en", 64, diagnostic="Unknown help topic nonsense.")
        german.send(b"exit\n")
        german.finish(0)
    finally:
        german.close()

    environment["CLAIMGRIND_CLI_AUTH_MODE"] = "automation"
    environment["CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"] = str(Path(home) / "not-created")
    terminal = Terminal(cli, environment)
    try:
        terminal.expect(b"shell requires an interactive terminal and interactive sign-in. Use batch for piped requests.")
        terminal.finish(64)
        if b"localFailure" in terminal.output:
            raise RuntimeError("Automation shell misuse emitted a JSON failure frame")
    finally:
        terminal.close()

    if list(Path(home).iterdir()):
        raise RuntimeError("Shell wrote files under HOME")
    print(json.dumps({"history": True, "literalMetacharacters": True, "quoting": True,
                      "inheritedInterrupt": True, "startupLanguage": True, "exit": True, "eof": True, "sigterm": True,
                      "terminalDataEscaped": True, "automationRefused": True, "redirectedReviewRefused": True, "homeUnchanged": True}))


if __name__ == "__main__":
    run(sys.argv[1], sys.argv[2])
