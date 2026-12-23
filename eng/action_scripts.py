"""Writes the bash scripts of composite actions to files, so shellcheck reads them as actionlint
reads workflow steps: actionlint does not open action.yml, and a quoting defect in a step's script
would otherwise reach CI unchecked.

The reader accepts only the forms the project's actions use: `shell: bash` on every step with
`run:`, and `run:` as a `|` block or a plain one-line value. Every line at a step's own level must
be a plain `key:` or a comment. Anything else is refused, so a step is never left out of the check
or checked in part. Expressions become underscores of the same length, as in actionlint.

Usage: python3 eng/action_scripts.py OUTPUT_DIRECTORY ACTION_FILE...
"""

from pathlib import Path
import re
import sys

EXPRESSION = re.compile(r"\$\{\{.*?\}\}")
KEY = re.compile(r"^ *(?P<key>[A-Za-z_-]+):(?: (?P<value>.*))?$")


class UnsupportedStep(ValueError):
    pass


def _indent(line):
    return len(line) - len(line.lstrip(" "))


def run_scripts(text, source="action.yml"):
    """Returns each step's script, in order, as (line number, script)."""
    lines = text.splitlines()
    heads = [number for number, line in enumerate(lines, 1) if line.strip() == "steps:"]
    if len(heads) != 1:
        raise UnsupportedStep(f"{source}: expected one steps list")
    following = [
        n
        for n in range(heads[0] + 1, len(lines) + 1)
        if lines[n - 1].strip() and not lines[n - 1].lstrip(" ").startswith("#")
    ]
    if not following or not lines[following[0] - 1].lstrip(" ").startswith("- "):
        raise UnsupportedStep(f"{source}: steps must be a list")
    item = _indent(lines[following[0] - 1])
    starts, last = [], len(lines)
    for number in following:
        line = lines[number - 1]
        if _indent(line) < item:
            last = number - 1
            break
        if _indent(line) == item:
            if not line.lstrip(" ").startswith("- "):
                raise UnsupportedStep(f"{source}:{number}: steps must be a list")
            starts.append(number)
    steps = [
        (first, item, (starts[i + 1] - 1 if i + 1 < len(starts) else last))
        for i, first in enumerate(starts)
    ]
    scripts = []
    for first, item, end in steps:
        field = item + 2
        shell = None
        script = None
        run_line = None
        previous = None
        number = first
        while number <= end:
            line = lines[number - 1]
            if number == first:
                line = " " * field + line[field:]
            if number != first and (not line.strip() or line.lstrip(" ").startswith("#")):
                number += 1
                continue
            if number != first and _indent(line) > field:
                if run_line == previous:
                    raise UnsupportedStep(f"{source}:{number}: run must not continue on a second line")
                number += 1
                continue
            match = KEY.match(line)
            if not match or _indent(line) != field:
                raise UnsupportedStep(f"{source}:{number}: a step may hold only plain keys")
            previous = number
            key, value = match["key"], (match["value"] or "")
            if key == "shell":
                shell = value.strip()
            elif key == "run":
                run_line = number
                if value in ("|", "|-"):
                    body = []
                    number += 1
                    while number <= end and (
                        not lines[number - 1].strip() or _indent(lines[number - 1]) > field
                    ):
                        body.append(lines[number - 1])
                        number += 1
                    while body and not body[-1].strip():
                        body.pop()
                    content = [line for line in body if line.strip()]
                    if not content:
                        raise UnsupportedStep(f"{source}:{run_line}: an empty run block")
                    margin = min(_indent(line) for line in content)
                    script = "\n".join(line[margin:] for line in body) + "\n"
                    continue
                if not value or value[0] in "|>'\"&*!{[" or value.endswith(":"):
                    raise UnsupportedStep(
                        f"{source}:{run_line}: run must be a | block or a plain one-line value"
                    )
                script = value + "\n"
            number += 1
        if run_line is None:
            continue
        if shell != "bash":
            raise UnsupportedStep(f"{source}:{run_line}: a step with run must set shell: bash")
        scripts.append((run_line, EXPRESSION.sub(lambda found: "_" * len(found[0]), script)))
    return scripts


def write_scripts(output, actions):
    """Writes one script per step and returns their paths."""
    written = []
    for action in actions:
        path = Path(action)
        name = path.parent.name or path.stem
        found = run_scripts(path.read_text(encoding="utf-8"), str(path))
        if not found:
            raise UnsupportedStep(f"{path}: no step with run")
        for line, script in found:
            target = Path(output) / f"{name}-line-{line}.sh"
            # GitHub runs a bash step as `bash --noprofile --norc -eo pipefail FILE`.
            target.write_text(f"#!/usr/bin/env bash\n# {path}:{line}\n{script}", encoding="utf-8")
            written.append(target)
    return written


def main(arguments):
    if len(arguments) < 2:
        print(__doc__.strip().splitlines()[-1], file=sys.stderr)
        return 2
    try:
        write_scripts(arguments[0], arguments[1:])
    except UnsupportedStep as refused:
        print(f"action scripts: {refused}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
