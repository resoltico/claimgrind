"""Require completion of every selected native test in the runner's TRX report."""

import argparse
import sys
from pathlib import Path
from xml.etree import ElementTree


def require_completed(report, required=()):
    root = ElementTree.parse(report).getroot()
    counters = root.findall("{*}ResultSummary/{*}Counters")
    if len(counters) != 1:
        raise ValueError("Expected one TRX result summary.")
    total, executed, passed = (int(counters[0].attrib[key]) for key in ("total", "executed", "passed"))
    if not 0 < total == executed == passed:
        raise ValueError(f"Selected native tests were incomplete: {total} total, {executed} executed, {passed} passed.")
    outcomes = {}
    for result in root.iter("{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}UnitTestResult"):
        outcomes.setdefault(result.attrib["testName"], []).append(result.attrib["outcome"])
    for name in required:
        if outcomes.get(name) != ["Passed"]:
            raise ValueError(f"Required test did not pass exactly once: {name} ({outcomes.get(name, 'absent')}).")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", type=Path)
    parser.add_argument("--require", action="append", default=[], metavar="TEST_NAME",
                        help="A fully qualified test name that must appear once and pass.")
    parser.add_argument("--timings", action="store_true", help="Print names and durations without captured output.")
    arguments = parser.parse_args()
    try:
        if arguments.timings:
            for result in ElementTree.parse(arguments.report).iter("{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}UnitTestResult"):
                row = result.attrib
                print(f"{row.get('duration', '?')} {row['outcome']} {row['testName']}")
        else:
            require_completed(arguments.report, arguments.require)
    except (OSError, ElementTree.ParseError, KeyError, ValueError) as error:
        sys.exit(f"{arguments.report}: {error}")
