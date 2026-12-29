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
web_callback() {
  node --input-type=module - "${root}/deployment/host-auth-routes.json" "$1" <<'JAVASCRIPT'
import { readFileSync } from "node:fs";
const [routes, name] = process.argv.slice(2);
const callback = JSON.parse(readFileSync(routes, "utf8"))[name];
if (typeof callback !== "string" || !/^\/[a-z0-9/-]+$/u.test(callback)) {
  throw new Error("Invalid host authentication routes");
}
process.stdout.write(callback);
JAVASCRIPT
}
sign_in_callback="$(web_callback signInCallback)"
approval_callback="$(web_callback approvalCallback)"
provider_sign_out="$(web_callback providerSignOut)"
uuid() {
  local hex
  hex="$(openssl rand -hex 16)"
  printf '%s-%s-%s-%s-%s' "${hex:0:8}" "${hex:8:4}" "${hex:12:4}" "${hex:16:4}" "${hex:20:12}"
}

project="claimgrind-$(openssl rand -hex 8)"
owner_subject="$(set -e; uuid)"
mkdir -m 700 "${configuration}"
trap 'rm -f -- "${configuration}/ca.key" "${configuration}/client-ca.key"' EXIT
mkdir -m 700 "${configuration}/key-ring"
openssl rand -out "${configuration}/data.key" 32
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "${configuration}/ledger.key" 2>/dev/null
# Each directory is handed to the one service user that reads it; no other user may list it.
for directory in postgres witness identity identity-import identity-db writer front administration; do mkdir -m 700 "${configuration}/${directory}"; done
openssl req -x509 -newkey rsa:3072 -nodes -sha256 -days 31 -subj '/CN=ClaimGrind local evaluation CA' \
  -addext 'basicConstraints=critical,CA:TRUE,pathlen:0' -addext 'keyUsage=critical,keyCertSign,cRLSign' \
  -addext 'nameConstraints=critical,permitted;DNS:localhost,permitted;DNS:postgres,permitted;DNS:witness,permitted;DNS:identity-db,excluded;DNS:.postgres,excluded;DNS:.witness,excluded;DNS:.identity-db' \
  -keyout "${configuration}/ca.key" -out "${configuration}/ca.pem" >/dev/null 2>&1
# The trust root is public; the PostgreSQL health probe reads it as the container's postgres user.
chmod 644 "${configuration}/ca.pem"
leaf() {
  local directory="$1" names="$2" serial
  openssl req -new -newkey rsa:2048 -nodes -sha256 -subj '/CN=ClaimGrind local evaluation' \
    -addext "subjectAltName=${names}" -addext 'extendedKeyUsage=serverAuth' \
    -keyout "${configuration}/${directory}/server.key" -out "${configuration}/${directory}/server.csr" >/dev/null 2>&1
  serial="$(openssl rand -hex 16)"
  openssl x509 -req -in "${configuration}/${directory}/server.csr" -CA "${configuration}/ca.pem" \
    -CAkey "${configuration}/ca.key" -set_serial "0x${serial}" -days 30 -sha256 -copy_extensions copy \
    -out "${configuration}/${directory}/server.pem" >/dev/null 2>&1
  rm "${configuration}/${directory}/server.csr"
}
leaf postgres 'DNS:postgres'
leaf witness 'DNS:witness'
leaf identity 'DNS:identity.localhost'
leaf identity-db 'DNS:identity-db'
leaf front 'DNS:claimgrind.localhost'
rm -f "${configuration}/ca.key"
# Administration authenticates to PostgreSQL and the witness with one client certificate per role, from
# its own CA, separate from the server trust root. The certificate CN names the role; the CA key is discarded.
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -sha256 -days 31 \
  -subj '/CN=ClaimGrind local administration client CA' \
  -addext 'basicConstraints=critical,CA:TRUE,pathlen:0' -addext 'keyUsage=critical,keyCertSign,cRLSign' \
  -keyout "${configuration}/client-ca.key" -out "${configuration}/postgres/client-ca.pem" >/dev/null 2>&1
client_certificate() {
  local name="$1" role="$2" serial
  openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -sha256 -subj "/CN=${role}" \
    -addext 'extendedKeyUsage=clientAuth' -addext 'keyUsage=critical,digitalSignature' \
    -keyout "${configuration}/administration/${name}.key" -out "${configuration}/administration/${name}.csr" >/dev/null 2>&1
  serial="$(openssl rand -hex 16)"
  openssl x509 -req -in "${configuration}/administration/${name}.csr" -CA "${configuration}/postgres/client-ca.pem" \
    -CAkey "${configuration}/client-ca.key" -set_serial "0x${serial}" -days 30 -sha256 -copy_extensions copy \
    -out "${configuration}/administration/${name}.pem" >/dev/null 2>&1
  rm -f "${configuration}/administration/${name}.csr"
}
client_certificate admin claimgrind_admin
client_certificate witness-admin claimgrind_witness_admin
cp "${configuration}/postgres/client-ca.pem" "${configuration}/witness/client-ca.pem"
rm -f "${configuration}/client-ca.key"
openssl pkcs12 -export -in "${configuration}/front/server.pem" -inkey "${configuration}/front/server.key" \
  -certfile "${configuration}/ca.pem" -passout pass: -out "${configuration}/front/server.pfx" >/dev/null 2>&1
# The PFX carries the front's key; only the public leaf stays beside it.
rm "${configuration}/front/server.key"
superuser_password="$(openssl rand -hex 32)"
admin_password="$(openssl rand -hex 32)"
runtime_password="$(openssl rand -hex 32)"
auditor_password="$(openssl rand -hex 32)"
witness_superuser="$(openssl rand -hex 32)"
witness_admin="$(openssl rand -hex 32)"
witness_runtime="$(openssl rand -hex 32)"
identity_superuser="$(openssl rand -hex 32)"
identity_database="$(openssl rand -hex 32)"
web_secret="$(openssl rand -hex 32)"
web_approval_secret="$(openssl rand -hex 32)"
service_secret="$(openssl rand -hex 32)"
owner_login="$(openssl rand -hex 32)"
owner_code="$(set -e; node "${root}/deployment/identity-realm.mjs" --one-time-code)"
printf '%s' "${superuser_password}" >"${configuration}/postgres/superuser.password"
printf '%s' "${admin_password}" >"${configuration}/postgres/admin.password"
printf '%s' "${runtime_password}" >"${configuration}/postgres/runtime.password"
printf '%s' "${auditor_password}" >"${configuration}/postgres/auditor.password"
printf '%s' "${web_secret}" >"${configuration}/writer/client.secret"
printf '%s' "${web_approval_secret}" >"${configuration}/writer/approval-client.secret"
printf '%s' "${service_secret}" >"${configuration}/service-client.secret"
printf '%s\n' "${owner_login}" >"${configuration}/owner-login.password"
printf '%s\n' "${owner_code}" >"${configuration}/owner-login.code"
printf '%s\n' "Host=postgres;Database=claimgrind;Username=claimgrind_admin;Password=${admin_password};SSL Mode=VerifyFull;Channel Binding=Require;Root Certificate=/etc/claimgrind/ca.pem;SSL Certificate=/etc/claimgrind/admin.pem;SSL Key=/etc/claimgrind/admin.key" >"${configuration}/administration/admin.connection"
printf '%s\n' "Host=postgres;Database=claimgrind;Username=claimgrind_runtime;Password=${runtime_password};SSL Mode=VerifyFull;Channel Binding=Require;Root Certificate=/etc/claimgrind/runtime/ca.pem" >"${configuration}/writer/runtime.connection"
# Continuous verification reads the whole register; its command timeout bounds one batch, not the run.
printf '%s\n' "Host=postgres;Database=claimgrind;Username=claimgrind_auditor;Password=${auditor_password};SSL Mode=VerifyFull;Channel Binding=Require;Root Certificate=/etc/claimgrind/runtime/ca.pem;Timeout=3;Command Timeout=120;Cancellation Timeout=500" >"${configuration}/writer/auditor.connection"
printf '%s' "${witness_superuser}" >"${configuration}/witness/superuser.password"
printf '%s' "${witness_admin}" >"${configuration}/witness/admin.password"
printf '%s' "${witness_runtime}" >"${configuration}/witness/runtime.password"
printf '%s\n' "Host=witness;Database=witness;Username=claimgrind_witness_admin;Password=${witness_admin};SSL Mode=VerifyFull;Channel Binding=Require;Root Certificate=/etc/claimgrind/ca.pem;SSL Certificate=/etc/claimgrind/witness-admin.pem;SSL Key=/etc/claimgrind/witness-admin.key" >"${configuration}/administration/witness.connection"
printf '%s\n' "Host=witness;Database=witness;Username=claimgrind_witness_runtime;Password=${witness_runtime};SSL Mode=VerifyFull;Channel Binding=Require;Root Certificate=/etc/claimgrind/runtime/ca.pem" >"${configuration}/writer/witness.connection"
cp "${configuration}/ca.pem" "${configuration}/writer/ca.pem"
cp "${configuration}/ca.pem" "${configuration}/front/ca.pem"
cp "${configuration}/ca.pem" "${configuration}/administration/ca.pem"
cp "${configuration}/ca.pem" "${configuration}/identity/ca.pem"
printf '%s' "${identity_superuser}" >"${configuration}/identity-db/superuser.password"
printf '%s' "${identity_database}" >"${configuration}/identity-db/keycloak.password"
# Keycloak reads its database login from this file: never argv or the visible environment.
cat >"${configuration}/identity/keycloak.conf" <<CONF
db-url=jdbc:postgresql://identity-db:5432/keycloak?sslmode=verify-full&sslrootcert=/etc/claimgrind-identity/ca.pem&channelBinding=require
db-username=keycloak
db-password=${identity_database}
CONF
# The realm, with its client secrets, is read once: the identity-import service imports it into
# the identity database and deletes it. Keycloak itself never mounts this directory.
node "${root}/deployment/identity-realm.mjs" >"${configuration}/identity-import/claimgrind.json" <<JSON
{"webOrigin":"https://claimgrind.localhost:${web_port}","signInCallback":"${sign_in_callback}","approvalCallback":"${approval_callback}","providerSignOut":"${provider_sign_out}","webSecret":"${web_secret}","webApprovalSecret":"${web_approval_secret}","serviceSecret":"${service_secret}","ownerSubject":"${owner_subject}","ownerPassword":"${owner_login}","ownerCode":"${owner_code}"}
JSON
# The front's settings name no database login, key or identity secret; the writer's name no listener.
cat >"${configuration}/front.env" <<ENV
CLAIMGRIND_WEB_CERTIFICATE_PATH=/etc/claimgrind/front/server.pfx
CLAIMGRIND_WEB_ORIGIN=https://claimgrind.localhost:${web_port}
CLAIMGRIND_WEB_LISTEN_ADDRESS=0.0.0.0
CLAIMGRIND_WEB_LISTEN_PORT=${web_port}
CLAIMGRIND_WEB_PROBE_CA_CERT_FILE=/etc/claimgrind/front/ca.pem
CLAIMGRIND_WRITER_SOCKET=/run/claimgrind-writer/writer.sock
ENV
cat >"${configuration}/writer.env" <<ENV
CLAIMGRIND_CONNECTION_FILE=/etc/claimgrind/runtime/runtime.connection
CLAIMGRIND_WITNESS_CONNECTION_FILE=/etc/claimgrind/runtime/witness.connection
CLAIMGRIND_AUDITOR_CONNECTION_FILE=/etc/claimgrind/runtime/auditor.connection
CLAIMGRIND_DATA_KEY_FILE=/run/claimgrind/data.key
CLAIMGRIND_LEDGER_KEY_FILE=/run/claimgrind/ledger.key
CLAIMGRIND_WEB_KEY_RING_DIRECTORY=/var/lib/claimgrind/key-ring
CLAIMGRIND_WEB_ORIGIN=https://claimgrind.localhost:${web_port}
CLAIMGRIND_WRITER_SOCKET=/run/claimgrind-writer/writer.sock
CLAIMGRIND_OIDC_ISSUER=https://identity.localhost:${identity_port}/realms/claimgrind
CLAIMGRIND_OIDC_CLIENT_ID=claimgrind-web
CLAIMGRIND_OIDC_CLIENT_SECRET_FILE=/etc/claimgrind/runtime/client.secret
CLAIMGRIND_OIDC_API_AUDIENCE=claimgrind-api
CLAIMGRIND_OIDC_CLI_CLIENT_ID=claimgrind-cli
CLAIMGRIND_OIDC_CLI_APPROVAL_CLIENT_ID=claimgrind-cli-approval
CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_ID=claimgrind-web-approval
CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_SECRET_FILE=/etc/claimgrind/runtime/approval-client.secret
CLAIMGRIND_OIDC_SERVICE_CLIENT_IDS=claimgrind-service
CLAIMGRIND_OIDC_ACCEPTED_AMR=passkey,otp
CLAIMGRIND_OIDC_CA_CERT_FILE=/etc/claimgrind/runtime/ca.pem
ENV
# Escape dotenv syntax and interpolation while retaining the exact host path.
dotenv_configuration="${configuration//\\/\\\\}"
dotenv_configuration="${dotenv_configuration//\"/\\\"}"
dotenv_configuration="${dotenv_configuration//\$/\$\$}"
printf 'CLAIMGRIND_CONFIG_DIR="%s"\n' "${dotenv_configuration}" >"${configuration}/compose.env"
printf 'CLAIMGRIND_COMPOSE_PROJECT=%s\nCLAIMGRIND_BUSINESS_ZONE=%s\nCLAIMGRIND_HOST_PORT=%s\nCLAIMGRIND_FRONT_PORT=%s\nCLAIMGRIND_IDENTITY_PORT=%s\n' "${project}" "${zone}" "${web_port}" "${web_port}" "${identity_port}" >>"${configuration}/compose.env"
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
  serviceUrl: `https://claimgrind.localhost:${webPort}/`,
  issuer: `https://identity.localhost:${identityPort}/realms/claimgrind`,
  clientId: "claimgrind-cli",
  approvalClientId: "claimgrind-cli-approval",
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
# The front runs as a separate user so the writer can tell it from any other socket peer.
front_uid=64980
if [[ "${claimgrind_uid}" == "${front_uid}" ]]; then front_uid=64981; fi
printf 'CLAIMGRIND_UID=%s\nCLAIMGRIND_GID=%s\nCLAIMGRIND_FRONT_UID=%s\n' "${claimgrind_uid}" "${claimgrind_gid}" "${front_uid}" >>"${configuration}/compose.env"
# The writer runs as the configuring user; the front, PostgreSQL and Keycloak own their own files.
# Only this newly created directory is mounted. The helper has no network or persistent data.
mount_configuration="${configuration//\"/\"\"}"
docker run --rm --name "${project}-permissions" --label claimgrind.configuration="${project}" \
  --network none --read-only --mount "type=bind,\"source=${mount_configuration}\",target=/config" \
  --user 0 --entrypoint /bin/sh "${postgres_image}" \
  -c "set -eu; chown -R 999:999 /config/postgres /config/witness /config/identity-db; chown -R 1000:1000 /config/identity /config/identity-import; chown -R ${front_uid}:${claimgrind_gid} /config/front"
unset superuser_password admin_password runtime_password auditor_password witness_superuser witness_admin witness_runtime identity_superuser identity_database web_secret web_approval_secret service_secret owner_login owner_code
printf 'Created fresh local configuration. Username: owner. Password file: %s/owner-login.password. One-time code file: %s/owner-login.code\n' "${configuration}" "${configuration}"
printf 'Both serve the first sign-in only: it replaces the password and enrols an authenticator app. Sign in again with that, then add passkeys.\n'
printf 'Use the isolated browser profile and public CA. Leaf certificates expire after 30 days.\n'
printf 'CLI setup in Bash\nclaimgrind() { XDG_CONFIG_HOME=%q XDG_STATE_HOME=%q command claimgrind "$@"; }\nclaimgrind configure --show\n' \
  "${configuration}/cli" "${configuration}/cli-state"
printf 'Prepare source: bash eng/source-archive.sh SOURCE.tar.gz\nInitialize in Bash: docker compose --env-file %q -f deployment/compose.yaml run --build --rm administration\nStart in Bash: docker compose --env-file %q -f deployment/compose.yaml up -d\n' "${configuration}/compose.env" "${configuration}/compose.env"
