#!/usr/bin/env bash
# Builds the evaluation stack from this checkout in STACK and starts it. Prepares the production
# template beside it, without starting it.
# Usage: bash set-up.sh STACK   (an empty directory)
set -euo pipefail
stack="${1:?Give an empty directory for the stack.}"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "${here}/../.." && pwd)"
web_port="${CLAIMGRIND_SMOKE_WEB_PORT:-17443}"
identity_port="${CLAIMGRIND_SMOKE_IDENTITY_PORT:-17444}"
unset CLAIMGRIND_SMOKE_WEB_PORT CLAIMGRIND_SMOKE_IDENTITY_PORT
# Its probes run on the front's network, so the front sees another client than this host.
probe_image="python:3.15.3-alpine@sha256:13776e2caf0d34b5e76aedb7cec8682d4912b694e2cfda15ec7391124c1d211b"
postgres_image="$(sed -nE 's/^[[:space:]]+image: (postgres:[^[:space:]]+)$/\1/p' "${root}/deployment/compose.yaml" | sort -u)"

# Re-offer a privately extracted source tree through its SOURCE-FILES inventory.
# The build must accept the private license even if the original offer was already private.
bash "${root}/eng/source-archive.sh" "${stack}/source.tar.gz"
mkdir "${stack}/private-source" "${stack}/source" "${stack}/public-extraction"
(umask 077; tar --no-same-permissions -xzf "${stack}/source.tar.gz" -C "${stack}/private-source")
bash "${stack}/private-source/eng/source-archive.sh" "${stack}/re-offer.tar.gz"
(umask 022; tar --no-same-permissions -xzf "${stack}/re-offer.tar.gz" \
  -C "${stack}/public-extraction" LICENSE-COMMERCIAL.md)
(umask 077; tar --no-same-permissions -xzf "${stack}/re-offer.tar.gz" -C "${stack}/source")
public_license="$(find "${stack}/public-extraction/LICENSE-COMMERCIAL.md" -perm 0600 -print)"
private_license="$(find "${stack}/source/LICENSE-COMMERCIAL.md" -perm 0600 -print)"
if [[ -z "${public_license}" || -z "${private_license}" ]]; then
  printf 'The source re-offer must preserve the private license mode under both extraction masks.\n' >&2
  exit 1
fi
cp "${stack}/re-offer.tar.gz" "${stack}/source/SOURCE.tar.gz"
# Compose bind-mounts these public inputs outside the image. Keep the archived
# bytes and modes, including the private license, for the image build witness.
chmod 0644 "${stack}/source/deployment/postgres-hba.conf" \
  "${stack}/source/db/restore-provider.sql" "${stack}/source/db/baseline.sql" "${stack}/source/db/witness.sql" \
  "${stack}/source/deployment/witness-hba.conf" "${stack}/source/deployment/identity-db-hba.conf"
chmod 0755 "${stack}/source/deployment/postgres-roles.sh" "${stack}/source/deployment/witness-roles.sh" \
  "${stack}/source/deployment/identity-db-roles.sh"
bash "${stack}/source/deployment/configure-local.sh" "${stack}/config" "Smoke owner" Etc/UTC "${web_port}" "${identity_port}"

evaluation_project="$(sed -n 's/^CLAIMGRIND_COMPOSE_PROJECT=//p' "${stack}/config/compose.env")"
if [[ ! "${evaluation_project}" =~ ^claimgrind-[a-f0-9]{16}$ ]]; then
  printf 'Configuration chose the unexpected project name %s.\n' "${evaluation_project}" >&2
  exit 1
fi
# Tear-down removes these tags, so they must be this stack's own. It removes nothing before stack.env.
for reference in "${evaluation_project}-runtime:latest" "${evaluation_project}-identity:latest"; do
  matches="$(docker image ls --quiet --filter "reference=${reference}")"
  if [[ -n "${matches}" ]]; then
    printf 'Compose smoke project image already exists: %s.\n' "${reference}" >&2
    exit 1
  fi
done
printf '%s=%s\n' evaluation_project "${evaluation_project}" \
  production_project "claimgrind-smoke-${evaluation_project#claimgrind-}" \
  web_port "${web_port}" identity_port "${identity_port}" \
  postgres_image "${postgres_image}" probe_image "${probe_image}" >"${stack}/stack.env.part"
mv "${stack}/stack.env.part" "${stack}/stack.env"
# shellcheck source=eng/compose-smoke/stack.sh
source "${here}/stack.sh"

# The production template with this checkout's exact final image and the disposable identity and
# witness on a network of their own. No registry image is fetched or published.
cat >"${stack}/production.override.yaml" <<YAML
services:
  administration:
    image: ${evaluation_project}-runtime
    pull_policy: never
    # The evaluation connection names its trust root and client certificate at the evaluation paths.
    volumes:
      - "${config}/ca.pem:/etc/claimgrind/ca.pem:ro"
      - "${config}/administration/admin.pem:/etc/claimgrind/admin.pem:ro"
      - "${config}/administration/admin.key:/etc/claimgrind/admin.key:ro"
      - "${config}/administration/witness-admin.pem:/etc/claimgrind/witness-admin.pem:ro"
      - "${config}/administration/witness-admin.key:/etc/claimgrind/witness-admin.key:ro"
    networks: [database, evaluation]
  writer:
    image: ${evaluation_project}-runtime
    pull_policy: never
    environment:
      CLAIMGRIND_OIDC_CA_CERT_FILE: /etc/claimgrind/runtime/ca.pem
    networks: [default, database, evaluation]
  web:
    image: ${evaluation_project}-runtime
    pull_policy: never
    environment:
      CLAIMGRIND_WEB_PROBE_CA_CERT_FILE: /etc/claimgrind/front/ca.pem
networks:
  evaluation:
    external: true
    name: ${evaluation_project}-qualification-dependencies
YAML

# Fetched once by its digest, as Compose fetches the stack's images; every probe run then uses only
# that local image.
if ! docker image inspect "${probe_image}" >/dev/null 2>&1; then
  docker pull --quiet "${probe_image}" >/dev/null
fi

# The databases' provisioning is checked before the candidate runtime image is built.
bash "${here}/interrupted-bootstrap.sh" "${stack}" production
"${production_database[@]}" down --volumes --timeout 20
bash "${here}/interrupted-bootstrap.sh" "${stack}" evaluation

installation="$(set -e; initialize INITIALIZED --build)"
printf '%s\n' "${installation}" >"${stack}/installation"
start_evaluation
# The checks in web/e2e drive a browser.
(cd "${build_source}/web" && npm ci && npm exec -- playwright install chromium)
