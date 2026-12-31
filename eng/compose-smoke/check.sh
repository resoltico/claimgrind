# shellcheck shell=bash
# What every check starts with: the stack, an empty directory for its files, and its one outcome.
# A check that ends without an outcome fails, whatever its exit status.
# shellcheck source=eng/compose-smoke/stack.sh
source "$(dirname "${BASH_SOURCE[0]}")/stack.sh"
work="${2:?Give the directory for the files of this check.}"

outcome() {
  [[ ! -e "${work}/outcome" ]] || fail 'A check has one outcome.'
  printf '%s\n' "$1" >"${work}/outcome"
  printf '%s\n' "$2"
}

# passed SENTENCE: what the check has shown. The last command of a check.
passed() {
  outcome passed "$1"
}

# not_checked REASON: this machine cannot show it. A full run on a Linux engine refuses that.
not_checked() {
  outcome not-checked "$1"
}
