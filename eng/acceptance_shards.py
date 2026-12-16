"""Plan native acceptance shards that cover runner discovery exactly once."""

from collections import Counter
import json
import os
from pathlib import Path
import re
import sys


DECLARATION = Path(__file__).with_name("native-acceptance-shards.json")
SESSION_MINUTES = 40
JOB_MINUTES = 48
BROWSER_CASE = "published browser acceptance"


def manifest():
    return json.loads(DECLARATION.read_text(encoding="utf-8"))


def plan(shards, tests):
    counts = Counter(tests)
    if counts.pop(BROWSER_CASE, 0) != 1 or any(count != 1 for count in counts.values()):
        raise ValueError("Acceptance discovery must have unique names and exactly one browser case.")
    assigned = Counter(name for names in shards.values() for name in names)
    missing = sorted(counts.keys() - assigned.keys())
    extra = sorted(assigned.keys() - counts.keys())
    overlaps = sorted(name for name, count in assigned.items() if count > 1)
    if missing or extra or overlaps:
        raise ValueError(
            f"Native acceptance tests must belong to exactly one shard. "
            f"Unassigned={missing}, undiscovered={extra}, multiply assigned={overlaps}."
        )
    if not shards or any(not names for names in shards.values()):
        raise ValueError("Every native acceptance shard must contain a discovered test.")
    # FullyQualifiedName filters use the runner's selective-filter expression syntax.
    if any(re.search(r"[&|=!~()%]", name) for name in counts):
        raise ValueError("An acceptance test name contains a reserved filter character.")


def report_headroom(stage, seconds, limit):
    fraction = seconds / limit
    print(f"{stage}: {seconds:.1f}s / {limit}s ({fraction:.1%} of session timeout)")
    if fraction > 0.75:
        prefix = "::warning::" if os.environ.get("GITHUB_ACTIONS") == "true" else "Warning: "
        print(f"{prefix}{stage} exceeded 75% of its session timeout.")


if __name__ == "__main__":
    try:
        if sys.argv[1] == "session-minutes":
            print(SESSION_MINUTES)
        elif sys.argv[1] == "timing":
            report_headroom(sys.argv[2], float(sys.argv[3]), int(sys.argv[4]))
        else:
            discovery = json.load(sys.stdin)
            if discovery["schemaVersion"] != 1:
                raise ValueError("Unknown MTP discovery schema.")
            shards = manifest()
            plan(shards, [test["displayName"] for test in discovery["tests"]])
            for shard, names in shards.items():
                if len(sys.argv) == 2 or shard == sys.argv[2]:
                    print(shard + "\t" + "|".join(f"FullyQualifiedName={name}" for name in names))
            if len(sys.argv) > 2 and sys.argv[2] not in shards:
                raise ValueError(f"Unknown native acceptance shard {sys.argv[2]}.")
    except (OSError, KeyError, ValueError) as error:
        sys.exit(str(error))
