#!/usr/bin/env bash
# The provider's record of sign-ins, read by the command that operators use. It must fail here when
# an upgrade changes the provider's tables. Follows the owner's enrolment and a reset by the operator.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

identity_events=(node "${build_source}/deployment/list-identity-events.mjs" "${config}")
identity_event_rows() {
  identity_database 'SELECT count(*) FROM event_entity'
}

events="${work}/identity-events.log"
"${identity_events[@]}" --user owner >"${events}"
# The first sign-in replaced the password and enrolled an authenticator app.
for text in ' LOGIN .*name="owner"' ' UPDATE_CREDENTIAL .*credential_type="password"' \
    ' UPDATE_CREDENTIAL .*credential_type="otp"'; do
  grep -Eq "${text}" "${events}" || {
    printf 'The provider recorded no event like %s.\n' "${text}" >&2
    cut -d ' ' -f 1,2 "${events}" >&2
    exit 1
  }
done
# The newcomer's reset was an operator's change.
"${identity_events[@]}" --limit 10000 >"${events}"
if ! grep -Eq ' OPERATOR_[A-Z_]+ .*operatorClient="[^"]+".* changed="[^"]+"' "${events}"; then
  printf 'The event list shows no change by an operator.\n' >&2
  cut -d ' ' -f 1,2 "${events}" >&2
  exit 1
fi
# Failed sign-ins need no account, so they must leave nothing that could fill the database.
before="$(identity_event_rows)"
node "${build_source}/web/e2e/failed-sign-ins-smoke.mjs" \
  "${identity_origin}" 50
after="$(identity_event_rows)"
if [[ "${before}" != "${after}" ]]; then
  printf 'Failed sign-ins of unknown names left %s event rows, after %s.\n' "${after}" "${before}" >&2
  exit 1
fi
if "${identity_events[@]}" --user "x'; DROP TABLE event_entity; --" >"${events}" 2>&1 ||
    ! grep -Fq 'The realm has nobody with that user name.' "${events}"; then
  printf 'The event list did not take a hostile user name as a name.\n' >&2
  cat "${events}" >&2
  exit 1
fi
"${identity_events[@]}" --limit 1 >"${events}" 2>&1
listed="$(grep -c '^20' "${events}" || true)"
if [[ "${listed}" != 1 ]] ||
    ! grep -Fq 'Only the newest 1 events are listed; there are older ones.' "${events}"; then
  printf 'The event list did not say that it was cut off.\n' >&2
  cat "${events}" >&2
  exit 1
fi
"${identity_events[@]}" --since 2100-01-01 >"${events}" 2>&1
grep -Fxq 'No recorded event matches.' "${events}"
if grep -Fq 'they are off' "${events}"; then
  printf 'The event list calls a recording realm silent.\n' >&2
  exit 1
fi
# What people choose must not reach the terminal as control characters.
# The label is in a copy of one of the owner's events, which is removed again.
owner="$(setting CLAIMGRIND_OWNER_SUBJECT)"
copy_id='smoke-label'
identity_database "INSERT INTO event_entity SELECT (jsonb_populate_record(e, jsonb_build_object(
    'id', '${copy_id}', 'details_json_long_value', json_build_object(
      'credential_user_label', E'one\ntwo\u001b[2J\u202Ethree')::text))).*
  FROM event_entity e WHERE type='UPDATE_CREDENTIAL' AND user_id='${owner}' LIMIT 1" >/dev/null
"${identity_events[@]}" --user owner >"${events}"
identity_database "DELETE FROM event_entity WHERE id='${copy_id}'" >/dev/null
if ! grep -Fq 'credential_user_label="one\ntwo\u001b[2J\u{202e}three"' "${events}"; then
  printf 'The event list did not escape a label.\n' >&2
  cat -v "${events}" >&2
  exit 1
fi
# The same command with a write for its statements: PostgreSQL itself must refuse.
mkdir "${work}/writing"
docker_path="$(command -v docker)"
printf '#!/usr/bin/env bash\nexec %q "$@" <<<"DELETE FROM event_entity;"\n' "${docker_path}" \
  >"${work}/writing/docker"
chmod 700 "${work}/writing/docker"
if PATH="${work}/writing:${PATH}" "${identity_events[@]}" >"${events}" 2>&1 ||
    ! grep -Fq 'cannot execute DELETE in a read-only transaction' "${events}"; then
  printf 'The event list could have changed the identity database.\n' >&2
  cat "${events}" >&2
  exit 1
fi
# A column that an upgrade renamed is named instead of read as nothing.
identity_database 'ALTER TABLE event_entity RENAME COLUMN ip_address TO address' >/dev/null
status=0
"${identity_events[@]}" >"${events}" 2>&1 || status=$?
identity_database 'ALTER TABLE event_entity RENAME COLUMN address TO ip_address' >/dev/null
if [[ "${status}" == 0 ]] ||
    ! grep -Fq 'Missing or changed: event_entity.ip_address.' "${events}"; then
  printf 'The event list did not refuse a changed table.\n' >&2
  cat "${events}" >&2
  exit 1
fi
passed 'The provider records sign-ins and changed factors, no failed sign-in of an unknown name, and lists them escaped, bounded and by person.'
