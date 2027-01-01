#!/usr/bin/env bash
# The provider's account page takes ClaimGrind's texts: the realm names the theme, and the image has it.
# The image build checks that the texts are complete.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

name=webauthn-passwordless-display-name
expected="$(sed -n "s/^${name}=//p" "${build_source}/deployment/identity-account/messages/messages_lv.properties")"
[[ -n "${expected}" ]] || fail "messages_lv.properties has no ${name}."
served="$(curl --fail --silent --show-error --max-time 15 --cacert "${config}/ca.pem" \
  "${identity_origin}/resources/claimgrind/account/lv" \
  | python3 -c 'import json, sys; print({text["key"]: text["value"] for text in json.load(sys.stdin)}[sys.argv[1]])' \
    "${name}")"
[[ "${served}" == "${expected}" ]] \
  || fail "The account page calls a passkey '${served}' in Latvian, not '${expected}'."
passed "The provider's account page has ClaimGrind's texts."
