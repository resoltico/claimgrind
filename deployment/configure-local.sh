#!/usr/bin/env bash
# Fresh local evaluation inputs. Refuse existing paths; never reset a directory or database.
set -euo pipefail
umask 077
configuration="${1:?Usage: configure-local.sh NEW_ABSOLUTE_DIRECTORY OWNER_DISPLAY_NAME [IANA_ZONE [WEB_PORT IDENTITY_PORT]]}"
owner_display_name="${2:?Enter an authored owner display name.}"
zone="${3:-Etc/UTC}"
web_port="${4:-5443}"
identity_port="${5:-5444}"
[[ $# -le 5 && "${configuration}" == /* && ! -e "${configuration}" && ! -L "${configuration}" ]] || {
  printf 'Use a new absolute configuration directory.\n' >&2; exit 2;
}
[[ "${owner_display_name}" != *$'\n'* && "${owner_display_name}" != *$'\r'* ]] || exit 2
[[ "${configuration}" != *$'\n'* && "${configuration}" != *$'\r'* && "${zone}" =~ ^[A-Za-z0-9_+/-]+$ ]] || exit 2
for port in "${web_port}" "${identity_port}"; do
  [[ "${port}" =~ ^[1-9][0-9]{0,4}$ && "${port}" -le 65535 ]] || exit 2
done
[[ "${web_port}" != "${identity_port}" ]] || exit 2
for tool in openssl docker node; do
  command -v "${tool}" >/dev/null || { printf 'Required tool is unavailable: %s\n' "${tool}" >&2; exit 2; }
done
if ! openssl_x509_help="$(openssl x509 -help 2>&1)" || [[ "${openssl_x509_help}" != *-copy_extensions* ]]; then
  printf 'Certificate setup requires openssl x509 with -copy_extensions. Select a compatible OpenSSL on PATH.\n' >&2
  exit 2
fi
script_path="${BASH_SOURCE[0]}"
if [[ "${script_path}" != */* ]]; then script_path="./${script_path}"; fi
root="$(CDPATH='' cd -- "${script_path%/*}/.." && pwd)"
postgres_image="$(node --input-type=module - "${root}/db/postgresql-baseline.json" <<'JAVASCRIPT'
import { readFileSync } from "node:fs";
const { supportedMajors } = JSON.parse(readFileSync(process.argv[2], "utf8"));
const image = supportedMajors?.length === 1 && supportedMajors[0].containerImage;
if (typeof image !== "string" || !/^postgres:[1-9][0-9]*\.[0-9]+@sha256:[0-9a-f]{64}$/u.test(image)) {
  throw new Error("The PostgreSQL baseline must contain one digest-pinned image.");
}
process.stdout.write(image);
JAVASCRIPT
)"
sign_in_callback="$(node --input-type=module - "${root}/deployment/host-auth-routes.json" <<'JAVASCRIPT'
import { readFileSync } from "node:fs";
const { signInCallback } = JSON.parse(readFileSync(process.argv[2], "utf8"));
if (typeof signInCallback !== "string" || !/^\/[a-z0-9/-]+$/u.test(signInCallback)) {
  throw new Error("The host authentication contract must declare a sign-in callback path.");
}
process.stdout.write(signInCallback);
JAVASCRIPT
)"
uuid() {
  local hex
  hex="$(openssl rand -hex 16)"
  printf '%s-%s-%s-%s-%s' "${hex:0:8}" "${hex:8:4}" "${hex:12:4}" "${hex:16:4}" "${hex:20:12}"
}

project="claimgrind-$(openssl rand -hex 8)"
owner_subject="$(set -e; uuid)"
mkdir -m 700 "${configuration}"
mkdir -m 700 "${configuration}/key-ring"
openssl rand -out "${configuration}/data.key" 32
for directory in postgres witness identity identity/realm web administration; do mkdir -m 755 "${configuration}/${directory}"; done
openssl req -x509 -newkey rsa:3072 -nodes -sha256 -days 31 -subj '/CN=ClaimGrind local evaluation CA' \
  -addext 'basicConstraints=critical,CA:TRUE,pathlen:0' -addext 'keyUsage=critical,keyCertSign,cRLSign' \
  -addext 'nameConstraints=critical,permitted;DNS:localhost,permitted;DNS:.localhost,permitted;DNS:postgres,permitted;DNS:witness' \
  -keyout "${configuration}/ca.key" -out "${configuration}/ca.pem" >/dev/null 2>&1
leaf() {
  local directory="$1" names="$2"
  openssl req -new -newkey rsa:2048 -nodes -sha256 -subj '/CN=ClaimGrind local evaluation' \
    -addext "subjectAltName=${names}" -addext 'extendedKeyUsage=serverAuth' \
    -keyout "${configuration}/${directory}/server.key" -out "${configuration}/${directory}/server.csr" >/dev/null 2>&1
  openssl x509 -req -in "${configuration}/${directory}/server.csr" -CA "${configuration}/ca.pem" \
    -CAkey "${configuration}/ca.key" -set_serial "0x$(openssl rand -hex 16)" -days 30 -sha256 -copy_extensions copy \
    -out "${configuration}/${directory}/server.pem" >/dev/null 2>&1
  rm "${configuration}/${directory}/server.csr"
}
leaf postgres 'DNS:postgres'
leaf witness 'DNS:witness'
leaf identity 'DNS:identity.localhost'
leaf web 'DNS:localhost'
rm -f "${configuration}/ca.key" "${configuration}/ca.srl"
openssl pkcs12 -export -in "${configuration}/web/server.pem" -inkey "${configuration}/web/server.key" \
  -certfile "${configuration}/ca.pem" -passout pass: -out "${configuration}/web/server.pfx" >/dev/null 2>&1
superuser_password="$(openssl rand -hex 32)"
owner_password="$(openssl rand -hex 32)"
runtime_password="$(openssl rand -hex 32)"
witness_superuser="$(openssl rand -hex 32)"
witness_owner="$(openssl rand -hex 32)"
witness_runtime="$(openssl rand -hex 32)"
web_secret="$(openssl rand -hex 32)"
service_secret="$(openssl rand -hex 32)"
owner_login="$(openssl rand -hex 32)"
printf '%s' "${superuser_password}" >"${configuration}/postgres/superuser.password"
printf '%s' "${owner_password}" >"${configuration}/postgres/owner.password"
printf '%s' "${runtime_password}" >"${configuration}/postgres/runtime.password"
printf '%s' "${web_secret}" >"${configuration}/web/client.secret"
printf '%s' "${service_secret}" >"${configuration}/service-client.secret"
printf '%s\n' "${owner_login}" >"${configuration}/owner-login.password"
printf '%s\n' "Host=postgres;Database=claimgrind;Username=claimgrind_owner;Password=${owner_password};SSL Mode=VerifyFull;Root Certificate=/etc/claimgrind/ca.pem" >"${configuration}/administration/owner.connection"
printf '%s\n' "Host=postgres;Database=claimgrind;Username=claimgrind_runtime;Password=${runtime_password};SSL Mode=VerifyFull;Root Certificate=/etc/claimgrind/runtime/ca.pem;Timeout=3;Command Timeout=10;Cancellation Timeout=500" >"${configuration}/web/runtime.connection"
printf '%s' "${witness_superuser}" >"${configuration}/witness/superuser.password"
printf '%s' "${witness_owner}" >"${configuration}/witness/owner.password"
printf '%s' "${witness_runtime}" >"${configuration}/witness/runtime.password"
printf '%s\n' "Host=witness;Database=witness;Username=claimgrind_witness_owner;Password=${witness_owner};SSL Mode=VerifyFull;Root Certificate=/etc/claimgrind/ca.pem" >"${configuration}/administration/witness.connection"
printf '%s\n' "Host=witness;Database=witness;Username=claimgrind_witness_runtime;Password=${witness_runtime};SSL Mode=VerifyFull;Root Certificate=/etc/claimgrind/runtime/ca.pem;Timeout=3;Command Timeout=5" >"${configuration}/web/witness.connection"
cp "${configuration}/ca.pem" "${configuration}/web/ca.pem"
cp "${configuration}/ca.pem" "${configuration}/administration/ca.pem"
cat >"${configuration}/identity/realm/claimgrind.json" <<JSON
{"realm":"claimgrind","enabled":true,"sslRequired":"all","loginWithEmailAllowed":false,"displayName":"ClaimGrind","loginTheme":"claimgrind","internationalizationEnabled":true,"supportedLocales":["en","lv","ar","ko","zh-Hans","zh-Hant","ja","es","de"],"defaultLocale":"en","bruteForceProtected":true,"bruteForceStrategy":"MULTIPLE","failureFactor":10,"waitIncrementSeconds":60,"maxFailureWaitSeconds":900,"maxDeltaTimeSeconds":43200,"quickLoginCheckMilliSeconds":1000,"minimumQuickLoginWaitSeconds":60,"permanentLockout":false,"clients":[
{"clientId":"claimgrind-web","enabled":true,"publicClient":false,"fullScopeAllowed":false,"secret":"${web_secret}","standardFlowEnabled":true,"directAccessGrantsEnabled":false,"redirectUris":["https://localhost:${web_port}${sign_in_callback}"],"attributes":{"pkce.code.challenge.method":"S256","post.logout.redirect.uris":"https://localhost:${web_port}/"}},
{"clientId":"claimgrind-cli","enabled":true,"publicClient":true,"fullScopeAllowed":false,"standardFlowEnabled":true,"directAccessGrantsEnabled":false,"redirectUris":["http://127.0.0.1"],"attributes":{"pkce.code.challenge.method":"S256"},"protocolMappers":[{"name":"api","protocol":"openid-connect","protocolMapper":"oidc-audience-mapper","config":{"included.custom.audience":"claimgrind-api","id.token.claim":"false","access.token.claim":"true"}},{"name":"claimgrind-principal","protocol":"openid-connect","protocolMapper":"oidc-hardcoded-claim-mapper","config":{"claim.name":"claimgrind_principal","claim.value":"human","jsonType.label":"String","id.token.claim":"false","access.token.claim":"true"}}]},
{"clientId":"claimgrind-service","enabled":true,"publicClient":false,"fullScopeAllowed":false,"secret":"${service_secret}","serviceAccountsEnabled":true,"standardFlowEnabled":false,"directAccessGrantsEnabled":false,"protocolMappers":[{"name":"api","protocol":"openid-connect","protocolMapper":"oidc-audience-mapper","config":{"included.custom.audience":"claimgrind-api","id.token.claim":"false","access.token.claim":"true"}},{"name":"claimgrind-principal","protocol":"openid-connect","protocolMapper":"oidc-hardcoded-claim-mapper","config":{"claim.name":"claimgrind_principal","claim.value":"service","jsonType.label":"String","id.token.claim":"false","access.token.claim":"true"}}]}
],"users":[{"id":"${owner_subject}","username":"owner","enabled":true,"email":"owner@example.test","emailVerified":true,"firstName":"Local","lastName":"Owner","requiredActions":[],"credentials":[{"type":"password","value":"${owner_login}","temporary":false}]}]}
JSON
cat >"${configuration}/web.env" <<ENV
CLAIMGRIND_CONNECTION_FILE=/etc/claimgrind/runtime/runtime.connection
CLAIMGRIND_WITNESS_CONNECTION_FILE=/etc/claimgrind/runtime/witness.connection
CLAIMGRIND_DATA_KEY_FILE=/run/claimgrind/data.key
CLAIMGRIND_WEB_CERTIFICATE_PATH=/etc/claimgrind/runtime/server.pfx
CLAIMGRIND_WEB_KEY_RING_DIRECTORY=/var/lib/claimgrind/key-ring
CLAIMGRIND_WEB_ORIGIN=https://localhost:${web_port}
CLAIMGRIND_WEB_LISTEN_ADDRESS=0.0.0.0
CLAIMGRIND_WEB_LISTEN_PORT=5443
CLAIMGRIND_WEB_PROBE_CA_CERT_FILE=/etc/claimgrind/runtime/ca.pem
CLAIMGRIND_OIDC_ISSUER=https://identity.localhost:${identity_port}/realms/claimgrind
CLAIMGRIND_OIDC_CLIENT_ID=claimgrind-web
CLAIMGRIND_OIDC_CLIENT_SECRET_FILE=/etc/claimgrind/runtime/client.secret
CLAIMGRIND_OIDC_API_AUDIENCE=claimgrind-api
CLAIMGRIND_OIDC_CLI_CLIENT_ID=claimgrind-cli
CLAIMGRIND_OIDC_SERVICE_CLIENT_IDS=claimgrind-service
CLAIMGRIND_OIDC_CA_CERT_FILE=/etc/claimgrind/runtime/ca.pem
ENV
# Escape dotenv syntax and interpolation while retaining the exact host path.
dotenv_configuration="${configuration//\\/\\\\}"
dotenv_configuration="${dotenv_configuration//\"/\\\"}"
dotenv_configuration="${dotenv_configuration//\$/\$\$}"
printf 'CLAIMGRIND_CONFIG_DIR="%s"\n' "${dotenv_configuration}" >"${configuration}/compose.env"
printf 'CLAIMGRIND_COMPOSE_PROJECT=%s\nCLAIMGRIND_BUSINESS_ZONE=%s\nCLAIMGRIND_HOST_PORT=%s\nCLAIMGRIND_IDENTITY_PORT=%s\n' "${project}" "${zone}" "${web_port}" "${identity_port}" >>"${configuration}/compose.env"
# Owner identity is public configuration; initialize mints the operation identity in its transaction.
dotenv_owner_name="${owner_display_name//\\/\\\\}"
dotenv_owner_name="${dotenv_owner_name//\"/\\\"}"
dotenv_owner_name="${dotenv_owner_name//\$/\$\$}"
printf 'CLAIMGRIND_OWNER_SUBJECT=%s\nCLAIMGRIND_OWNER_NAME="%s"\n' "${owner_subject}" "${dotenv_owner_name}" >>"${configuration}/compose.env"
# Public CLI settings only; argv and JSON serialization preserve the exact host path.
node --input-type=module - "${configuration}" "${web_port}" "${identity_port}" <<'JAVASCRIPT'
import { mkdirSync, writeFileSync } from "node:fs";
import path from "node:path";
const [configuration, webPort, identityPort] = process.argv.slice(2);
const profileDirectory = path.join(configuration, "cli", "claimgrind");
mkdirSync(profileDirectory, { recursive: true, mode: 0o700 });
writeFileSync(path.join(profileDirectory, "profile.json"), JSON.stringify({
  serviceUrl: `https://localhost:${webPort}/`,
  issuer: `https://identity.localhost:${identityPort}/realms/claimgrind`,
  clientId: "claimgrind-cli",
  authMode: "interactive",
  serviceTrustRootFile: path.join(configuration, "ca.pem"),
  oidcTrustRootFile: path.join(configuration, "ca.pem"),
}, null, 2) + "\n", { mode: 0o600, flag: "wx" });
JAVASCRIPT
if command -v certutil >/dev/null 2>&1; then
  mkdir -m 700 "${configuration}/browser-profile"
  certutil -N --empty-password -d "sql:${configuration}/browser-profile"
  certutil -A -d "sql:${configuration}/browser-profile" -n 'ClaimGrind evaluation CA' -t 'C,,' -i "${configuration}/ca.pem"
  certutil -L -d "sql:${configuration}/browser-profile" -n 'ClaimGrind evaluation CA' >/dev/null
  printf 'Created isolated Firefox profile: %s/browser-profile\n' "${configuration}"
else
  printf 'certutil is unavailable. After installing NSS tools, run these exact Bash commands:\n'
  printf 'mkdir -m 700 %q\n' "${configuration}/browser-profile"
  printf 'certutil -N --empty-password -d %q\n' "sql:${configuration}/browser-profile"
  printf 'certutil -A -d %q -n %q -t %q -i %q\n' "sql:${configuration}/browser-profile" 'ClaimGrind evaluation CA' 'C,,' "${configuration}/ca.pem"
  printf 'certutil -L -d %q\n' "sql:${configuration}/browser-profile"
fi
claimgrind_uid="$(id -u)"
claimgrind_gid="$(id -g)"
printf 'CLAIMGRIND_UID=%s\nCLAIMGRIND_GID=%s\n' "${claimgrind_uid}" "${claimgrind_gid}" >>"${configuration}/compose.env"
# ClaimGrind runs as the configuring user; only PostgreSQL/Keycloak require different owners.
# Only this newly created directory is mounted. The helper has no network or persistent data.
mount_configuration="${configuration//\"/\"\"}"
docker run --rm --name "${project}-permissions" --label claimgrind.configuration="${project}" \
  --network none --read-only --mount "type=bind,\"source=${mount_configuration}\",target=/config" \
  --user 0 --entrypoint /bin/sh "${postgres_image}" \
  -c 'set -eu; chown -R 999:999 /config/postgres /config/witness; chown -R 1000:1000 /config/identity'
unset superuser_password owner_password runtime_password witness_superuser witness_owner witness_runtime web_secret service_secret owner_login
printf 'Created fresh local configuration. Username: owner. Password file: %s/owner-login.password\n' "${configuration}"
printf 'Use the isolated browser profile and public CA. Leaf certificates expire after 30 days.\n'
printf 'CLI setup in Bash\nclaimgrind() { XDG_CONFIG_HOME=%q XDG_STATE_HOME=%q command claimgrind "$@"; }\nclaimgrind configure --show\n' \
  "${configuration}/cli" "${configuration}/cli-state"
printf 'Prepare source: bash eng/source-archive.sh SOURCE.tar.gz\nStart in Bash: docker compose --env-file %q -f deployment/compose.yaml up --build -d\n' "${configuration}/compose.env"
