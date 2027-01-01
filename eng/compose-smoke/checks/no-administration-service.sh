#!/usr/bin/env bash
# `up` without a profile serves and never runs administration.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

containers="$("${evaluation[@]}" ps --all --quiet administration)"
[[ -z "${containers}" ]] || fail 'Compose up started the administration service.'
passed 'Compose up started no administration service.'
