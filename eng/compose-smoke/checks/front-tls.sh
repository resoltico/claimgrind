#!/usr/bin/env bash
# The Linux front negotiates TLS 1.3, or TLS 1.2 with forward-secret AEAD suites only, and sends
# COEP and no HSTS for its local origin. OpenSSL, which setup requires, can pin each version and
# suite; some system curl builds cannot.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

front_handshake() {
  openssl s_client -connect "localhost:${web_port}" -servername claimgrind.localhost -CAfile "${config}/ca.pem" \
    -verify_return_error -brief "$@" </dev/null 2>&1
}

# The transcript of a handshake the front must refuse: OpenSSL's failing exit is that refusal, so
# only a transcript that shows a negotiated protocol fails the check.
front_refusal() {
  openssl s_client -connect "localhost:${web_port}" -servername claimgrind.localhost -CAfile "${config}/ca.pem" \
    -verify_return_error -brief "$@" </dev/null 2>&1 || true
}

# One TLS 1.2 request for /health/live; "R" first asks openssl to renegotiate before sending it.
front_live_tls12() {
  {
    [[ "$1" == renegotiate ]] && { printf 'R\n'; sleep 2; }
    printf 'GET /health/live HTTP/1.1\r\nHost: claimgrind.localhost:%s\r\nConnection: close\r\n\r\n' "${web_port}"
    sleep 3
  } | openssl s_client -connect "localhost:${web_port}" -servername claimgrind.localhost -CAfile "${config}/ca.pem" \
    -verify_return_error -tls1_2 -ign_eof 2>&1 | grep -c '^HTTP/1.1 200' || true
}

refusal=0
front_handshake -tls1_3 | grep -F 'Protocol version: TLSv1.3' >/dev/null
front_handshake -tls1_2 -cipher ECDHE-RSA-AES256-GCM-SHA384 | grep -F 'Protocol version: TLSv1.2' >/dev/null
handshake="$(front_refusal -tls1_2 -cipher ECDHE-RSA-AES128-SHA)"
if grep -Fq 'Protocol version' <<<"${handshake}"; then
  printf 'The front must refuse a TLS 1.2 suite without AEAD.\n' >&2
  exit 1
fi
# The front fails the handshake of a connection that asks for another name; --insecure keeps
# certificate checks from being the reason the request fails, and curl exits 35 for a handshake.
curl --silent --max-time 12 --insecure --resolve "other.example.test:${web_port}:127.0.0.1" \
  --output /dev/null "https://other.example.test:${web_port}/health/live" || refusal=$?
if [[ "${refusal}" != 35 ]]; then
  printf 'The front must refuse another TLS server name in the handshake (curl exit %s).\n' "${refusal}" >&2
  exit 1
fi
answer="$(front_live_tls12 plain)"
if [[ "${answer}" != 1 ]]; then
  printf 'The renegotiation check could not see an answer without renegotiation.\n' >&2
  exit 1
fi
answer="$(front_live_tls12 renegotiate)"
if [[ "${answer}" != 0 ]]; then
  printf 'The front must refuse TLS renegotiation.\n' >&2
  exit 1
fi
# Security level 0 lets this client offer TLS 1.1 at all, so only the server can refuse it.
handshake="$(front_refusal -tls1_1 -cipher 'ALL:@SECLEVEL=0')"
if grep -Fq 'Protocol version' <<<"${handshake}"; then
  printf 'The front must refuse TLS 1.1.\n' >&2
  exit 1
fi
curl --fail --silent --show-error --max-time 12 --cacert "${config}/ca.pem" \
  --dump-header "${work}/front.headers" --output /dev/null "${web_origin}/health/ready"
if grep -Fqi 'strict-transport-security' "${work}/front.headers" \
    || ! grep -Fqi 'cross-origin-embedder-policy: require-corp' "${work}/front.headers"; then
  printf 'The local front must send COEP and no HSTS.\n' >&2
  exit 1
fi
passed 'The front served TLS 1.3 and AEAD TLS 1.2, refused CBC, TLS 1.1, renegotiation and other server names, and sent COEP and no HSTS.'
