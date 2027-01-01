#!/usr/bin/env bash
# ClaimGrind starts and is ready without its identity provider, says why nobody can sign in, and
# signs people in again without a restart once the provider is back.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

"${evaluation[@]}" stop identity
"${evaluation[@]}" restart writer
# Web's health status lags a writer restart; wait until readiness passes through the front again.
for _ in $(seq 1 60); do
  status="$(curl --silent --max-time 12 --cacert "${config}/ca.pem" \
    --output /dev/null --write-out '%{http_code}' "${web_origin}/health/ready" || true)"
  [[ "${status}" == 200 ]] && break
  sleep 2
done
[[ "${status}" == 200 ]] ||
  fail "Readiness was ${status} without the identity provider, not 200."
# Dependency detail is answered only on the writer's private health socket.
status="$(curl --silent --show-error --max-time 12 --cacert "${config}/ca.pem" \
  --output /dev/null --write-out '%{http_code}' "${web_origin}/health/identity")"
[[ "${status}" == 404 ]] ||
  fail "The front answered ${status} for a dependency, not 404."
if "${evaluation[@]}" exec -T writer dotnet claimgrind-server.dll probe identity >"${work}/identity-probe.json"; then
  printf 'The private identity probe passed without the identity provider.\n' >&2
  exit 1
fi
grep -Fq '"reasons":["IDENTITY_UNAVAILABLE"]' "${work}/identity-probe.json"
status="$(curl --silent --show-error --max-time 12 --cacert "${config}/ca.pem" \
  --output "${work}/identity-login.json" --write-out '%{http_code}' "${web_origin}/auth/login")"
[[ "${status}" == 503 ]] ||
  fail "Signing in without the identity provider was answered ${status}, not 503."
grep -Fq 'IDENTITY_PROVIDER_UNAVAILABLE' "${work}/identity-login.json"
"${evaluation[@]}" start identity
recovered=false
for _ in $(seq 1 45); do
  if "${evaluation[@]}" exec -T writer dotnet claimgrind-server.dll probe identity >/dev/null; then
    recovered=true
    break
  fi
  sleep 2
done
[[ "${recovered}" == true ]] || fail 'The writer did not find the identity provider again.'
passed 'Local readiness survived cold discovery failure and the issuer recovered without restarting the writer.'
