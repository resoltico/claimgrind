#!/bin/bash
# Makes an existing Keycloak realm ask for credentials at every ClaimGrind sign-in, end each
# person's session after at most 8 hours and issue no offline tokens to the Web and CLI clients, as
# a realm that configure-local.sh writes does from its first import. A shorter session maximum is
# kept. Then ends every session in the realm, so that no refresh or offline token issued earlier
# works. Runs inside the evaluation stack's identity service. It creates a temporary administration
# client there and removes it, with any that an interrupted run left behind. Repeating it is safe;
# run one at a time, because each run removes every such client and work folder, including those of
# a run still in progress.
# Usage: docker compose --env-file CONFIG/compose.env -f deployment/compose.yaml \
#          exec -T identity bash -s <deployment/require-fresh-sign-in.sh
set -euo pipefail
shopt -s inherit_errexit
umask 077
flow="claimgrind sign-in"
path="authentication/flows/${flow// /%20}/executions"
prefix="claimgrind-setup-"
# As long as ClaimGrind honours one sign-in, in seconds.
session_maximum=28800
work="$(mktemp -d "/tmp/${prefix}XXXXXXXX")"
administrator="${work##*/}"
attempted=""
issuer=""
bound=""
export KC_CLI_CLIENT_SECRET
KC_CLI_CLIENT_SECRET="$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')"

admin() {
  /opt/keycloak/bin/kcadm.sh "$@" --config "${work}/session"
}

sign_in() {
  admin config credentials --server "${issuer}" --realm master --client "${administrator}"
}

# The identifier in kcadm's CSV rows whose second field is the given name.
identifier() {
  sed -nE "s/^\"([^\"]+)\",\"$1\"\$/\\1/p"
}

setup_clients() {
  admin get clients -r master -q "clientId=${prefix}" -q search=true --fields id,clientId --format csv |
    identifier "${prefix}[A-Za-z0-9]+"
}

# Removes every setup client, this run's last because its session ends with it. For finish, which has
# turned errexit off and checks the outcome.
remove_setup_clients() {
  local found id name deleted own=""
  found="$(admin get clients -r master -q "clientId=${prefix}" -q search=true --fields id,clientId \
    --format csv)"
  while IFS=, read -r id name; do
    id="${id//\"/}"
    name="${name//\"/}"
    [[ "${name}" == "${prefix}"* ]] || continue
    if [[ "${name}" == "${administrator}" ]]; then
      own="${id}"
    else
      admin delete "clients/${id}" -r master
      deleted=$?
      if (( deleted == 0 )); then printf 'Removed %s, which an interrupted run left.\n' "${name}"; fi
    fi
  done <<<"${found}"
  [[ -n "${own}" ]] && admin delete "clients/${own}" -r master
}

# Keycloak answers invalid_client only when it holds no such client.
finish() {
  local status=$? answer
  trap '' HUP INT TERM
  set +e
  if [[ -n "${attempted}" ]]; then
    answer="$(sign_in 2>&1)"
    if [[ "${answer}" == *"[invalid_client]"* ]]; then
      printf 'The administration client %s was never created.\n' "${administrator}" >&2
    else
      remove_setup_clients
      answer="$(sign_in 2>&1)"
      if [[ "${answer}" == *"[invalid_client]"* ]]; then
        printf 'Removed the administration client %s.\n' "${administrator}"
        rm -rf -- "/tmp/${prefix}"*
      else
        printf '%s\nThe administration client %s may remain in the master realm. Run this again to remove it.\n' \
          "${answer}" "${administrator}" >&2
        status=1
      fi
    fi
  fi
  rm -rf -- "${work}"
  exit "${status}"
}

# The identifiers of a client's offline_access scope among its default or optional scopes.
offline_scope() {
  admin get "clients/$1/$2-client-scopes" -r claimgrind --fields id,name --format csv |
    identifier offline_access
}

client_id() {
  admin get clients -r claimgrind -q "clientId=$1" --fields id,clientId --format csv | identifier "$1"
}

# A realm setting that is a number of seconds.
seconds() {
  local value
  value="$(admin get realms/claimgrind --fields "$1" --format csv --noquotes)"
  if [[ ! "${value}" =~ ^[0-9]+$ ]]; then
    printf 'The realm answered "%s" for %s, not a number of seconds.\n' "${value}" "$1" >&2
    return 1
  fi
  printf '%s\n' "${value}"
}

# The bound flow must ask for the password, and no step in it may accept an earlier sign-in. Neither
# client may offer offline tokens, and no session may last longer than the maximum.
verify() {
  local name overrides steps client kind scope lifespan remembered
  lifespan="$(seconds ssoSessionMaxLifespan)"
  remembered="$(seconds ssoSessionMaxLifespanRememberMe)"
  if (( lifespan < 1 || lifespan > session_maximum || remembered > session_maximum )); then
    printf 'A session in the realm can last longer than %s seconds.\n' "${session_maximum}" >&2
    return 1
  fi
  for name in claimgrind-web claimgrind-cli; do
    overrides="$(admin get clients -r claimgrind -q "clientId=${name}" \
      --fields 'clientId,authenticationFlowBindingOverrides(browser)' --format csv)"
    if [[ "${overrides}" != "\"${name}\",\"${bound}\"" ]]; then
      printf 'The client %s does not use the sign-in flow.\n' "${name}" >&2
      return 1
    fi
    client="$(client_id "${name}")"
    for kind in default optional; do
      scope="$(offline_scope "${client}" "${kind}")"
      if [[ -n "${scope}" ]]; then
        printf 'The client %s still offers offline tokens.\n' "${name}" >&2
        return 1
      fi
    done
  done
  steps="$(admin get "${path}" -r claimgrind --fields requirement,providerId --format csv)"
  if ! grep -Fxq '"REQUIRED","auth-username-password-form"' <<<"${steps}" ||
    grep -Eq '^"(REQUIRED|ALTERNATIVE|CONDITIONAL)","(auth-cookie|auth-spnego)"$' <<<"${steps}"; then
    printf 'The flow "%s" does not ask for a password at every sign-in. Correct or rename it.\n%s\n' \
      "${flow}" "${steps}" >&2
    return 1
  fi
}

# A function, so that bash has read all of it before it starts and a closed input cannot cut it short.
main() {
  local cookies cookie name client kind scope lifespan remembered
  issuer="$(tr '\0' '\n' </proc/1/cmdline | sed -n 's/^--hostname=//p')"
  keytool -importcert -noprompt -alias claimgrind -file /etc/claimgrind-identity/ca.pem \
    -keystore "${work}/trust.p12" -storetype PKCS12 -storepass claimgrind 2>/dev/null
  admin config truststore --trustpass claimgrind "${work}/trust.p12"

  printf 'Creating the temporary administration client %s in the master realm.\n' "${administrator}"
  attempted=yes
  # The running service holds the management port; this short-lived process needs another.
  CLAIMGRIND_SETUP_SECRET="${KC_CLI_CLIENT_SECRET}" /opt/keycloak/bin/kc.sh \
    --config-file=/etc/claimgrind-identity/keycloak.conf bootstrap-admin service --optimized --no-prompt \
    --http-management-host=127.0.0.1 --http-management-port=9001 \
    --client-id "${administrator}" --client-secret:env CLAIMGRIND_SETUP_SECRET >"${work}/log" 2>&1 || {
    cat "${work}/log" >&2
    return 1
  }
  sign_in 2>/dev/null

  bound="$(admin get authentication/flows -r claimgrind --fields id,alias --format csv | identifier "${flow}")"
  if [[ -z "${bound}" ]]; then
    admin create authentication/flows/browser/copy -r claimgrind -s "newName=${flow}"
    bound="$(admin get authentication/flows -r claimgrind --fields id,alias --format csv | identifier "${flow}")"
  fi
  cookies="$(admin get "${path}" -r claimgrind --fields id,providerId --format csv | identifier auth-cookie)"
  for cookie in ${cookies}; do
    admin update "${path}" -r claimgrind -b "{\"id\":\"${cookie}\",\"requirement\":\"DISABLED\"}"
  done
  for name in claimgrind-web claimgrind-cli; do
    client="$(client_id "${name}")"
    admin update "clients/${client}" -r claimgrind -s "authenticationFlowBindingOverrides.browser=${bound}"
    for kind in default optional; do
      scope="$(offline_scope "${client}" "${kind}")"
      if [[ -n "${scope}" ]]; then
        admin delete "clients/${client}/${kind}-client-scopes/${scope}" -r claimgrind
      fi
    done
  done
  lifespan="$(seconds ssoSessionMaxLifespan)"
  if (( lifespan < 1 || lifespan > session_maximum )); then
    admin update realms/claimgrind -s "ssoSessionMaxLifespan=${session_maximum}"
  fi
  # Zero means that a remembered session has the ordinary maximum.
  remembered="$(seconds ssoSessionMaxLifespanRememberMe)"
  if (( remembered > session_maximum )); then
    admin update realms/claimgrind -s "ssoSessionMaxLifespanRememberMe=${session_maximum}"
  fi
  verify
  admin create realms/claimgrind/logout-all -b '{}'
  echo 'Every Web and CLI sign-in now asks for credentials, a session at the provider ends within 8 hours and neither client gets offline tokens. Every earlier session there has ended.'
}

trap finish EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
main </dev/null
