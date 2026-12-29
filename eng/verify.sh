#!/usr/bin/env bash
# Run every stage, --fast (no Docker), or named stages in order. CI calls the same stages.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

default_stages=(lint unit disclosure frontend workflows advisories integration acceptance)
fast_stages=(lint unit disclosure frontend)
valid_stages=("${default_stages[@]}" postgres server browsers acceptance-native acceptance-browser automation-contract distribution scale)

if [[ $# -eq 1 && "$1" == --help ]]; then
  printf 'Usage: bash eng/verify.sh [--help | --fast | STAGE ...]\n\n'
  printf 'Default stages: %s\n' "${default_stages[*]}"
  printf 'Fast path without Docker: %s\n' "${fast_stages[*]}"
  printf 'Valid stages: %s\n\n' "${valid_stages[*]}"
  cat <<'EOF'
Native acceptance selector
  CLAIMGRIND_ACCEPTANCE_SHARD=<name from eng/native-acceptance-shards.json>

Browser selectors
  CLAIMGRIND_ACCEPTANCE_BROWSER_ENGINE=chromium|firefox|webkit
  CLAIMGRIND_ACCEPTANCE_BROWSER_SPEC=<Playwright file filter>
  CLAIMGRIND_ACCEPTANCE_BROWSER_SHARD=<index>/<total> (applies to the selected engine)
  See eng/ci_policy.py for the hosted browser shard allocation.

With no selectors, native acceptance runs every declared shard and browser acceptance
runs all engines. Without a shard or spec, each engine's declared shards run in turn.
Firefox and WebKit run the @engine cases.

Native platform qualification
  CLAIMGRIND_EXPECTED_RID=<RID> requires unit and distribution to run natively on that
    release target (see eng/require-platform.sh).
  CLAIMGRIND_ATTACHMENT_TEST_CROSS_DEVICE_DIRECTORY=<directory> on a filesystem other than
    the OS temporary directory; unit then requires the attachment fallback cases to pass.
  CLAIMGRIND_DISTRIBUTION_DIRECTORY=<directory> from eng/build-release-artifacts.sh;
    distribution qualifies and executes that release archive for CLAIMGRIND_EXPECTED_RID.
EOF
  exit 0
fi

if [[ $# -eq 0 ]]; then
  stages=("${default_stages[@]}")
elif [[ "$1" == --fast ]]; then
  if [[ $# -ne 1 ]]; then
    echo "--fast must be the sole argument" >&2
    exit 64
  fi
  stages=("${fast_stages[@]}")
else
  stages=("$@")
fi

# Validate all arguments before restoring inputs or running a partial gate.
for stage in "${stages[@]}"; do
  valid=false
  for candidate in "${valid_stages[@]}"; do
    if [[ "${stage}" == "${candidate}" ]]; then
      valid=true
      break
    fi
  done
  if ! ${valid}; then
    echo "unknown stage: ${stage}" >&2
    exit 64
  fi
done

# These assignments are also the inputs each native stage executes.
unit_projects=(tests/ClaimGrind.Tests/ClaimGrind.Tests.fsproj)
postgres_projects=(tests/ClaimGrind.IntegrationTests/ClaimGrind.IntegrationTests.fsproj)
server_projects=(tests/ClaimGrind.ServerTests/ClaimGrind.ServerTests.fsproj)
acceptance_projects=(tests/ClaimGrind.AcceptanceTests/ClaimGrind.AcceptanceTests.fsproj)
assigned_projects=("${unit_projects[@]}" "${postgres_projects[@]}" "${server_projects[@]}" "${acceptance_projects[@]}")

for project in "${assigned_projects[@]}"; do
  if [[ ! -f "${project}" ]]; then
    echo "Assigned test project is absent: ${project}" >&2
    exit 64
  fi
done
# Directory.Build.props defines test projects by the Tests suffix; TestSupport is a library.
for project in tests/*/*Tests.fsproj; do
  assignments=0
  for assigned in "${assigned_projects[@]}"; do
    if [[ "${project}" == "${assigned}" ]]; then assignments=$((assignments + 1)); fi
  done
  if [[ "${assignments}" -ne 1 ]]; then
    echo "Test project must be assigned to exactly one stage: ${project} (${assignments} assignments)" >&2
    exit 64
  fi
done

# Check the daemon once before any restore, build or browser download. Each fixture still
# validates its pinned images and owns its isolated resources.
for stage in "${stages[@]}"; do
  case "${stage}" in
    workflows | integration | postgres | server | acceptance | acceptance-native | acceptance-browser | automation-contract)
      if ! command -v docker >/dev/null 2>&1 || ! docker info --format '{{.ServerVersion}}' >/dev/null; then
        echo "Selected stages require a running Docker daemon; start Docker and retry." >&2
        exit 69
      fi
      break ;;
    *) : ;;
  esac
done

# MTP rejects empty discovery. Check the fresh report for partial completion.
tests() ( # <project> [configuration] [timeout] [settings] [filter]
  set -e
  umask 077
  local report_root="${PWD}/artifacts/verification"
  mkdir -p "${report_root}"
  local report_directory
  report_directory="$(mktemp -d "${report_root}/${stage}.XXXXXXXX")"
  local report="${report_directory}/results.trx"
  trap 'if [[ $? -eq 0 ]]; then
    rm -rf -- "${report_directory}"
  else
    printf "Native test evidence retained privately in %s\n" "${report_directory}" >&2
  fi' EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
  local test_command=(dotnet test --project "$1" --configuration "${2:-Release}" --no-build --no-restore
    --zero-tests-policy=strict --timeout="${3:-30m}"
    --report-trx --report-trx-filename="${report}")
  local filter="${5:-}"
  if [[ -n "${filter}" ]]; then test_command+=(--filter "${filter}"); fi
  local started=${SECONDS} result=0
  CLAIMGRIND_TEST_REPORT_DIRECTORY="${report_directory}" "${test_command[@]}" \
    -- --settings="${PWD}/${4:-eng/expecto.runsettings}" || result=$?
  case "${stage}" in
    acceptance-native | acceptance-browser)
      local timeout_minutes="${3%m}" elapsed=$((SECONDS - started))
      python3 eng/acceptance_shards.py timing "${stage} ${acceptance_scope:-all}" "${elapsed}" "$((timeout_minutes * 60))"
      if [[ -f "${report}" ]]; then
        python3 eng/native_test_report.py "${report}" --timings
      fi ;;
    *) : ;;
  esac
  if [[ "${result}" -ne 0 ]]; then return "${result}"; fi
  local -a require_arguments=()
  local name
  for name in ${required_tests[@]+"${required_tests[@]}"}; do require_arguments+=(--require "${name}"); done
  python3 eng/native_test_report.py "${report}" ${require_arguments[@]+"${require_arguments[@]}"}
)

# Cases a stage must observe passing by name, beyond the strict nonempty completed count.
required_tests=()

require_platform() {
  if [[ -n "${CLAIMGRIND_EXPECTED_RID:-}" ]]; then
    bash eng/require-platform.sh "${CLAIMGRIND_EXPECTED_RID}"
  fi
}

native_restored=false
restore_native() {
  ${native_restored} && return
  local target="${1:-ClaimGrind.slnx}"
  dotnet restore "${target}" --locked-mode
  if [[ "${target}" == ClaimGrind.slnx ]]; then native_restored=true; fi
}

node_restored=false
restore_node() {
  ${node_restored} && return
  npm --prefix web ci
  node_restored=true
}

build_native() {
  local target="$1"
  restore_native "${target}"
  dotnet build "${target}" --configuration Release --no-restore
}

frontend_catalogs_prepared=false
prepare_frontend_catalogs() {
  ${frontend_catalogs_prepared} && return
  restore_node
  if [[ "${CLAIMGRIND_BROWSER_CATALOGS_PREPARED:-0}" != 1 ]]; then
    npm --prefix web run prepare:catalogs
  fi
  frontend_catalogs_prepared=true
}

frontend_built=false
build_frontend() {
  ${frontend_built} && return
  prepare_frontend_catalogs
  npm --prefix web run build
  frontend_built=true
}

lint() {
  dotnet tool restore
  dotnet fantomas --check src tests eng
}

advisories() {
  restore_native
  local result=0
  dotnet list ClaimGrind.slnx package --vulnerable --include-transitive --no-restore --format json --output-version 1 \
    | python3 eng/validate_advisories.py || result=$?
  npm --prefix web audit --package-lock-only --audit-level=low || result=$?
  return "${result}"
}

unit() {
  local stage=unit project
  require_platform
  python3 eng/versioning.py check
  python3 - <<'PYTHON'
import sys
import unittest

sys.path.insert(0, "eng")
suites = [unittest.defaultTestLoader.loadTestsFromName(name) for name in ("test_versioning", "test_native_completion", "test_embargo_hook")]
if any(suite.countTestCases() == 0 for suite in suites):
    sys.exit("A required engineering test module is empty.")
result = unittest.TextTestRunner().run(unittest.TestSuite(suites))
sys.exit(not result.wasSuccessful() or result.testsRun == 0 or bool(result.skipped or result.expectedFailures))
PYTHON
  local required_tests=()
  if [[ -n "${CLAIMGRIND_ATTACHMENT_TEST_CROSS_DEVICE_DIRECTORY:-}" ]]; then
    required_tests=(
      "attachment client.exclusive output works where staging cannot hard-link to the destination"
      "interactive shell session.Ctrl-C reports cancellation before attachment publication and success after it"
    )
  fi
  for project in "${unit_projects[@]}"; do
    restore_native "${project}"
    dotnet build "${project}" --configuration Debug --no-restore -p:Optimize=false
    # The distribution stage alone qualifies the release archive, also when one run has both.
    (unset CLAIMGRIND_DISTRIBUTION_DIRECTORY; tests "${project}" Debug 15m)
  done
}

disclosure() {
  bash eng/check-disclosure-boundary.sh
}

distribution() {
  local stage=distribution
  if [[ -z "${CLAIMGRIND_DISTRIBUTION_DIRECTORY:-}" || -z "${CLAIMGRIND_EXPECTED_RID:-}" ]]; then
    echo "distribution requires CLAIMGRIND_DISTRIBUTION_DIRECTORY and CLAIMGRIND_EXPECTED_RID" >&2
    return 64
  fi
  # The release source is the checked-out commit; tracked modifications would not be.
  if ! git diff --quiet HEAD --; then
    echo "distribution qualification requires a checkout without tracked modifications" >&2
    return 65
  fi
  require_platform
  local project="${unit_projects[0]}"
  local required_tests=("release distribution.release archive qualifies and executes on its native platform")
  restore_native "${project}"
  dotnet build "${project}" --configuration Debug --no-restore -p:Optimize=false
  tests "${project}" Debug 15m eng/expecto.runsettings 'FullyQualifiedName~release distribution'
}

frontend() {
  node --test eng/test_identity_realm.mjs
  prepare_frontend_catalogs
  npm --prefix web run format:check
  npm --prefix web run lint
  npm --prefix web run typecheck
  npm --prefix web run test:unit
  npm --prefix web run dead-code
  npm --prefix web run licenses:check
  build_frontend
}

# The body is a subshell, so its exit trap removes the scripts however the checks end.
workflows() (
  local script action_scripts user group
  local -a scripts=()
  for script in eng/*.sh eng/hooks/* deployment/*.sh; do
    if [[ -f "${script}" ]]; then scripts+=("${script}"); fi
  done
  python3 eng/test_ci.py
  # actionlint reads workflow steps only, so composite actions' scripts are written out to be
  # linted as well; the linter must also find the control's defect.
  action_scripts="$(mktemp -d)"
  trap 'rm -rf -- "${action_scripts}"' EXIT
  mkdir "${action_scripts}/actions" "${action_scripts}/control"
  python3 eng/action_scripts.py "${action_scripts}/actions" .github/actions/*/action.yml
  python3 eng/action_scripts.py "${action_scripts}/control" eng/gate-controls/apostrophe-in-quoted-script.yml
  # The image runs as its own user, which on Linux cannot read the private directory above.
  user="$(id -u)"
  group="$(id -g)"
  docker run --rm --label claimgrind.workflow-check=actionlint --user "${user}:${group}" \
    -v "${PWD}:/repo:ro" -v "${action_scripts}:/action-scripts:ro" \
    -w /repo --entrypoint /bin/sh \
    rhysd/actionlint@sha256:b1934ee5f1c509618f2508e6eb47ee0d3520686341fec936f3b79331f9315667 \
    -ec 'if ! shellcheck /action-scripts/control/*.sh | grep -q SC1011; then
           echo "shellcheck did not find the composite-action control'"'"'s defect" >&2; exit 1
         fi
         shellcheck "$@" /action-scripts/actions/*.sh; exec actionlint -color' workflow-lint "${scripts[@]}"
)

integration() {
  postgres
  server
}

postgres() {
  # Owner process tests publish the unified server, including its browser assets.
  build_frontend
  local stage=postgres project
  for project in "${postgres_projects[@]}"; do
    build_native "${project}"
    tests "${project}" Release 30m eng/expecto.integration.runsettings 'FullyQualifiedName!~opt-in read timing probe&FullyQualifiedName!~opt-in fixture readiness loop&FullyQualifiedName!~opt-in principal write fairness'
  done
}

server() {
  local stage=server project
  for project in "${server_projects[@]}"; do
    build_native "${project}"
    # Below the CI job's bound, so that a hanging test still leaves its evidence.
    tests "${project}" Release 12m
  done
  # Seeded, so a failure repeats; see eng/README.md for longer runs.
  build_native eng/ClaimGrind.RelayFuzz/ClaimGrind.RelayFuzz.fsproj
  dotnet run --project eng/ClaimGrind.RelayFuzz --configuration Release --no-build
}

# Fetches the packages Playwright's browsers need, so that its own installation finds them in apt's
# cache. A CI runner's nearest mirror can send them at a crawl, which apt never treats as a failure,
# so one that has not finished in three minutes is dropped for the runner image's next one.
fetch_browser_packages() {
  local mirrors="$1" simulation selected status=0
  shift
  sudo timeout --kill-after=10 60 apt-get update || {
    sudo sed -i '1d' "${mirrors}"
    sudo apt-get update
  }
  # Playwright lists each missing package on an indented line of its own, and exits 1 for it as for
  # an error. Without any, there is nothing to fetch.
  simulation="$(cd web && npm exec -- playwright install-deps --dry-run "$@")" || status=$?
  selected="$(sed -nE 's/^  ([a-z0-9][a-z0-9.+-]*)$/\1/p' <<<"${simulation}")"
  if [[ -z "${selected}" ]]; then return "${status}"; fi
  local packages=()
  mapfile -t packages <<<"${selected}"
  local download=(apt-get install --yes --no-install-recommends --download-only)
  if ! sudo timeout --kill-after=10 180 "${download[@]}" "${packages[@]}"; then
    printf 'The nearest package mirror was too slow or failed; using the next one.\n' >&2
    sudo sed -i '1d' "${mirrors}"
    sudo apt-get update
    sudo "${download[@]}" "${packages[@]}"
  fi
}

install_browsers() {
  restore_node
  local platform
  platform="$(uname -s)"
  if [[ "${platform}" == Linux ]]; then
    # A CI native shard only signs the CLI in through Chromium, whose libraries the runner image
    # has. Playwright's dependencies would add nothing but fonts, from a mirror that has taken
    # eight minutes to send them.
    if [[ "${CLAIMGRIND_CI_INSTALL_NSS_TOOLS:-0}" == 1 && -n "${CLAIMGRIND_ACCEPTANCE_SHARD:-}" ]]; then
      (cd web && npm exec -- playwright install "$@")
    else
      local mirrors=/etc/apt/apt-mirrors.txt
      if [[ "${CLAIMGRIND_CI_INSTALL_NSS_TOOLS:-0}" == 1 && -e "${mirrors}" ]]; then
        fetch_browser_packages "${mirrors}" "$@"
      fi
      (cd web && npm exec -- playwright install --with-deps "$@")
    fi
    if [[ "${CLAIMGRIND_CI_INSTALL_NSS_TOOLS:-0}" == 1 ]] && ! command -v certutil >/dev/null 2>&1; then
      # The image may ship no package indexes, or stale ones.
      sudo apt-get install --yes --no-install-recommends libnss3-tools ||
        { sudo apt-get update && sudo apt-get install --yes --no-install-recommends libnss3-tools; }
    fi
  else
    (cd web && npm exec -- playwright install "$@")
  fi
}

# The history probe needs full Chromium. CLI PKCE uses its headless shell on every shard.
select_browser_engines() {
  browser_engines=(chromium firefox webkit)
  if [[ -n "${CLAIMGRIND_ACCEPTANCE_BROWSER_ENGINE+x}" ]]; then
    case "${CLAIMGRIND_ACCEPTANCE_BROWSER_ENGINE}" in
      chromium) browser_engines=(chromium) ;;
      firefox | webkit) browser_engines=(chromium "${CLAIMGRIND_ACCEPTANCE_BROWSER_ENGINE}") ;;
      *) echo "invalid browser engine" >&2; return 64 ;;
    esac
  fi
}

browsers() {
  select_browser_engines
  install_browsers "${browser_engines[@]}"
}

# A missing browser would otherwise show only after the builds, in the middle of a stage. A `browsers`
# stage installs them for the stages after it.
require_browsers() {
  local stage required=()
  for stage in "${stages[@]}"; do
    case "${stage}" in
      browsers) break ;;
      acceptance-native | automation-contract) required+=(chromium) ;;
      acceptance | acceptance-browser)
        select_browser_engines
        required+=("${browser_engines[@]}") ;;
      scale)
        if [[ "${CLAIMGRIND_SCALE_BROWSER:-0}" == 1 ]]; then required+=(firefox); fi ;;
      *) : ;;
    esac
  done
  if [[ "${#required[@]}" -eq 0 ]]; then return; fi
  restore_node
  node eng/require-browsers.mjs "${required[@]}"
}

acceptance_prepared=false
prepare_acceptance() {
  ${acceptance_prepared} && return
  build_native "${acceptance_projects[0]}"
  build_native src/ClaimGrind.Server/ClaimGrind.Server.fsproj
  build_frontend
  acceptance_prepared=true
}

acceptance-native() {
  prepare_acceptance
  local stage=acceptance-native selection discovery plan shard filter session
  local acceptance_scope shard_result result=0
  local project="${acceptance_projects[0]}"
  local assembly=artifacts/bin/ClaimGrind.AcceptanceTests/release/ClaimGrind.AcceptanceTests.dll
  selection="${CLAIMGRIND_ACCEPTANCE_SHARD:-}"
  session="$(python3 eng/acceptance_shards.py session-minutes)m"
  discovery="$(dotnet "${assembly}" --list-tests json --settings eng/expecto.acceptance.runsettings)"
  local shard_args=(plan)
  if [[ -n "${selection}" ]]; then shard_args+=("${selection}"); fi
  plan="$(python3 eng/acceptance_shards.py "${shard_args[@]}" <<<"${discovery}")"
  while IFS=$'\t' read -r shard filter; do
    acceptance_scope="${shard}"
    local required_tests=()
    local name
    while IFS= read -r name; do
      required_tests+=("${name#FullyQualifiedName=}")
    done <<<"${filter//|/$'\n'}"
    # Run every selected shard. The tests subshell keeps its own fail-fast behavior.
    set +e
    tests "${project}" Release "${session}" eng/expecto.acceptance.runsettings "${filter}"
    shard_result=$?
    set -e
    if [[ "${shard_result}" -ne 0 ]]; then result="${shard_result}"; fi
  done <<<"${plan}"
  return "${result}"
}

scale() {
  local scale_options=()
  if [[ "${CLAIMGRIND_SCALE_BROWSER:-0}" == 1 ]]; then scale_options+=(--browser); fi
  python3 eng/scale.py "${scale_options[@]+${scale_options[@]}}" \
    --config "${CLAIMGRIND_SCALE_CONFIG:?Set CLAIMGRIND_SCALE_CONFIG to a fresh evaluation installation.}" \
    --cli "${CLAIMGRIND_SCALE_CLI:?Set CLAIMGRIND_SCALE_CLI to the matching CLI apphost.}"
}

automation-contract() (
  local python="${CLAIMGRIND_AUTOMATION_BOOTSTRAP_PYTHON:-python3.14}"
  local required=3.14.11
  local version
  if ! command -v "${python}" >/dev/null ||
    ! version="$("${python}" -c 'import platform; print(platform.python_version())')" ||
    [[ "${version}" != "${required}" ]]; then
    printf 'The independent consumer requires Python %s. Set CLAIMGRIND_AUTOMATION_BOOTSTRAP_PYTHON to that interpreter.\n' "${required}" >&2
    return 69
  fi
  local scratch
  scratch="$(mktemp -d)"
  trap 'rm -rf -- "${scratch}"' EXIT
  "${python}" -m venv "${scratch}/venv"
  export CLAIMGRIND_AUTOMATION_CONSUMER_PYTHON="${scratch}/venv/bin/python"
  "${CLAIMGRIND_AUTOMATION_CONSUMER_PYTHON}" -m pip install --disable-pip-version-check --no-deps \
    -r tests/ClaimGrind.AcceptanceTests/AutomationContract/requirements.txt
  prepare_acceptance
  local stage=automation-contract
  tests "${acceptance_projects[0]}" Release 15m eng/expecto.acceptance.runsettings 'FullyQualifiedName~published independent automation contract'
)

acceptance-browser() {
  prepare_acceptance
  # Run once on the Chromium qualification shard with the SDK, Node, and browser available.
  if [[ "${CLAIMGRIND_ACCEPTANCE_BROWSER_ENGINE:-chromium}" == chromium &&
        "${CLAIMGRIND_ACCEPTANCE_BROWSER_SHARD:-1/1}" == 1/* &&
        -z "${CLAIMGRIND_ACCEPTANCE_BROWSER_SPEC:-}" ]]; then
    node web/tests/qualification/catalog-cutover.mjs
  fi
  # One native case sequences selected engines with their own fixture/bootstrap/readback.
  # Without a selected shard the case runs each declared shard in turn; eng/ci_policy.py owns both.
  local stage=acceptance-browser project browser_timeout
  local acceptance_scope="${CLAIMGRIND_ACCEPTANCE_BROWSER_ENGINE:-all} ${CLAIMGRIND_ACCEPTANCE_BROWSER_SHARD:-all}"
  browser_timeout="$(python3 eng/ci_policy.py browser-stage-minutes \
    "${CLAIMGRIND_ACCEPTANCE_BROWSER_ENGINE:-}" "${CLAIMGRIND_ACCEPTANCE_BROWSER_SHARD:-}")m"
  for project in "${acceptance_projects[@]}"; do
    tests "${project}" Release "${browser_timeout}" eng/expecto.acceptance.runsettings 'FullyQualifiedName~published browser acceptance'
  done
}

acceptance() {
  acceptance-native
  acceptance-browser
}

require_browsers
for stage in "${stages[@]}"; do
  "${stage}"
done
platform="$(uname -s)"
printf 'Stages passed on %s: %s\n' "${platform}" "${stages[*]}"
