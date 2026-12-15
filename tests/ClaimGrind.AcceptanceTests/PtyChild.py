"""Start a PTY test child with the signal policy required by the probe."""

import fcntl
import os
import signal
import sys
import termios


def main(arguments):
    if arguments[0] == "--controlling-terminal":
        fcntl.ioctl(sys.stdin.fileno(), termios.TIOCSCTTY, 0)
        arguments = arguments[1:]

    # A non-job-control shell can leave SIGINT ignored in a background job.
    # Establish delivery for the probe's signals without changing its parent.
    interrupts = {signal.SIGINT, signal.SIGTERM}
    for interrupt in interrupts:
        signal.signal(interrupt, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, interrupts)
    # This interpreter re-applies Python's ignores after Popen restores them.
    for name in ("SIGPIPE", "SIGXFZ", "SIGXFSZ"):
        signum = getattr(signal, name, None)
        if signum is not None:
            signal.signal(signum, signal.SIG_DFL)
    os.execvp(arguments[0], arguments)


if __name__ == "__main__":
    main(sys.argv[1:])
