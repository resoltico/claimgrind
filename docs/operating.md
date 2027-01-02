# Operating an installation

The production Compose template uses the released server image and operator-provided HTTPS,
identity provider and credentials. Operators manage storage, key custody, backups and monitoring.
For a separate synthetic installation, see [Getting started](getting-started.md).

`claimgrind-server serve` starts the HTTPS host. The same program supplies owner administration
subcommands; it requires a subcommand and returns usage status 64 when none is supplied. Use
`claimgrind-server help` lists the commands, probes, settings, and exit codes. Use `help --json` for
structured help or `help exit-codes` for exit meanings. `serve --help` shows the same command help.
Owner credentials belong only in the administration environment. The runtime image contains the
server and its assets on an [Alpine ASP.NET base](../deployment/Dockerfile) with full ICU data,
time-zone data and CA certificates. It runs as a non-root user and starts `dotnet claimgrind-server.dll`;
pass a subcommand as the container command, as the Compose `administration` and `web` services do.
The human CLI is distributed separately.

| Task | Start here |
| --- | --- |
| Deploy a released image and install the CLI | [Install from release artifacts](#install-from-release-artifacts) |
| Provision the register and the independent witness | [Install a fresh register](#install-a-fresh-register) |
| Recover owner access or rotate keys | [Recover owner access](#recover-owner-access) and [Data-at-rest keys](#data-at-rest-keys) |
| Diagnose startup and admission | [Startup and health](#startup-and-health) and [Request admission](#request-admission) |
| Replace exposed credentials | [Credential exposure and replacement](#credential-exposure-and-replacement) |
| Back up, restore, or verify an installation | [Backups and restore](#backups-and-restore) and [Verification and reconstruction](#verification-and-reconstruction) |

## Install from release artifacts

Choose one version from [GitHub Releases](https://github.com/resoltico/claimgrind/releases). Use the
server image digest from its notes and download `SOURCE.tar.gz` and the CLI archive for your platform.
Verify the image and each downloaded archive against the release workflow before use. Sign in to
GitHub CLI and authenticate your Docker client to GHCR for attestation verification. Deployment
pulls the public image by digest. Replace `IMAGE_SHA256` with the 64 hexadecimal digits from the
release notes and set the CLI archive name for your platform.

```sh
claimgrind_release_workflow=resoltico/claimgrind/.github/workflows/release.yml
claimgrind_cli_archive=claimgrind-cli-linux-musl-x64.tar.gz
gh attestation verify oci://ghcr.io/resoltico/claimgrind-server@sha256:IMAGE_SHA256 \
  --repo resoltico/claimgrind --signer-workflow "$claimgrind_release_workflow"
gh attestation verify SOURCE.tar.gz \
  --repo resoltico/claimgrind --signer-workflow "$claimgrind_release_workflow"
gh attestation verify "$claimgrind_cli_archive" \
  --repo resoltico/claimgrind --signer-workflow "$claimgrind_release_workflow"
```

Verify the checksum manifest against the same release workflow, then compare each downloaded
archive with its entry before extracting it.

```sh
gh attestation verify SHA256SUMS \
  --repo resoltico/claimgrind --signer-workflow "$claimgrind_release_workflow"
grep -F '  SOURCE.tar.gz' SHA256SUMS | shasum -a 256 -c
grep -F "  $claimgrind_cli_archive" SHA256SUMS | shasum -a 256 -c
```

| Platform | CLI archive |
| --- | --- |
| Linux x64 (musl, such as Alpine) | `claimgrind-cli-linux-musl-x64.tar.gz` |
| Linux ARM64 (musl, such as Alpine) | `claimgrind-cli-linux-musl-arm64.tar.gz` |
| macOS ARM64 | `claimgrind-cli-osx-arm64.tar.gz` |

Extract the CLI archive into its own directory and keep the apphost and its supporting files
together. Install the .NET runtime for the target framework declared in
[the build properties](../Directory.Build.props). On Linux, use the matching musl
runtime for your CPU, such as the runtime in Microsoft's Alpine image. Run `./claimgrind help`
from the extracted directory, then follow [CLI use](integrating.md#cli-use) to configure access.

From the extracted source, use [compose.yaml](../deployment/production/compose.yaml) and copy
[production.env.example](../deployment/production/production.env.example) to a private
operator-controlled path. Set `CLAIMGRIND_SERVER_SHA256` to the 64 hexadecimal digits after
`sha256:` in the release notes. The published server image runs on Linux x64. The template runs the
server as two processes from that image. The writer (`serve-writer`) alone holds the database
logins, the data and ledger keys, the session key ring and the identity client secret; it joins
PostgreSQL on a private network and listens only on a Unix socket in a volume it shares with the
front. The front (`serve`) publishes the HTTPS port, serves the browser documents and relays API,
sign-in and readiness requests to the writer. It runs as `CLAIMGRIND_FRONT_UID`, has its own
network and no egress, and holds only its TLS certificate. An internal Docker network would publish
no port, so the front's `edge` network turns off masquerading instead
(`com.docker.network.bridge.enable_ip_masquerade: "false"`): a Linux engine still publishes the
port and forwards replies to clients, but gives the front's own connections no route out. Docker
Desktop ignores that option, so there the front can reach outside hosts; block its subnet's egress
in a host firewall, or run on a Linux engine. The Compose smoke shows the block on Linux and skips the
check on Docker Desktop. The writer accepts socket connections
only from that user in `CLAIMGRIND_GID`, logs each refused peer as `writerPeerRefused` with its
`peerUid` and `peerGid`, and rechecks every credential itself. The socket directory is a memory file
system owned by the writer with mode 0711, which the front mounts read-only. The front waits at most 210 seconds
for one relayed exchange, longer than any writer deadline; a writer that has not answered by then
is reported as `INTERNAL` with phase `STARTED_UNCONFIRMED`, and an unreachable writer with phase
`NOT_STARTED`. An attachment transfer still open at its 180-second deadline has its connection
closed, as when the writer serves the client directly.

Set the public web origin and OIDC client settings for your issuer. Register the confidential
browser client's redirect URI at the web origin plus the sign-in callback in the
[host authentication paths](../deployment/host-auth-routes.json), and its post-logout redirect
URI at the web origin plus `/`. Have the provider [report sign-outs](#sign-outs-at-the-provider) to the
same client. The issuer must advertise an HTTPS `end_session_endpoint` in
discovery metadata. Keep logout query parameters out of identity-provider and proxy logs because
the request carries an ID token hint. Configure the native client and API audience for CLI access. See [CLI use](integrating.md#cli-use).
Set `CLAIMGRIND_OIDC_ACCEPTED_AMR` to the methods that prove a second factor at your provider; the
writer does not start without it. See [Second factors](#second-factors).

Prepare these paths under the absolute `CLAIMGRIND_CONFIG_DIR`.

| Path | Contents |
| --- | --- |
| `data.key` | A private 32-byte master key file, mounted read-only by the writer and administration. Generate it using a cryptographic random source and set mode 0600. |
| `ledger.key` | The private ledger signing key: an ECDSA P-256 key in PKCS#8 PEM, mounted read-only by the writer and administration. Generate it with `openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256` and set mode 0600. See [Ledger signing key](#ledger-signing-key). |
| `postgres/superuser.password` | Separate bootstrap password for `postgres`, mounted only in PostgreSQL. Use 64 lowercase hexadecimal characters and mode 0600. |
| `postgres/admin.password`, `postgres/runtime.password`, `postgres/auditor.password` | Separate passwords for `claimgrind_admin`, `claimgrind_runtime` and the read-only `claimgrind_auditor`. Use 64 lowercase hexadecimal characters for each. The schema owner `claimgrind_owner` cannot log in and has no password. |
| `postgres/client-ca.pem` | The administration client CA: PostgreSQL accepts `claimgrind_admin`, and the witness accepts `claimgrind_witness_admin`, only with a certificate it issued whose CN is that role. Use a CA that issues certificates for this installation's administration alone, because any certificate it issues with that CN is accepted. Give each server a copy and keep the CA private key offline. |
| `ca.pem` | PostgreSQL trust root for the Compose database health probe. It is public: mode 0644, readable by UID 999. |
| `postgres/server.pem`, `postgres/server.key` | PostgreSQL TLS certificate for the `postgres` hostname and its private key. PostgreSQL runs as the image's `postgres` user (UID and GID 999) with no capabilities: give the `postgres` directory and its files to 999 with mode 0700 and 0600, or keep the key root-owned with mode 0640 and group 999. Use an RSA or ECDSA certificate with a SHA-256 or stronger signature; channel binding does not support Ed25519 or RSA-PSS server certificates. |
| `front/server.pfx` | A passwordless PFX with one private key, its publicly trusted HTTPS leaf certificate for the web origin, and all required intermediate certificates. Give the `front` directory and file to `CLAIMGRIND_FRONT_UID`; nothing else goes in it. |
| `writer/client.secret` | The confidential browser client's OIDC client secret. |
| `writer/approval-client.secret` | The secret of the Web app's [approvals client](#approvals). Use a secret of its own, not that of `writer/client.secret`; nothing checks this. |
| `writer/runtime.connection`, `writer/ca.pem` | Runtime connection string and the PostgreSQL trust root. Set `Root Certificate=/etc/claimgrind/runtime/ca.pem`. |
| `writer/auditor.connection` | The `claimgrind_auditor` connection string for [continuous verification](#continuous-verification), with verified TLS and a command timeout long enough for one verification batch. |
| `administration/admin.connection`, `administration/ca.pem`, `administration/admin.pem`, `administration/admin.key` | Administration connection string, the PostgreSQL trust root, and the administration client certificate and its private key (mode 0600). Set `Root Certificate=/etc/claimgrind/administration/ca.pem;SSL Certificate=/etc/claimgrind/administration/admin.pem;SSL Key=/etc/claimgrind/administration/admin.key`. |
| `writer/witness.connection`, `administration/witness.connection` | Separate `claimgrind_witness_runtime` and `claimgrind_witness_admin` connections to the independent recovery witness. Use verified TLS and each role’s own credential. |
| `administration/witness-admin.pem`, `administration/witness-admin.key` | The witness administration client certificate, whose CN is `claimgrind_witness_admin`, and its private key (mode 0600). Set `SSL Certificate` and `SSL Key` to their mounted paths in `administration/witness.connection`. |
| `key-ring/` | Persistent writer key ring directory with mode 0700. |

Use `Host=postgres;Database=claimgrind;SSL Mode=VerifyFull;Channel Binding=Require` in every connection, with the username and
password for that connection. Make the writer and administration files readable by `CLAIMGRIND_UID`
and `CLAIMGRIND_GID`, and give the key ring directory to that UID. Use a different
`CLAIMGRIND_FRONT_UID` for the front; it must not be able to read the writer's files. A front that runs as
the writer's user can read every writer key, so the writer reports that case at startup as the
`PEER_SHARES_WRITER_USER` security event. Neither peer setting may be 0. See [Private configuration](#private-configuration).

For suspected runtime or OIDC credential exposure, see
[Credential exposure and replacement](#credential-exposure-and-replacement).

Provision a dedicated PostgreSQL witness for each installation before initialization. Create
`claimgrind_witness_owner` as a NOLOGIN role that owns the database, and two unprivileged NOINHERIT
logins, `claimgrind_witness_runtime` and `claimgrind_witness_admin`. As the witness cluster
administrator, `SET ROLE claimgrind_witness_owner` and apply [witness.sql](../db/witness.sql); the
[evaluation role script](../deployment/witness-roles.sh) shows the exact statements. Neither login
holds a table privilege: each may only execute the functions the schema grants it. Restrict database connections to the
two logins over TLS with SCRAM, and require a client certificate naming the role for
`claimgrind_witness_admin`: start from the [witness access rules](../deployment/witness-hba.conf), set the database name to yours, and point `ssl_ca_file` at the administration client CA. Set
`ssl_min_protocol_version=TLSv1.3`, [`ssl_groups`](#key-exchange-with-the-databases) and `log_connections`, use the witness server’s own trusted TLS configuration, and preserve its storage
and recovery independently from the register. The two databases must run on independent
PostgreSQL instances. Place the witness within 150 ms round trip of the writer; see
[witness distance and outages](#witness-distance-and-outages). The [witness SQL](../db/witness.sql) grants the runtime functions for
checking the active generation, acknowledging disclosures and checking and acknowledging digest
dispatch.
For external primary provisioning, grant the administration and runtime roles execute permission on
`pg_catalog.pg_control_system()`. Grant the same function to all three witness roles in the
witness database. ClaimGrind compares the connected PostgreSQL system identifiers. Install
[restore-provider.sql](../db/restore-provider.sql) as the register cluster administrator so
administration can verify the current timeline history. Neither application role needs replication
or general file-reading permission. The templates provision the required register permissions. The evaluation template provisions a second disposable PostgreSQL
instance with a distinct volume and credentials. It shares the evaluation host's failure domain.

Start PostgreSQL, initialize through the administration profile, and then start the web host.
Substitute your business zone, issuer, owner subject and owner name. Run these from the extracted
source directory with your environment file path.

If the source offer was extracted with private file permissions, restore the modes of the
public inputs that the Compose database bind-mounts. Leave configuration and credential files
at their documented private modes.

```sh
chmod 0644 deployment/postgres-hba.conf db/restore-provider.sql db/baseline.sql
chmod 0755 deployment/postgres-roles.sh
```

```sh
docker compose --env-file /PRIVATE/production.env -f deployment/production/compose.yaml up -d --wait postgres
docker compose --env-file /PRIVATE/production.env -f deployment/production/compose.yaml \
  --profile administration run --rm administration initialize ZONE \
  --owner-issuer URL --owner-subject SUBJECT --owner-name "OWNER NAME"
docker compose --env-file /PRIVATE/production.env -f deployment/production/compose.yaml up -d --wait web
```

Use the same administration profile to run later owner commands. The web host works with the
runtime connection, and the administration connection and client key are mounted only by the
administration service. The Compose database accepts TCP connections only for the runtime and
administration logins over TLS with SCRAM on the `claimgrind` database; administration must also
present its client certificate. The schema owner cannot log in. The container validates password
syntax, TLS PEM, private key ownership and permissions, key pairing, the certificate chain and
hostname `postgres`, the administration client CA and the baseline file before it launches the pinned
upstream PostgreSQL entrypoint. After the final listener starts, the startup wrapper uses the local socket
to provision a pristine database in one transaction: the roles, the restore provider, and the
[SQL baseline](../db/baseline.sql) applied in the owner role with its SHA-256 recorded. Restarting
reuses a database interrupted between initialization and provisioning. The observational health
command verifies the database profile, that the owner cannot log in, that no role is a member of
another, that the logins own nothing and hold no parameter privileges, the database grants, the
recorded baseline, and the runtime TLS login.

If startup finds an initialized cluster with no `claimgrind` database, it stops with a missing
database diagnostic. Preserve the volume. Have the database operator inspect the cluster
through its local `postgres` control database and restore any missing data using the recovery
procedure. If the operator independently confirms an interrupted, pristine installation,
they can create the empty database as `postgres` using the profile below. Leave the
application roles absent and restart Compose to finish role provisioning.

```sql
CREATE DATABASE claimgrind OWNER postgres TEMPLATE template0 ENCODING 'UTF8'
  LOCALE_PROVIDER builtin BUILTIN_LOCALE 'C.UTF-8';
```

Startup leaves database creation for an already-initialized cluster to the operator. A repeat
start checks the configured credentials without modifying them. Have the database operator
inspect partial provisioning, owner or grant drift, and credential mismatches. Preserve the
existing volume while investigating.
Compose limits each service's process and thread count. Set memory limits to suit the installation's
workload and host capacity.

## Install a fresh register

Use matching service, browser and CLI builds. Provision an empty database with the current
[SQL baseline](../db/baseline.sql), initialize it, and provision a matching independent [recovery
witness](../db/witness.sql). Before accessing register data, the service and owner commands check the
[installation format and identity](../src/ClaimGrind.RecordFormat/InstallationFormat.fs) and the
installed baseline. The identity also binds ledger roots and the witness. Incompatible
installations require a fresh register and matching witness. Restore backups using matching builds
and keys. For an incompatible register, operator commands report `FORMAT_MISMATCH` or
`SCHEMA_MISMATCH` according to the failed check. An incompatible witness reports
`WITNESS_MISMATCH` in owner commands or `RUNTIME_WITNESS_MISMATCH` at Web startup.

There is no import from an incompatible register. Before you replace one, take out what you need with
the release that wrote it: [CSV files](integrating.md#csv-downloads) of cases, case histories, reports,
reminders and people's changes, and each attachment on its own. Keep that release, the register, the
witness and the keys for as long as you may have to look something up.

Settle unconfirmed operations against the installation that received them before replacing it. Keep
the matching database, keys, build, browser profiles, CLI state, and unresolved operation IDs until
their outcomes are known. Use an authorized [operation lookup](integrating.md#operation-lookup) if a
journal entry is unreadable. A fresh installation requires fresh sign-in and API credentials.

Prepare separate administration and runtime credentials, an administration client certificate, a protected writer key ring, an OIDC issuer
and audience, and HTTPS. The [evaluation Compose file](../deployment/compose.yaml) and
[image build](../deployment/Dockerfile) declare deployment inputs. Supported PostgreSQL versions and
image pins are in [postgresql-baseline.json](../db/postgresql-baseline.json). Framework-dependent CLI
distributions require at least the .NET runtime patch supplied by the SDK in [global.json](../global.json).
The supplied application images include their pinned runtime.

### PostgreSQL database profile

Connection strings with `Multiplexing` or `Write Coalescing Buffer Threshold Bytes` are
refused. If you set `Application Name`, use that value when filtering the Npgsql
`db.client.connection.pool.name` metric label.

Use the PostgreSQL version in [postgresql-baseline.json](../db/postgresql-baseline.json).
Create the database with `UTF8` encoding and the built-in `C.UTF-8` locale.
The PostgreSQL cluster must have data checksums enabled. The Compose files provision this profile.
On a self-managed server, a superuser creates a schema owner that cannot log in, two login roles
with securely set passwords, and an empty database owned by the schema owner:

```sql
CREATE ROLE claimgrind_owner NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE ROLE claimgrind_admin LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT;
CREATE ROLE claimgrind_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT;
CREATE DATABASE claimgrind OWNER claimgrind_owner TEMPLATE template0 ENCODING 'UTF8'
  LOCALE_PROVIDER builtin BUILTIN_LOCALE 'C.UTF-8';
```

Then, connected to `claimgrind` as the superuser, apply the baseline in the owner role and record
its digest in one transaction, replacing `SHA256` with the file's lowercase hexadecimal SHA-256:

```sql
REVOKE ALL ON DATABASE claimgrind FROM PUBLIC;
GRANT CONNECT ON DATABASE claimgrind TO claimgrind_runtime;
GRANT CONNECT, TEMPORARY ON DATABASE claimgrind TO claimgrind_admin;
GRANT EXECUTE ON FUNCTION pg_catalog.pg_control_system() TO claimgrind_runtime, claimgrind_admin;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
BEGIN;
SET LOCAL ROLE claimgrind_owner;
\i db/baseline.sql
INSERT INTO claimgrind.baseline_identity(identifier, script_sha256)
SELECT obj_description('claimgrind'::regnamespace, 'pg_namespace'), decode('SHA256', 'hex');
COMMIT;
```

Never grant the owner to another role, give it a password, or let it log in. Owner commands
connect as `claimgrind_admin`, which they refuse if it owns the database, is a member of the owner,
has `SUPERUSER`, `CREATEDB`, `CREATEROLE`, `REPLICATION` or `BYPASSRLS`, or is reached through
`SET ROLE`. Apply the [TLS-only access rules](../deployment/postgres-hba.conf), which require the
administration client certificate, to the ClaimGrind database and roles when managing PostgreSQL
yourself, and set `ssl_ca_file` to the administration client CA, `ssl_min_protocol_version=TLSv1.3`,
[`ssl_groups`](#key-exchange-with-the-databases) and
`log_connections=receipt,authentication,authorization`.

Every ClaimGrind login to a host other than loopback must use `SSL Mode=VerifyFull` and
`Channel Binding=Require`; anything else is refused as `UNSAFE_TRANSPORT`, and so is a server without
TLS 1.3. Channel binding binds
the SCRAM login to the TLS session, so it fails through a TLS-terminating pooler or proxy and with
any non-SCRAM method: connect ClaimGrind directly to PostgreSQL.

### Key exchange with the databases

The register's PostgreSQL and the witness must run with `ssl_groups=X25519MLKEM768`. The Compose files set
it for the databases they start; on a server of your own, the production witness among them, you set it.
It needs PostgreSQL built with OpenSSL 3.5 or later. PostgreSQL's own default has no post-quantum group,
so somebody who records the traffic today could read it with a large quantum computer later. This group
joins X25519 and ML-KEM-768, which stays as strong as X25519 alone if ML-KEM fails.

The administration service offers the databases this group alone, through the
[OpenSSL configuration](../deployment/database-clients.cnf) in the server image. `initialize`, and every
later command, therefore refuses a register or witness without it as `UNSAFE_TRANSPORT`. If you run
administration without the Compose files, set `OPENSSL_CONF=/app/database-clients.cnf` for it, and not
for the writer, which also calls your identity provider and mail server.

The writer does not check the group: it offers the hybrid one first, and a server that accepts nothing
else settles it. Run `verify` after you change a database server's TLS settings. If you list another
group beside it, a client without the hybrid one connects with classical protection only.

Every other client of these servers needs the group too, such as `psql` with OpenSSL 3.5 or later; the
pinned PostgreSQL image has one. A PostgreSQL cluster shared with other applications, or one in FIPS
mode, may not allow that: give the register a cluster of its own.

This setting protects recorded traffic between ClaimGrind and its databases. It does not cover:

- somebody who can forge a certificate: certificates and signatures are not post-quantum;
- Keycloak's own database in the evaluation stack: Keycloak has no hybrid group, so that database also
  accepts X25519. Keep an identity provider's database on a private network;
- connections to your identity provider and mail server, which use what those servers accept;
- the macOS CLI, which connects with TLS 1.2 and so without a post-quantum key exchange.

### Initialize the register

Initialize with `claimgrind-server initialize ZONE --owner-issuer URL --owner-subject SUBJECT --owner-name NAME`.
Use the exact issuer URL published by your sign-in provider. For an issuer at the bare HTTPS origin, include the trailing slash. `initialize` and `recover-owner` return a typed issuer or sign-in ID reason for invalid inputs without including the submitted values.
Supply `--owner-contact TEXT` and repeat `--owner-role ROLE` as needed. The canonical IANA business zone is fixed for the installation. PostgreSQL must provide `pg_trgm` 1.6 before provisioning/full restore; the baseline
installs it in protected `public` as the schema owner. Neither the administration nor the runtime
login receives DDL authority.

ClaimGrind issues permanent case references when cases are opened. On an existing supported
installation, `--skip-existing` returns `INITIALIZATION_SKIPPED` with its installation ID after
checking the first accepted owner operation.

Set `CLAIMGRIND_ADMIN_CONNECTION_FILE` to a private administration connection file. Initialization
checks the provisioned baseline, then records the installation settings, the ledger seal, the human
owner, authored profile and optional CASE_HANDLER, PAYMENT_RECORDER, DATA_STEWARD or AUDITOR roles in
one transaction. It runs no DDL and mints the operation ID inside that transaction. A database
provisioned but not yet initialized reports `INSTALLATION_INVALID` to every command except `initialize`. The profile
is not copied from sign-in claims. A nonempty database refuses initialization; use status after an
uncertain result. Remote database connections require verified TLS.

| Owner command | Task |
| --- | --- |
| `initialize ZONE --owner-issuer URL --owner-subject SUBJECT --owner-name NAME` | Record the zone, ledger seal and first owner atomically in the provisioned baseline. |
| `recover-owner --owner-issuer URL --owner-subject SUBJECT [--owner-name NAME] [--actor-id ID]` | Enable a person, bind the sign-in identity and grant installation Owner. See [Recover owner access](#recover-owner-access). |
| `end-access --actor-id ID`, or `end-access --issuer URL --subject SUBJECT` | End the access a person has obtained so far. See [End a person's access from the host](#end-a-persons-access-from-the-host). |
| `head` | Emit a reusable checkpoint with installation, operation prefix/hash and expiry frontier. |
| `status` | Read identity, formats, zone, policy, head, maintenance, recovery publication generation and counts. |
| `maintenance acquire GENERATION PAUSE_ID` | Serialize with earlier writes and pause register writes. |
| `maintenance resume GENERATION PAUSE_ID` | End the current pause after inspecting status. |
| `maintenance takeover GENERATION PAUSE_ID NEW_PAUSE_ID` | Replace the exact current pause handle. See [Register-write maintenance](#register-write-maintenance). |
| `verify [--checkpoint FILE]` | Check retained history, projections and optionally a trusted checkpoint. |
| `rebuild --checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID` | Check projections under a maintenance fence and rebuild when they diverge. |
| `repair-attachment --checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID --case-id ID --blob-id ID --payload-file FILE` | Restore the exact retained bytes for an authenticated accepting blob during maintenance. |
| `admit-restored-installation --checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID` | Prepare and admit a separately fenced restore generation. See [Backups and restore](#backups-and-restore). |
| `rotate-encryption-generation --pause-generation GENERATION --pause-id PAUSE_ID` | Activate new cursor and durable encryption keys under the current maintenance handle. Restart all runtime processes before resuming service. |
| `rotate-master-key --new-key-file FILE` | Rewrap the installation data key under a replacement master key. See [Data-at-rest keys](#data-at-rest-keys). |

## Recover owner access

Use the administration connection and run:

```sh
claimgrind-server recover-owner --owner-issuer URL --owner-subject SUBJECT --owner-name "OWNER NAME"
```

Supply a name when creating a new person. Use `--actor-id ID` to recover a specific person
and bind the supplied sign-in identity if it changed. Recovery enables the person and grants
installation Owner while keeping their other grants. The same command can be repeated safely.
When the target already has the requested identity and an enabled Owner grant, the result is
unchanged and the ledger does not advance. The installation must already have a person. Recovery
works during maintenance. Initialization and recovery are recorded as by the
installation operator. If someone else may hold the owner's tokens, first
[end their sessions at the provider](#ending-a-persons-access).

## End a person's access from the host

When someone else may hold a person's session or tokens, first
[end their sessions at the provider](#ending-a-persons-access). A session that is still open there
hands out new tokens. Then use the administration connection and run:

```sh
claimgrind-server end-access --actor-id ID
```

- It ends every browser session and refuses every access token that the person has obtained so far.
  They can sign in again at once if their account is enabled.
- It changes neither their roles nor whether the account is enabled, so it suits a disabled account
  and the only Owner too.
- `--issuer URL --subject SUBJECT` selects the human account that has this sign-in identity now. An
  earlier identity selects nobody. Use `--actor-id` for a service account.
- Each run is recorded as by the installation operator, also when nobody was signed in. It works
  during maintenance.

## Replies and faults of the host commands

Help and version are offline. Use `claimgrind-server version --json` for compiled release identity. Owner failures use a separate bounded envelope,
with `kind: "OPERATOR_FAULT"` and a `fault` code. Local configuration faults also identify the
setting and give guidance in `configuration`. The output contains no submitted values, paths,
connection strings or provider messages. A malformed command returns structured usage with exit 64,
which names the option or operand at fault; text that no command declares is not repeated either.
A well-formed command whose owner, time zone, key or checkpoint value is refused answers with the fault
of that value and exit 2.
Options may stand in any order. An application Owner alone grants no case access.

Administration registers SIGINT/SIGTERM handling before database I/O on Unix and console cancellation
on supported platforms. A command started with SIGINT ignored, as a non-interactive shell starts a
background job, keeps ignoring it, as POSIX programs do; stop such a command with SIGTERM. A
cancelled command answers within half a second, whatever the database or the
network does. If the work has not ended by then, the process answers and exits, and the database rolls
back the open transaction: the answer is `CANCELLED`, with exit 130, when the command sent no COMMIT and
`OUTCOME_UNKNOWN` when it did. Some commands commit more than once, such as `initialize` with a witness.
From the first COMMIT on, a cancellation, `UNAVAILABLE` or `INTERNAL_FAILURE` also becomes
`OUTCOME_UNKNOWN`; a fault that names its cause keeps its name. A lock or statement timeout that ends a wait after cancellation was
requested counts as that cancellation. Cancellation known before COMMIT is definite; lost confirmation after
COMMIT dispatch remains `OUTCOME_UNKNOWN`. Confirmed commit success survives later cancellation or
cleanup faults when the command finishes within that bound. Inspect status/checkpoint evidence before another uncertain
administrative change. SIGKILL, power loss and forced termination cannot guarantee graceful cleanup or
an output reply. Stdout remains one JSON reply; storage diagnostics use stderr.


| Fault | Operator action |
| --- | --- |
| `CONNECTION_FILE_REQUIRED`, `CONNECTION_FILE_REFUSED`, `CONNECTION_FILE_INVALID` | Set `CLAIMGRIND_ADMIN_CONNECTION_FILE` to an absolute private file containing a nonempty UTF-8 connection string; check permissions. |
| `CONNECTION_INVALID`, `CONNECTION_REJECTED` | Check connection syntax, credentials and the server's access rules. |
| `UNSAFE_TRANSPORT` | For a remote host, use `SSL Mode=VerifyFull;Channel Binding=Require`. Otherwise the register or the witness refused TLS, or its certificate was refused: check its name, its CA, `ssl_min_protocol_version=TLSv1.3` and [`ssl_groups=X25519MLKEM768`](#key-exchange-with-the-databases). The server's log names a missing group as `no suitable key share`. Web startup reports `RUNTIME_INVALID_TRANSPORT`. |
| `PERMISSION_DENIED` | Use the dedicated `claimgrind_admin` login directly. It must not own the database, belong to the owner or hold elevated attributes. |
| `TIME_ZONE_INVALID`, `INITIAL_OWNER_INVALID` | Check the canonical IANA zone, and the owner's name and contact. |
| `INVOCATION_INVALID` | Set `CLAIMGRIND_RESTORE_TRANSITION` to the restore transition's UUID. |
| `ALREADY_INITIALIZED` | Inspect status; initialization does not adopt or upgrade an existing schema. |
| `UNSUPPORTED_DATABASE` | Use UTF8 encoding, the built-in C.UTF-8 locale, and a cluster with data checksums enabled. A register with a recovery witness also needs `fsync=on`. The owner command exits with code 2. Web startup reports `RUNTIME_UNSUPPORTED_DATABASE`. |
| `UNSUPPORTED_SERVER`, `SCHEMA_MISMATCH`, `FORMAT_MISMATCH`, `INSTALLATION_INVALID` | Check the supported PostgreSQL version and the register's compatibility with the build. Format changes require a fresh installation. |
| `WITNESS_MISMATCH` | Use the independent witness admitted for this register and compatible with the build. |
| `ENCRYPTION_BUDGET_EXHAUSTED` | The active encryption generation has no room left. Pause the register and run `rotate-encryption-generation`. |
| `CHECKPOINT_FILE_REFUSED`, `CHECKPOINT_INVALID` | Check the absolute private path, permissions and closed checkpoint JSON. |
| `MAINTENANCE_REQUIRED` | Isolate traffic as required and enter register maintenance. |
| `INTEGRITY_FAILURE`, `HEAD_MISMATCH` | Keep traffic isolated and investigate accepted history and independent checkpoints. |
| `UNAVAILABLE`, `CANCELLED`, `INTERNAL_FAILURE` | Inspect provider availability or sanitized diagnostics; preserve any earlier uncertain outcome. |

Unknown commit remains `OUTCOME_UNKNOWN` with exit 4. Failed output after confirmed mutation also
returns exit 4; inspect state before retrying. Cleanup failures are captured separately and cannot
replace a confirmed result or the primary failure. Run `claimgrind-server help exit-codes` for exit meanings. Missing or refused administration
connection files, missing or invalid data key files, and missing or invalid ledger key files exit 78.

## Register-write maintenance

Read the inactive generation from `status` before acquiring a pause and supply a fresh nonzero UUID.
Retain the returned generation and pause ID for resume, takeover, rebuild and restore admission.
`maintenance takeover GENERATION PAUSE_ID NEW_PAUSE_ID` compares the exact current handle.
Successful changes advance the generation; an exact active acquisition can be retried. A released
acquisition and an old resume are stale and have no effect. There is no expiry or automatic resume
on process exit. After an uncertain acknowledgement, inspect current status; it does not establish
historical command execution. Rebuild and restore check the expected handle after acquiring the
ledger serialization lock. The handle does not prove that external traffic is isolated.

Use database-owner credentials to pause register writes before a repair:

```sh
claimgrind-server status
claimgrind-server maintenance acquire EXPECTED_GENERATION PAUSE_ID
claimgrind-server verify --checkpoint /PRIVATE/checkpoint.json
# Rebuild only when authoritative history is sound and projections diverge:
claimgrind-server rebuild --checkpoint /PRIVATE/checkpoint.json --pause-generation PAUSE_GENERATION --pause-id PAUSE_ID
claimgrind-server verify --checkpoint /PRIVATE/checkpoint.json
claimgrind-server status
claimgrind-server maintenance resume PAUSE_GENERATION PAUSE_ID
```

Only acquisition of the same currently active pause is retryable without changing generation. A
repeated resume or takeover with an old handle conflicts, including after a lost acknowledgement.
Inspect fresh status before deciding on another command; current state is not historical proof that
your earlier command executed. Neither process exit nor elapsed time releases a pause. Rebuild
preserves history, replaces projections atomically, reports prior divergence and leaves the pause
active. A queued rebuild or restore admission must still own the exact handle after acquiring the
common ledger head lock; it never substitutes the current operator's handle.

Maintenance pauses case, work, reminder, note and people changes. Authorized reads, authentication,
accepted-operation replay and final absence checks continue; every request's person is verified
against accepted history first. While a pause is held, the administration login may rewrite people
projections, as rebuild and restore do; outside a pause it changes a person only together with an
operator operation for that person. Resuming checks every person against accepted history and
stays paused with `INTEGRITY_FAILURE` while one differs. It is not an all-host drain. For quiescence,
remove new traffic and gracefully stop every host; inspect process exit and outstanding database work.
Keep traffic isolated after an uncertain owner procedure.

Every host cleans expired sessions and access requests in bounded batches every ten minutes with up to
one minute of jitter. Hosts may clean concurrently; locked rows are skipped and expiry is rechecked.
No manual prune command is required. See [housekeeping](../src/ClaimGrind.Application/Storage/Housekeeping.fs)
and the [host service](../src/ClaimGrind.Server/HousekeepingService.fs) for the enforced limits and scheduling.

## Ledger signing key

Every accepted ledger entry carries an ECDSA P-256 signature of its entry hash. Initialization pins
the public half of the key in the installation, and storage refuses an append unless it carries a
seal derived from the same private key. A database credential alone therefore cannot add accepted
history, and an entry altered in place without the key fails every read and `verify` with
`SIGNATURE`.

The signature and seal also cover the database login that appends the entry, and each entry records
it: the runtime login for application operations, the administration login for operator
operations. Storage refuses an append through any other login, and an entry that records another
login fails every read and `verify` with `LEDGER_ATTRIBUTION`; treat it like `SIGNATURE`.

Set `CLAIMGRIND_LEDGER_KEY_FILE` for the writer to the absolute path of the private key file. Administration
reads it only for `initialize`, `recover-owner` and `end-access`, which append to the ledger; other owner commands
run without it. The writer refuses to start with `RUNTIME_LEDGER_KEY_MISMATCH`, and administration with
`LEDGER_KEY_MISMATCH`, when the file holds a key other than the pinned one. The local configuration
command generates `ledger.key` with mode 0600, and both Compose templates mount it read-only.

Back up the ledger key separately from database backups, like the master key. An installation
cannot accept new history without the key it pinned; there is no rotation. The writer holds this
key in memory and the front never does, so a compromised writer exposes it and a compromised front
does not; see [SECURITY.md](../SECURITY.md).

## Data-at-rest keys

Each fresh installation creates a random 256-bit data key during initialization. The database
keeps its wrapped form. Set `CLAIMGRIND_DATA_KEY_FILE` for the writer and administration to the
absolute path of the same private 32-byte master key file. The local configuration command
generates `data.key` with mode 0600, and both Compose templates mount it read-only. The writer and
administration report a typed key fault when they cannot admit the file or unwrap the data key.
The wrapped data key also authenticates the pinned ledger public key, so `DATA_KEY_INVALID` (or
`RUNTIME_DATA_KEY_INVALID` at writer startup) with the correct master key means the stored wrap or the
pinned key was changed: treat it as tampering and restore from a trusted backup.

Back up the master key separately from database backups and WAL. Losing every copy of the
master key makes the encrypted attachment bytes and private ledger details unrecoverable.
Keep the key that matches each retained database recovery point, including recovery points
from before a rotation.

Attachment payloads and private ledger compartments use AES-256-GCM with fresh random
96-bit IVs. The compartment salt is encrypted too. Attachment duplicate lookup uses HMAC-SHA-256. Case snapshots, search text, notes and parties remain readable in
the projections to support search. Live erasure clears the covered records in the current
database. Existing backups, WAL, exports and copies keep the data they already hold.

Count all encryptions under a data key across its lifetime, including salts and all hosts
that use the key. [NIST SP 800-38D §8.3](https://csrc.nist.gov/pubs/sp/800/38/d/final)
sets an upper bound of 2³² invocations for random IVs. Master-key rotation rewraps the
installation data key. A fresh installation creates a different data key.

To rotate the master key, prepare a new private 32-byte file and run the owner command with
the current key still named by `CLAIMGRIND_DATA_KEY_FILE`.

```sh
claimgrind-server rotate-master-key --new-key-file /private/claimgrind/replacement.key
```

After `MASTER_KEY_ROTATED`, configure the writer and administration to use the replacement
file before their next start. Verify the installation with the replacement key. Keep the
previous key separately for older recovery points. If the rotation result is unconfirmed,
check which key authenticates the current installation before issuing another change.

## Access review and sessions

For a Keycloak realm with the ClaimGrind theme installed, set the realm's login theme to
`claimgrind` so both the web and native CLI clients use it.


Use [Accounts and access](people-and-access.md) for account, profile and role tasks. An Owner manages
access; an Auditor with that role for all cases can review it. Inspect each account's grant pages through
the final continuation: row summaries do not list every assignment.

`claimgrind people history --actor-id ID` filters the account whose access changed, rather than the
executor. Every page rechecks current rights. Case erasure does not erase grants or access history.
Review the exact sign-in identity, role and scope before recording access. Selecting a different person
does not rewrite a prepared request; starting their change requires explicit discard consent.

Retain at least one enabled human owner. Service accounts cannot receive Owner or Data steward.
Manage IdP membership separately from ClaimGrind grants. Confidential service clients must use client
credentials with user flows disabled. List the exact allowed machine client IDs in
`CLAIMGRIND_OIDC_SERVICE_CLIENT_IDS` (comma-separated). Public human CLI clients use authorization
code with S256 PKCE and service accounts disabled. The Web client uses confidential authorization
code with S256 PKCE. Restrict mapper configuration and token grants to trusted issuer operators.

If you run your own Keycloak, use 26.8.4 or later. Earlier versions let a person who has only entered
the password pass over what the provider still asks of them, such as setting up a second factor or
replacing the password, and still sign in
([CVE-2026-133221](https://github.com/keycloak/keycloak/issues/55375)).

Configure the provider to ask for credentials at every ClaimGrind sign-in, for the Web and the CLI
client alike. ClaimGrind requests this with `prompt=login` and `max_age=0`. The Web server also
refuses a sign-in whose `auth_time` is earlier than its start, less the two-second clock allowance. It
cannot judge a CLI token that way, because it cannot tell when that sign-in began, so for the CLI
only the provider's own configuration enforces it. In Keycloak:

1. Under **Authentication**, duplicate the realm's browser flow and set its **Cookie** step to
   **Disabled**. Keep its password and second-factor steps.
2. In each ClaimGrind client's **Advanced** tab, choose the duplicate as the **Browser flow** override.
3. If the flow passes people to another identity provider, have that provider ask for credentials too.
4. In each ClaimGrind client's **Client scopes** tab, remove `offline_access`. Offline tokens issued
   earlier then stop refreshing.
5. Under **Realm settings**, **Sessions**, set **SSO Session Max** to 8 hours or less. If the realm
   uses **Remember Me**, limit its session maximum too.

With another provider, do not let the Web or CLI client obtain offline tokens, or refresh tokens that
outlive the person's session there, and end that session within 8 hours. ClaimGrind asks only for the
`openid` scope.

To check the first three steps, sign in, then open the CLI client's authorization address in the
same browser without `prompt` or `max_age`: the login form must appear. With a provider that cannot
enforce this, anyone using a browser that is still signed in at the provider can obtain a CLI token
without credentials. Shorten the provider's session there, and have people sign out of the provider
when they finish.

ClaimGrind honours a sign-in for 8 hours, in a browser and for a CLI token alike, counted from the
`auth_time` that the provider states. This limit is fixed. A later request is refused with
`SIGN_IN_REQUIRED` before it changes anything. In a CLI shell or batch that command is reported as
not sent, with exit code 2, and the next one opens the sign-in. Tokens of service clients carry no
sign-in and are not limited this way.

What the provider does decides how long a refresh token can keep up. In Keycloak, refreshing a token
does not move its `auth_time`. **A new sign-in in the same browser does, for every earlier token of
that provider session, offline tokens included.** The provider's session maximum, 10 hours by
Keycloak's default, is therefore the outer limit for a CLI token. An offline token outlives that
session, and ClaimGrind refuses it 8 hours after the last sign-in in that session. With the session
maximum at 8 hours, those hours run from the first sign-in in that browser, so a CLI sign-in made
late in them ends sooner.

### Second factors

ClaimGrind opens only for a person whose sign-in proved a passkey or a second factor. It asks the
provider for that proof in the `amr` claim of the ID token (Web) and of the access token (CLI).
`CLAIMGRIND_OIDC_ACCEPTED_AMR` lists the values that count, separated by commas:

- One value that the token states and the list contains is enough. Upper and lower case differ.
  ClaimGrind does not read `acr`. It takes a claim that is one text instead of a list as a list of one.
- The writer refuses to start without the setting, or with an empty or repeated value. It also
  refuses values that by [RFC 8176](https://www.rfc-editor.org/rfc/rfc8176) prove no second factor:
  `pwd`, `pin`, `kba`, `user`, `geo`, `rba`, `wia`, `face`, `fpt`, `iris`, `retina` and `vbm`. The
  startup code is then `OIDC_METHOD_INSUFFICIENT`. Have the provider state the factor itself, such as
  `hwk` or `swk` for a passkey, `sc` for a smart card or `otp` for an authenticator code.
- `sms` and `tel` are allowed, but whoever takes over a telephone number gets those codes. Avoid them.
- Changing the list ends every browser session that was opened under another one, at its next
  request. The order of the values does not matter.
- Service accounts have no second factor and are not affected.

Anyone else who signs in is told only that a second factor is required, and can sign out. The answer
is the same whether the person is registered, disabled or unknown, and nobody can request access with
such a sign-in. Whoever has just set up a passkey or an authenticator app signs in once more with it.

With your own provider, have it state the methods in both tokens, and keep them in refreshed access
tokens. In Keycloak, give each step of the sign-in flow an **Authenticator Reference** and a
**Authenticator Reference Max Age** of 28800 seconds, and add the **Authentication Method Reference
(AMR)** mapper to both clients. Keycloak drops a method once its age passes that maximum, and the
default is no time at all.

In the evaluation realm, and as a recommendation for your own:

- **Everyone signs in with a passkey, or with a password and an authenticator code.** Someone who has
  only a password is refused, not asked to set up a factor, because a stolen password would then be
  enough. The provider's own account page asks for the same.
- **Prefer passkeys.** An authenticator code can be typed into a false page that passes it on at once.
  A passkey works only at the provider's address, so decide on that address before people register
  passkeys: they are lost when it changes.
- **A synced passkey is as safe as the account that syncs it.** Whoever takes over a person's Apple or
  Google account or password manager may get the passkey and so sign in as that person. The evaluation
  realm accepts synced passkeys. A security key keeps its passkey on the device.
- **A passkey does not protect someone who also keeps an authenticator code.** The attacker chooses which
  one to ask for on a false page.
- **Have two factors on different devices**, best two passkeys, under **Signing in** at
  `/realms/REALM/account`, and have a second Owner. Then one lost device locks nobody out and does not
  need the operator.
- **The account page has ClaimGrind's texts in the evaluation stack**, in all nine languages. Keycloak fixes
  the title of its browser tab, the line it shows while loading and a few names that only a screen reader
  says, such as that of a close button; these stay English.
- **The account page can remove a factor.** In the evaluation realm, opening that page asks for a sign-in
  every time, and so does removing a factor on a page that is already open. A realm of your own in which
  only ClaimGrind's clients use a flow without the **Cookie** step opens the page for whoever is at a
  signed-in browser, as long as the provider's session lasts. Use such a flow for the whole realm, or have
  people sign out of the provider when they finish. The provider
  [records](#what-the-provider-records) a removed factor.
- **An authenticator code works once**, during its own 30 seconds and the 30 before and after them, so
  a code that changes while someone types it still counts. In your own Keycloak realm, set the **Look
  around window** of the OTP policy to 1; without it, an imported realm allows no difference at all.
- **Wrong passwords or codes lock an account for a while**, for a minute after ten and then for
  longer. That slows down guessing and does not end it. A stranger who knows a user name can so keep
  out someone who has only a password and an authenticator app. A passkey still works during a
  lockout. The sign-in page does not say that an account is locked, because that would tell a
  stranger that it exists; the provider's events do. [Resetting the
  sign-in](#reset-a-persons-sign-in) ends a lockout. At your own Keycloak, so does **Unlock** on the
  user's page in the administration console, which the evaluation stack does not have.

### Approvals

A change to someone's access, a case erasure and every other change that cannot be undone needs an
approval: the person signs in again, with a second factor, for that one request. An approval counts
for five minutes after its sign-in, for the person who gave it, and for exactly the request it was
given for. So whoever holds only a stolen session or access token cannot make such a change.

A person who reads the [disclosure trail](#disclosure-trail) needs an approval too, for one choice of
filters. It lets them turn the pages for 30 minutes from its sign-in; then they approve again and go on
at the same place. A service account is not asked.

Approvals have clients of their own at the provider, so that its page can say what the sign-in is
for. With your own provider, create both:

- `CLAIMGRIND_OIDC_CLI_APPROVAL_CLIENT_ID` names the one for the command line: a public client with the
  same redirect address as the CLI client.
- `CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_ID` names the one for the Web app: a confidential client with a
  secret of its own in `writer/approval-client.secret`. Its redirect address is the web origin plus the
  approval callback in the [host authentication paths](../deployment/host-auth-routes.json).

Both need these properties:

- Authorization code with S256 PKCE.
- The same sign-in flow and method mapper as the other clients. It must ask for credentials every
  time, and state only the methods of the sign-in it just asked for.
- No `claimgrind_principal` and no ClaimGrind API audience, so that its tokens open nothing.
- No refresh tokens and no `offline_access`.

The provider returns the ID token with the `nonce` of the request, as OpenID Connect
requires. Have your sign-in page tell people that they are approving an action, as the evaluation
realm's does. It cannot say which one. The CLI needs its client in its
[profile](integrating.md#cli-configuration).

While the provider is down, nobody can approve anything, so disabling someone is not possible either.
You can still [end their access](#end-a-persons-access-from-the-host); disable their account at the
provider before it comes back, or in ClaimGrind once it has.

### Reset a person's sign-in

On an evaluation stack, use this for someone new, for someone who lost every passkey and
authenticator, and when a sign-in is in the wrong hands. It also brings back the only Owner. Run it
from the source checkout with the stack running:

```bash
node deployment/reset-sign-in.mjs CONFIG USERNAME
```

- It disables the account at the provider, removes its password and every factor, ends its sessions
  there and then its [access to ClaimGrind](#end-a-persons-access-from-the-host). It then enables the
  account with a temporary password and a one-time code. If it is interrupted, the account stays
  disabled; run it again.
- It first checks that the realm still asks everyone for what the [evaluation
  realm](../deployment/identity-realm.mjs) declares, and has not loosened the limits on
  authenticator codes, on wrong passwords and codes or on the addresses where passkeys work. The
  realm must also let nobody register or reset their password without you. If someone changed any
  of that, it names the difference and changes nothing. A stricter choice, such as fewer attempts
  or a longer wait, is fine.
- It works through a temporary administration client in Keycloak's `master` realm, `claimgrind-setup-`
  and eight characters. It prints that name first and its removal at the end. The next run removes a
  client that an interrupted one left, so run it once at a time.
- It prints the name of a private file that holds the password and the code. Hand that file over
  protected, and delete it. **Neither expires until it is used.** To cancel them, run the command with
  `--withdraw`, which also disables the account.
- The person signs in with both, sets a new password and registers a passkey, or an authenticator app
  if you add `--authenticator-app`. ClaimGrind does not accept the one-time code as a second factor:
  it opens when they sign in again with what they set up.
- **Set up the factor in one go.** The one-time code is used up as soon as it is entered. Whoever
  closes the page after that and before the passkey or authenticator app is set up cannot sign in any
  more: the provider answers the password with "You cannot sign in: a credential must be set up
  first". Run the command again and hand over the new file.
- `--create` adds the account if the provider has none of that name. The provider asks the person for
  their email address and name at the first sign-in. Then
  [add the person](people-and-access.md#add-a-person) in ClaimGrind.
- It changes no role and enables nobody in ClaimGrind.

Make sure that you hand it to the right person: whoever holds the file becomes them. With your own
provider, follow the same order: close the account, remove its factors, end its sessions, run
`end-access`, and only then let the person enrol again.

### Ending a person's access

Do these in this order, at the provider first. A session that is still open there can make old tokens
valid again at the person's next sign-in, even after their ClaimGrind account was disabled and enabled.

1. End their sessions at the provider. In Keycloak the person uses **Sign out all devices** under
   **Device activity** at `/realms/REALM/account`, which also ends offline tokens. The page shows that
   button only when more than one session is open. An administrator who signs one user out ends the
   sessions but not the offline tokens, which step 4 above stops.
2. End their access to ClaimGrind. A provider that [reports sign-outs](#sign-outs-at-the-provider)
   usually ends their browser sessions with step 1, but not for certain, and never their CLI access
   tokens. Disable the account and enable it again, or
   [end their access from the host](#end-a-persons-access-from-the-host), which
   also works for the last enabled Owner and leaves a disabled account disabled.

Either way, access tokens issued before step 2 are refused from then on.

### Sign-outs at the provider

When someone signs out at the identity provider, or its administrator signs them out, the provider
can tell ClaimGrind, which then ends the browser sessions that came from that sign-in. An open page
asks for a new sign-in at its next request. The evaluation stack is set up for this.

**This is a convenience, not the way to cut someone off.** For someone who must lose access now,
disable their ClaimGrind account or [end their access from the host](#end-a-persons-access-from-the-host).
Keycloak 26.8.4 sends nothing when:

- an administrator disables or deletes the account, or resets its password;
- an administrator signs out everyone in the realm at once;
- a session at the provider reaches its maximum age;
- the session is an offline one.

It also sends each message only once. If ClaimGrind cannot be reached or answers with an error, the
message is lost, and Keycloak logs `KC-SERVICES0057: Logout for client 'claimgrind-web' failed`. The
browser session then lasts until its [normal limits](#token-profile-and-clock).

A message signed with a key that ClaimGrind does not know waits, for at most 14 seconds, until the
provider has been asked for its keys again, which happens at most every 2 seconds. Keycloak gives up
after 5 seconds and logs the failure, but the message still counts if its key is then found. At most
eight messages wait like this. While they do, another one with an unknown key gets HTTP 429 at once and
is lost; messages with a known key are not affected. If the provider does not answer, the reply is HTTP
503, and the [request log](#monitoring) names the provider, not the message.

**CLI access tokens are not ended.** The CLI cannot renew one after the sign-out, but one already
issued works until it expires. The provider's setting decides how long that takes; Keycloak's
default is 5 minutes. For immediate effect, use `end-access`.

Which sessions end depends on what the message names:

| The message names | These browser sessions end |
|---|---|
| A session, with or without the person | Those from that session at the provider |
| Only the person | All of that person's |

- If the ID token of a sign-in had no `sid`, only a message that names the person alone ends that
  browser session.
- A message also refuses the sign-ins under way that it names, so a sign-in cannot complete after
  the provider ended its session. The person signs in again.
- A message that names only the person can also end a newer session if it arrives late or twice.

With your own provider, set this on the Web client, and on no other client:

- the back-channel logout address: the web origin plus the `providerSignOut` path in the
  [host authentication paths](../deployment/host-auth-routes.json);
- in Keycloak, **Backchannel logout session required**, so that each message names its session.

The provider must reach that address over HTTPS and trust its certificate. In Keycloak, add a private
CA with `--truststore-paths`. If a proxy stands in front of ClaimGrind, let it admit only the
provider to this path: many messages at once can keep out a genuine one.

ClaimGrind follows OpenID Connect Back-Channel Logout 1.0 and requires of each message:

- a form POST with one `logout_token`, at most 16 KB in all;
- the header type `logout+jwt`, which the standard only recommends;
- a signature with one of the provider's published keys and an algorithm that is accepted for ID tokens;
- `iss` as configured, and the Web client's ID as the only `aud`;
- `iat` at most 5 minutes old, and an `exp` that has not passed; clocks may differ by a minute;
- the `events` member for back-channel logout, a `jti` and no `nonce`;
- `sid`, `sub` or both.

It answers 200 also when no session matched, and never says why it refused a message; the
[security events](#continuous-verification) do.

### What the provider records

ClaimGrind records no sign-in: who signed in, from where and with which factor is known only to the
provider. The evaluation stack has Keycloak keep these events for 90 days in the identity database:

- successful sign-ins and sign-outs;
- a password, authenticator app or passkey that was added, changed or removed;
- a temporary lockout after repeated wrong passwords or codes;
- every change that an operator makes through Keycloak's administration interface, without the
  values.

To list them, oldest first and in UTC, run this from the source checkout with the stack running:

```bash
node deployment/list-identity-events.mjs CONFIG --user NAME --since 2026-12-01
```

Leave out `--user` for everyone. `--until` sets an end. The newest 200 matching events are listed,
or up to 10,000 with `--limit`, and the command says when older ones were left out. It also says
when the provider's recording is off, which is not the same as finding nothing. It reads the
identity database in a session that PostgreSQL keeps from writing. The provider does not record that
someone read the events. The command knows the tables of the Keycloak release in this checkout and
refuses others.

What to know before you rely on them:

- **Personal data.** An event holds the user name, the person's number at the provider, a network
  address, the session, the factor and the label the person gave a passkey. Deleting an account at
  the provider does not delete its events. Backups of the identity database keep them for as long as
  the backup exists. Whoever administers the provider or its database can read them.
- **The address** is the one that Keycloak sees. With Docker on a desktop, or behind a proxy that
  Keycloak is not set up for, that is a gateway's address for everyone.
- **They prove nothing against the operator**, who can delete events or switch the recording off.
- **Failed sign-ins are not kept.** They need no account, so anyone could fill the database with
  them. Keycloak writes each to its log, which holds 50 MB before it drops the oldest lines. Trying
  one password against many accounts locks none of them, so only the log shows it. To notice that,
  forward the log.
- **Size.** An event takes about 1 KB. Someone who has an account can add events without limit by
  signing in again and again, about 86 MB a day at one sign-in a second; the events name them.
  Someone without an account can cause at most one lockout a minute for each account whose name they
  know, about 130 MB in 90 days.

With your own provider, decide what it records and for how long. In Keycloak, sign-in events and
operator (admin) events are switched on separately under **Realm settings**, **Events**, and each
has an expiry of its own. Leave `LOGIN_ERROR` out of the saved types unless you limit who can reach
the provider.

### Token profile and clock

This build admits the Keycloak token profile. Set the API audience on CLI and service access tokens.
Set the signed access-token claim `claimgrind_principal` to `human` on the CLI client and to `service`
on each allowed machine client. Use a provider-owned constant mapper. Access tokens carry
`typ=Bearer`, `azp`, and integer Unix-second `iat`. If present, `client_id` must match `azp`.
The human CLI token additionally carries integer `auth_time` and immutable `sub`. The Web ID token
carries `typ=ID`, `sub`, `iat` and `auth_time`, and should carry `sid`, by which a
[sign-out at the provider](#sign-outs-at-the-provider) finds the browser session. Enable failed-login throttling or temporary lockout
at the identity provider. Restrict client scope and role mappings to those ClaimGrind needs; do not
allow full scope. See the [evaluation realm](../deployment/identity-realm.mjs).

Synchronize the issuer, ClaimGrind hosts, register database and witness before serving protected
traffic or admitting a restore. The [freshness comparison](../src/ClaimGrind.Application/RuntimeContracts.fs)
accounts for whole-second provider timestamps and a maximum possible two-second issuer clock lead.
A human must authenticate after the cut and receive a token issued after it. A refreshed token that
states an earlier authentication time does not qualify. After a restore, sign out all sessions at the
provider too, so that a new sign-in cannot renew tokens from before the cut. Disablement, re-enablement, rebinding and
owner recovery retire protected sessions and bearer evidence for that actor. A restore adds a
register-wide floor recorded by the independent witness and retires browser tickets and pending flows.

A sign-in during the clock allowance immediately after re-enable or restore can still require a
fresh identity-provider credential. Context can provide the first UTC time to retry. Wait until
then and start sign-in again.

Keep the shared key ring protected with mode 0700 and retain keys needed by live sessions and backups.
The writer encrypts every key it stores under a key derived from the installation data key, so a
copied ring is unreadable without that key; it refuses to start with `KEY_RING_UNPROTECTED` when the
directory holds a key it did not encrypt, such as a ring from an earlier version, and while running it
ignores such a key and logs a `keyRingElementIgnored` event on standard error. Empty the directory to continue; browsers then
sign in again. For an external key service, encrypt the volume or mount the
directory from storage that service protects.
Hosts sharing the database, key ring and application identity can share sessions. Logout takes effect
across hosts, though previously admitted work may finish. Session deadlines survive restart. Storage
or key failures close authentication; inspect sanitized diagnostics.

A browser session ends 30 minutes after the person last did something in it, and 8 hours after `auth_time`
at the latest. A key, a click, a touch or a turn of the mouse wheel counts, in any tab that uses the session,
and so does an approval completed in its own window. What the page does by itself does not, nor does moving the
pointer alone. Each request states in `ClaimGrind-Activity` how many milliseconds ago the person did something, and
a request that states nothing, or nothing valid, does not extend the session. While a page is in front, the writer
hears of input within about 12 seconds; input just before a page is hidden can go unreported. Before either end the
page [says so](web-ui.md#when-a-session-ends).

A proxy of your own in front must pass `ClaimGrind-Activity`, and `ClaimGrind-Session-End` in the answer. Without the
first, every session ends 30 minutes after its sign-in; without the second, no page can say so before.

To change the limits, set `CLAIMGRIND_WEB_SESSION_IDLE_MINUTES` for the writer to 2 to 30 minutes and
`CLAIMGRIND_WEB_SESSION_ABSOLUTE_MINUTES` to at most 480, and no less than the idle limit.

The idle limit protects a screen that its person has left. **It does not stop a client that lies**: the writer
takes the stated time as it comes, so an altered page, or someone with a stolen session cookie, can keep the
session until the 8-hour limit.

A [sign-out at the identity provider](#sign-outs-at-the-provider) can end it sooner. Disabling an account
there does not, so its ClaimGrind browser sessions stay usable until those limits. To cut them off at
once, use the session-ending actions below.

One person can have 20 browser sessions at a time. The next sign-in ends the one that was used
longest ago; other people's sessions are not affected. Sessions that can do nothing yet, because the
person has no role or signed in without an accepted second factor, count separately: there can be 20 of
those too, and one kind never ends the other.

The database keeps only a SHA-256 digest of each browser's session key, and each stored ticket is
sealed to its own row: its key digest, person, credential and deadlines. A ticket copied to another
row does not open. The runtime login creates, extends and ends sessions only through database
functions that never move activity into the future and never recreate an ended session.

**End my ClaimGrind browser sessions** in Settings or on the access screen deletes every stored
browser ticket for the current account and its reserved sign-in identities. A verified requester
without a current binding can end tickets only for their own principal. An Owner can use
**End this account’s ClaimGrind browser sessions** for the selected account. Core rechecks
ManageAccess against the locked action state, including on retries. Both actions are limited to ClaimGrind browser tickets.
Identity-provider sessions, credentials and independent bearer tokens remain valid, and neither
action creates a ledger operation. A confirmed termination of your own browser sessions clears
the draft in the initiating tab and shows the ended-session screen. Its sign-in link opens a new tab.

Confirmed counts report deleted stored tickets, including expired ones that had not yet been
pruned. The cut commits with deletion and its recoverable count. Use settlement-only mode with
the original ID and selection to recover an unconfirmed result within the request window. Web
offers this as **Resume unconfirmed termination** and keeps the request identity in the same tab
across reload and sign-in. Choose a new termination explicitly to end newer sessions.
All termination modes require the intended register UUID. A new register refuses requests prepared
against the previous one. The browser compares a locally committed flow-start order to the cut, including for callbacks that
arrive late. These actions have no `operation.get` recovery record. Retirement confirmation uses
the same action-time authority and lock order. It commits a monotonic request cutoff and prunes
older result records without issuing a cut or changing browser flows and tickets. Requester context
reads the committed cutoff without modifying it. A clock observation on its own can put a request
outside the current window, while a cutoff strictly after issuance permanently retires that ID.

Ordinary Sign out deletes the current browser ticket first. When validated provider metadata
and the session's provider hint are available, the browser continues to provider sign-out.
Complete any confirmation the provider presents. During an outage ClaimGrind confirms local sign-out
and reports that provider sign-out could not proceed. Session-ending actions leave independent bearer
tokens and the ledger untouched.

The configured issuer and TLS policy govern one refreshed discovery and signing-key cache. The
HTTPS listener and local readiness can come up while discovery is unavailable. Existing local
sessions continue under their normal limits. Check identity-dependent access separately with
`claimgrind-server probe identity` in the writer, which reports `IDENTITY_UNAVAILABLE` for
temporary unavailability or invalid trust. A new login or bearer request requiring unavailable
trust fails closed. Discovery and signing keys refresh without restarting the host.

Ticket rows are indexed by canonical principal kind, issuer and subject. This identity comes from
validated sign-in evidence. Retrieval checks the decrypted ticket against this index. Renewal checks both the index and
previous protected ticket under its row lock, updates only an existing row and preserves its original
deadlines. Runtime writers cannot retarget a session's principal or rewrite its original deadlines.

Browser flow starts take the browser order lock. Callback completion takes that lock, the
principal lock, then any ticket row locks. Credential-changing person writes take the ledger head
and lock the affected principal keys. Termination and restore take the head before browser order.
Ticket retrieval, renewal and ordinary sign-out take their own ticket lock. Expiry cleanup skips
locked ticket rows. Credential publication observes committed generations separately from sign-in.

The termination commit cuts off earlier starts for the selected identities, including delayed
callbacks. Only later starts can establish new tickets. Previously admitted work may finish.
A current account needs a current credential for account-wide self termination, including when
it has no roles. For a verified identity without a current binding, self termination covers only
that principal. Ordinary sign-out remains available. Browser session state is refreshed after
confirmation, and durable recovery identities stay available after fresh authorization.

Access requests identify the sign-in by issuer and subject. Names and email addresses are hints from
the provider. Review the email verification status and confirm the exact subject before admission.
Requests grant no rights, expire after 30 elapsed UTC days and are capped at 1,000. Admission removes a matching
request. Dismissal grants nothing, and a later sign-in can create another request. Names become
profiles only after an owner enters and confirms them. The writer authenticates each stored request with a key
derived from the installation data key; a request it did not record, or one changed in storage, is
not listed and does not count as pending, and the requester's next sign-in replaces it.

## Disclosure trail

An Auditor with an installation-wide grant can open **Access and export log** in Web or run
`claimgrind disclosure trail`. Filter by account ID, case reference or ID, event kind, and the
register’s business dates. These date filters use the time-zone rules admitted at runtime startup.
The Web account picker searches while you type and retains the
selected account without searching its display label again. Follow the continuation to review
further pages. Open a row’s details or use `--details` in the CLI to see complete identifiers.
Each authorized page read adds a trail-read event.

A person needs an [approval](#approvals) to read the trail. **Whoever holds the secret of a service
account with the Auditor role can read the whole trail without one**, because a second factor cannot
protect a secret. Give that role to a service account only if you need it, and protect and
[rotate](#credential-exposure-and-replacement) its secret.

One approval covers one choice of filters for 30 minutes from its sign-in. The time does not grow with
use, and a restart of the writer does not end it. A new sign-in of the same person may use it until its
end; a session that ended, or a person who lost the role, reads nothing with it. With `--all`, the CLI
stops with the cursor when the time ends part-way; what it wrote stays valid, and the same command with
`--cursor` goes on after a new approval.

The trail covers case details and work, lists and searches, people reads, operation receipts,
attachments, exports, and attributable refusals. Refused selectors leave no case or attachment
identifier. Export events record the query, safe selection information, and the returned data
row count. Searches and case-reference selectors record presence without their submitted text.
The first trail page fixes an upper bound for the traversal, so its own read events appear in
a fresh traversal.

An event records the application's authorization decision or release attempt. Delivery may stop
after the event commits. Protected content is released after the committed event is acknowledged
by the independent witness. A failed audit or acknowledgement withholds the private response.
An operation may already have committed when its receipt is unavailable. Use the original
operation ID for a fresh lookup. Housekeeping prunes records older than 24 calendar months in
bounded batches using UTC. Whole-case erasure leaves trail records until that cutoff.

Each event is linked by hash to the event before it, and signed with the
[ledger signing key](#ledger-signing-key) over its content, its position and the hash it links
to. Storage numbers events without gaps, takes their time from the database clock and accepts an
event only with a seal from that key over the same link, so database credentials cannot add or
change events, or remove one inside the chain and re-link the rest, unnoticed. Removing the newest events is noticed
only against the recovery witness. Pruning removes the oldest expired events and keeps the newest
expired one as the start of the retained chain. The recovery witness records the position and
hash of every event it acknowledges, keeps them for the retention period by its own clock, and
refuses a second hash for a recorded position. `verify` checks every retained event and reports
`DISCLOSURE_TRAIL` when an event, a link or the start of the chain does not hold. When
`CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE` is set, it also reports `DISCLOSURE_ANCHOR` when the
trail lacks or changed a position the witness recorded, or the witness never enrolled the
installation, and `LEDGER_ANCHOR` when the register no longer holds the ledger position the
witness anchored. A restore that records a disclosure gap, and an anchor correction, start a new
witnessed trail; `verify` keeps checking the earlier trail up to the position the restored or
corrected trail held. Every passing `verify` against the witness also lists each restore activated
under a recorded gap in `notices`, as `HISTORY_GAP_ACCEPTED` with the activation, its reason, when
it happened, the ledger anchor it waived and `waivedDisclosures`, and each correction as
`ANCHOR_CORRECTED`. A notice does not change the exit code. When the register itself verifies but the
witness disagrees with it, `verify` answers `UNANCHORED` if the witness does not hold this database
as its active primary (another primary, an unenrolled installation, or a standby), and
`WITNESS_DIVERGED` if the witness recorded a flushed position beyond the one the primary reports, as
a forged acknowledgement or a rolled-back primary would leave it. Both exit 5, like `DIVERGED`;
neither is recorded as a divergence, because the register's own history holds. While a restore is
fenced, the witness anchors no primary. When `CLAIMGRIND_RESTORE_TRANSITION` names the transition
the witness holds open, `verify` checks the register alone and answers `REGISTER_VERIFIED` with
`witness` `RESTORE_FENCED`, exit 0; admission then checks the restored register against the fence.
Any other open transition, or none named, answers `UNANCHORED`. `VERIFIED` always means that the
witness was compared and agreed.

## Daily reminder digest

An Owner opts a person in by setting their digest address. ClaimGrind sends count-only email
for eligible, nonempty work from the recipient's Reminders **Mine** view. The committed
authorization samples the current address, access, assignment and reminder state. A change
committed before authorization affects the message. A change after authorization can race with
submission to the relay.

Set the following required environment variables together. Leave the group unset to disable delivery.
Startup reports missing required settings.

| Setting | Value |
| --- | --- |
| `CLAIMGRIND_DIGEST_SMTP_HOST` | SMTP relay hostname or IP address. |
| `CLAIMGRIND_DIGEST_SMTP_PORT` | SMTP port, from 1 to 65535. |
| `CLAIMGRIND_DIGEST_SMTP_TLS` | `IMPLICIT` for a TLS connection or `STARTTLS` for a required upgrade. |
| `CLAIMGRIND_DIGEST_FROM` | Sender mailbox address accepted by the relay. |
| `CLAIMGRIND_DIGEST_TIME` | Local time in `HH:MM` format in the installation business zone. |

`CLAIMGRIND_DIGEST_LANGUAGE` is an offered message language and defaults to `en`. For an authenticated
relay, set `CLAIMGRIND_DIGEST_SMTP_CREDENTIALS_FILE` to a private UTF-8 file with the username on the first
line and password on the second. Set `CLAIMGRIND_DIGEST_SMTP_CA_CERT_FILE` to a PEM file that
only its owner can change when the relay uses a private trust root. The relay hostname is verified in both TLS modes.
See [Private configuration](#private-configuration) for file admission. A digest worker consumes
one additional connection pool slot.

All digest-enabled hosts for an installation must use the same configured time. Coordinate
schedule changes across those hosts. The worker checks at startup and periodically. PostgreSQL time
selects the latest reached occurrence in the installation zone. A repeated wall time uses its
earlier instant. A skipped wall time uses the first valid instant later that civil date, and a date
without such an instant has no occurrence. When a rollback crosses midnight, authorization waits
until the business date reaches the occurrence date again.

After downtime, the latest reached occurrence can be sent before the current day's usual time.
The authorization business date controls reminder categories and the one-attempt-per-recipient
daily cap. An authorized attempt covers every occurrence through that date, including the ordinary
slot on a catch-up day. Empty polls leave the opportunity open for later work.

ClaimGrind reserves the attempt and commits count-free disclosure evidence together. The independent
witness must acknowledge the committed WAL and both dates before SMTP. The send has a one-minute
budget, and acknowledgement can arrive on a later business date. Durable outcomes are
`RELAY_ACCEPTED`, `FAILED_BEFORE_ACCEPTANCE` and `UNKNOWN`. Relay acceptance confirms submission
to the relay. If the recipient's address was changed or erased, or the person disabled, between
authorization and sending, nothing is sent and the attempt fails before acceptance; the next
occurrence uses the current address. A change made while SMTP is under way comes too late. A later
worker records expired incomplete authorizations as unknown. ClaimGrind never
automatically resends an authorized attempt.

A send that the relay did not accept also writes a `digest_send_failure` log line. It holds the
`stage` (`composition`, `greeting`, `authentication` or `submission`), a `cause` and, for some causes,
a `detail`:

| Cause | Meaning and detail |
| --- | --- |
| `SOCKET` | The relay could not be reached. The detail is the socket error, such as `ConnectionRefused`. |
| `TLS` | The TLS handshake failed. The detail says what was wrong with the certificate, such as `RemoteCertificateNameMismatch` or `UntrustedRoot`. |
| `TLS_UNAVAILABLE` | The relay does not offer the required TLS upgrade. |
| `CREDENTIALS_REFUSED` | The relay refused the user name or password. |
| `REJECTED` | The relay refused the sender, the recipient or the message. The detail is its SMTP status code. |
| `DISCONNECTED` | The relay closed the connection or broke the protocol. |
| `TIMED_OUT_OR_STOPPED` | The send ran out of time, or the server was stopping. |
| `INVALID_ADDRESS` | The recipient's address cannot be used in a message. |
| `OTHER` | None of these. |

The line never holds an address, the message, credentials or the relay's reply text.

Monitor `digest_runs` log summaries for durable outcome counts, in-flight attempts and expired
authorizations. The `claimgrind_digest_total` counter reports process observations by outcome. These
observations exclude recipient information and relay replies. Housekeeping prunes old terminal
attempts after 30 days, retaining a cutoff against clock rollback and keeping rows at the latest
authorized date until the floor advances.

## Database clock

Operation IDs have a ten-minute first-execution lifetime with two minutes of future allowance.
Accepted lookup and replay come first. `operation.get` confirms expiry under the execution head lock,
commits a monotonic `expiredBefore` cutoff, then returns final absence without a business append.
Cancellation or uncertain acknowledgement does not establish final absence; a later lookup can resolve it.
See [Operation lookup](integrating.md#operation-lookup) for client handling in the live history and after a restore.

An unseen ID strictly older than the committed cutoff cannot execute in the intact installation, even
after a backward wall-clock step. Equality is not expired. The cutoff preserves full timestamp precision.
A high cutoff can conservatively refuse newly prepared IDs after clock rollback. Check acceptance,
correct or wait for the clock, and never lower/reset the frontier to recover availability.

PostgreSQL `clock_timestamp()` still supplies actual observation/recording time; business dates are not
clamped to the expiry frontier. An arbitrary forward clock jump cannot be distinguished from legitimate
idle time. Keep clocks synchronized and retain checkpoint evidence independently of database backups;
restoring an older database can lose later accepted history and confirmed expiry observations.

## Certificate, key and host replacement

Prepare the replacement PFX with one private key, its valid server-authentication leaf for the
configured hostname, and all required intermediates. Arrange client trust before changing the
certificate issuer. Stop new traffic, replace the complete PFX and restart the host. Verify the
served certificate chain and hostname from a client with the issuing root, then verify readiness
before returning traffic.

ASP.NET Core Data Protection owns key creation and rollover. Distribute a new key before hosts need it,
retain old keys and verify propagation to every host. A certificate change does not require key loss.
Check an old live session and a new session on each host, then check that logout is effective on peers.
Session pruning never deletes keys.

## Backups and restore

Take PostgreSQL physical base backups with continuous WAL archiving. Configure and test WAL
archiving before the first base backup. Retain each usable base backup and its continuous WAL
sequence from the start of the backup through the intended recovery point. Protect the archive
and retain PostgreSQL configuration, identity state and the key ring with the recovery material.

Protect the identity provider's database and every backup of it as strictly as the
[ledger signing key](#ledger-signing-key). Keycloak keeps the realm's token-signing private key there
unencrypted, so anyone who can read that database or a backup can sign in to ClaimGrind as any person
or service, and ClaimGrind cannot tell. Another provider may store its key differently; check its
documentation.

The evaluation stack imports its realm file once and deletes it. An unreachable identity database
makes the identity service unhealthy. A running identity service whose database is emptied keeps
answering discovery, signing keys and its health check from its cached realm, while every token
request fails with HTTP 500, so sign-in stops although the service looks healthy. When it next
starts, its realm probe refuses, so it stays unhealthy and names the missing realm. Restart the
identity service after restoring or replacing its database. An identity database lost without a backup needs a new
[evaluation configuration](getting-started.md#stop-and-retain-data).

The supplied access rules admit `pg_basebackup` only as the container's `postgres` user through its local
socket, never over the network. In the folder of your Compose file, each database service gives one base
backup as a tar stream; `-X fetch` includes the WAL the backup itself needs. It waits for
a checkpoint first, which can take minutes; `-c fast` asks for one at once, at the cost of more disk work. Check that the command
succeeded before you keep the file:

```sh
docker compose exec -T postgres pg_basebackup -h /var/run/postgresql -U postgres -D - -Ft -X fetch > /PRIVATE/register-base.tar
```

Use `witness` and `identity-db` in place of `postgres` for the databases of the evaluation stack.
See the PostgreSQL documentation on [base backups](https://www.postgresql.org/docs/19/app-pgbasebackup.html)
and [continuous archiving](https://www.postgresql.org/docs/19/continuous-archiving.html).

Capture trusted ClaimGrind checkpoints before a loss and retain them independently of PostgreSQL
and its backups. `head` emits the JSON object accepted by `--checkpoint FILE`. Save it in an
absolute private path with restricted permissions.

```sh
umask 077
claimgrind-server head > /PRIVATE/checkpoint.json
```

The checkpoint binds the installation, an accepted operation prefix and its hash, and `expiredBefore`.
For rebuild or restore admission, the prefix must include the first owner operation. A sequence-zero
checkpoint predates that evidence and is refused before changes
to projections, sessions or the expiry frontier. An older trusted prefix is valid in newer matching history when the current frontier is at least the trusted
frontier. Capture evidence while traffic is isolated or account for activity after capture.
Observations newer than every independently retained trusted checkpoint cannot be recovered from
that evidence.

1. Fence the installation in the independent witness before replay. Connect as
   `claimgrind_witness_admin` and retain a single fresh transition UUID and the currently active generation.
   Check the returned row and read it back after an uncertain acknowledgement. An exact retry of
   the pending fence can reuse its ID and original generation. A conflicting pending fence or a
   retired transition ID is refused without changing the active installation.

   ```sql
   BEGIN;
   SET LOCAL synchronous_commit = local;
   SELECT claimgrind_witness.fence(:'installation'::uuid, :'generation'::uuid, :'transition'::uuid);
   COMMIT;
   SELECT generation, system_id, timeline, disclosure_lsn, transition, latest_occurrence, latest_dispatch, suppress_through,
          admitted_sequence, encode(admitted_hash, 'hex') AS admitted_hash, expiry_floor_ticks
   FROM claimgrind_witness.installation_state(:'installation'::uuid);
   ```

2. Remove all old hosts from ingress, stop and drain them, and isolate outbound SMTP. Check that
   no worker holds an in-flight send before allowing either generation network access. Restore
   and replay into an isolated cluster on the supported PostgreSQL major with `pg_trgm` 1.6 and the
   [TLS settings](#postgresql-database-profile) of the original, which a base backup lacks if they were
   set on the command line.
   For point-in-time recovery, preserve the archived WAL segments and timeline history files.
   Recover at least through the witnessed flush position on its branch. A higher position on
   a timeline that forked before that position cannot cover the old history.
3. Keep the target isolated and acquire its maintenance handle. The witness administration connection
   is read from `CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE`. Supply the original transition in
   `CLAIMGRIND_RESTORE_TRANSITION`. Supply the actual archived history file for the promoted
   target in `CLAIMGRIND_RESTORE_HISTORY_FILE`, using PostgreSQL's original filename in a private
   location. ClaimGrind compares it against the live promoted target through the provider function
   that only administration may call. Preserve both copies and the recovery log as evidence.

   ```sh
   claimgrind-server maintenance acquire EXPECTED_GENERATION PAUSE_ID
   claimgrind-server admit-restored-installation --checkpoint /PRIVATE/checkpoint.json --pause-generation PAUSE_GENERATION --pause-id PAUSE_ID
   claimgrind-server verify --checkpoint /PRIVATE/checkpoint.json
   claimgrind-server status
   ```

4. If retained history or the trusted prefix differs, preserve both the target and the verification
   findings, and recover the missing data. Rebuild mismatched projections from verified history
   with the same maintenance handle. When disclosure coverage cannot be recovered, only
   `claimgrind_witness_admin` may record a gap for the original transition. Use `WAL_UNAVAILABLE` or
   `DISCONTINUOUS_HISTORY`. Review the required position and retain the recorded decision.
   Record any required gap before admission seals the decision. An unavailable witness leaves the
   transition fenced.

   ```sql
   BEGIN;
   SET LOCAL synchronous_commit = local;
   SELECT claimgrind_witness.record_gap(:'installation'::uuid, :'transition'::uuid, :'reason');
   COMMIT;
   SELECT transition, prior_generation, fence_origin, required_lsn, gap_reason, gap_recorded_at, sealed_at
   FROM claimgrind_witness.transition_states(:'installation'::uuid);
   ```

5. Restore admission verifies the retained ledger, projections, supplied trusted prefix and
   independently admitted prefix. The target must contain the witnessed ledger hash at its
   recorded sequence. The target's staged expiry cutoff must meet or exceed the witnessed cutoff.
   A disclosure gap waives only disclosure WAL coverage. In a new ordinary restore the owner can
   supply a newer trusted checkpoint that retains the witnessed prefix and cutoff. Admission
   reserves a local target identity, then durably seals the verified WAL coverage or recorded
   gap with that identity and the approved checkpoint and archive commitment at the witness.
   A new gap or changed reason is refused once sealed. Retry a lost reservation or seal
   acknowledgement on the original target with the same approval. The target then stages the trusted
   expiry cutoff, invalidates restored sessions, and activates fresh encryption keys before
   external activation. Local preparation stores the exact
   approved checkpoint, archive evidence, witness fence and admission result together.
   Retry uncertain preparation or activation with the same transition, target, checkpoint
   and archive evidence. A changed approval is refused and the original preparation is
   preserved. The witness binds a digest to the exact prepared target. Confirm the target
   and witness record the same active generation, the trusted checkpoint verifies and
   restored cookies no longer authenticate.
   Review later erasures and affected copies before opening traffic.

   If a sealed attempt's target is permanently lost before activation, keep ingress and SMTP
   isolated. Preserve any surviving target and preparation evidence. As
   `claimgrind_witness_admin`, compare the pending transition with the lost attempt and supply a fresh transition ID.

   ```sql
   BEGIN;
   SET LOCAL synchronous_commit = local;
   SELECT claimgrind_witness.supersede_lost_target(
       :'installation'::uuid, :'lost_transition'::uuid, :'replacement_transition'::uuid);
   COMMIT;
   SELECT generation, transition, disclosure_lsn, latest_occurrence, latest_dispatch, suppress_through
   FROM claimgrind_witness.installation_state(:'installation'::uuid);
   SELECT transition, supersedes, fence_origin, superseded_at, sealed_at, sealed_target
   FROM claimgrind_witness.transition_states(:'installation'::uuid);
   ```

   Check that the command returns true and the replacement is pending. If its acknowledgement
   is lost, repeat the same IDs while that replacement is pending. If the lost target had
   already activated, the command refuses. Confirm the active generation and begin the
   ordinary restore procedure with a fresh transition from that generation.

   Use the replacement ID as `CLAIMGRIND_RESTORE_TRANSITION` and repeat target preparation
   from step 2, with the trusted checkpoint and the replacement target's own history file.
   The witness preserves the original WAL requirement, any recorded gap, the dispatch floor,
   and the superseded transition, approval commitment and any preparation binding. Every
   successor must use the exact originally approved checkpoint, including its operation expiry
   cutoff, with the successor's own verified history. Keep the full trusted checkpoint, archive
   evidence and any surviving local preparation separately. Restore the successor from recovery
   material that predates target reservation. The successor must independently cover that WAL
   or proceed under the original recorded gap. The coverage decision stays sealed against
   new gap decisions. The superseded target cannot activate. Keep it isolated if recovered.

6. Resume maintenance using the same handle, then reopen traffic. The owner command checks the
   current business date with the witness before clearing the pause. If the date changes before the
   command acquires the ledger head, the pause remains active and you can retry with the same handle.
   The worker suppresses dispatch through the later of the reopen business date and the latest
   actual authorization day the witness previously admitted, including catch-up sends, even after a
   recorded WAL gap. Recovery can skip a digest. Mail relay acceptance can remain unknown.
   Restore SMTP egress only after the old hosts have been drained and isolated.

The witness prevents silent loss of acknowledged disclosure evidence under this procedure.
It cannot recreate missing WAL. A recorded gap remains visible through `transition_states` after
later restorations. The `activations` table records the accepted branch and suppression date.
Enrollment and each activation retain the admitted ledger sequence, hash and expiry cutoff.
Activation records refer to the preparations that hold those values, and each fence retains them
for every successor. This checkpoint evidence covers the state admitted at enrollment or restore.
For later business operations and expiry confirmations, retain current trusted checkpoints
independently and preserve their WAL. An ordinary runtime change alone does not advance the
witness's admitted checkpoint; every disclosure, digest and
[continuous verification](#continuous-verification) acknowledgement advances a separate ledger
anchor to the head the primary had committed. A fence requires the restore checkpoint to hold that
anchored head. Recording a gap lowers the requirement to the admitted position and accepts that
acknowledged writes past it are lost; activation then records the anchor it replaced and resets
it to the admitted position.
The procedure relies on independent, authenticated witness storage, trusted operators and
preserved recovery evidence. Restoring the witness along with the register defeats that
independence. Protect witness backups separately and reconcile their coverage before resuming.

### Startup and health

The host, browser sign-in link, and local identity setup share the authentication path
declaration. Keycloak's own readiness path is part of the Keycloak service contract.

The host validates its declared configuration before opening the databases or starting the listener.
On a configuration failure, it exits 78 and writes one `STARTUP_FAILURE` JSON record to stderr.
Each element of `problems` contains a `code` and a `setting`, which is null when no setting applies.
For example, `SETTING_REQUIRED` names a missing setting, `OIDC_IDENTIFIERS_OVERLAP` names an OIDC
setting that shares an identifier, `OIDC_METHOD_INSUFFICIENT` names an accepted sign-in method that
proves no [second factor](#second-factors), `ASSETS_MISSING` calls for installing the complete published
distribution, `PRIVILEGED_PROCESS` means `serve` or `serve-writer` was started as root, and
`SOCKET_DIRECTORY_UNSAFE` means the writer socket's directory is not a directory owned by the writer
that no one else can write, or a directory sits at the socket path, and `HEALTH_DIRECTORY_UNSAFE`
means the same for the private health socket's directory, which no other user may enter. When stderr is a terminal, the record is followed by repair guidance. Use
`claimgrind-server serve --help` to identify the required settings. Certificate and runtime-open
failures are reported as they occur after independent settings have been validated. Connection file
syntax and disabled pooling can be reported even when the core permit count is invalid. The host checks the
primary pool's numeric minimum once the permit count is valid. The probe CA scope uses the validated
public origin even when a listener setting is invalid.

The witness is a startup prerequisite and readiness is not. The writer verifies the configured
witness before it opens admission; a writer that cannot reach it exits and logs why, because
admitting requests without proving the witness independent would weaken every later anchor. Once
started, the writer keeps serving through a witness, register or identity outage, refusing each
affected request with its reason, and reports the outage through readiness.

The public origin answers two health routes, with a status and no body. `/health/live` is answered
by the front and reports that its HTTPS listener runs. `/health/ready` is answered by the writer and
fails with 503 while it is stopping, while the register is unavailable, paused by the owner or
diverged, and while the witness is unavailable or inactive.

The writer also answers on a private Unix socket, `CLAIMGRIND_WRITER_HEALTH_SOCKET`, in a directory
of mode 0700 owned by the writer's user; it admits only processes running as that user. Each target
answers `{"ready":true|false,"reasons":[...]}` with 200 or 503. Run `claimgrind-server probe` in the
writer's container with one target:

| Target | Fails while |
|---|---|
| `started` | the writer is stopping (`STOPPING`) |
| `ready` | any reason below except `IDENTITY_UNAVAILABLE` |
| `primary` | the register is unavailable (`REGISTER_UNAVAILABLE`), paused (`REGISTER_PAUSED`) or diverged (`REGISTER_DIVERGED`) |
| `recovery` | the witness is unavailable (`WITNESS_UNAVAILABLE`) or inactive (`WITNESS_INACTIVE`), or the register cannot report its head (`REGISTER_UNAVAILABLE`) |
| `identity` | issuer discovery or signing keys cannot be fetched (`IDENTITY_UNAVAILABLE`) |

The `identity` target observes a network fetch of issuer discovery and signing keys. It does not
exercise sign-in, pushed authorization, or token issuance. When discovery or keys the writer had
trusted are refused, it logs the `IDENTITY_TRUST_LOST` security event once, naming the cause; an
outage loses no trust and logs none. Without the private socket setting,
`probe` reaches the public origin and offers `live` and `ready`. The writer logs one
`READINESS_CHANGED` record with `ready` and `reasons` once its first observations complete and
whenever either changes.

The compose writer's healthcheck probes `started`, so a witness or identity outage or an owner pause
leaves it healthy and the front can start and answer with the reason. The front's healthcheck probes
`ready` and reports unhealthy during such an outage or pause, by design; the front keeps serving.
Request outcome logs cover these health routes, the sign-in and sign-out routes, and API requests.
The front and the writer each write one record per request they handle. The front's record carries
its `correlation`; the writer's record carries the same value as `frontCorrelation`, with its own
`correlation` for storage diagnostics. The front records each reply the writer gave with outcome
`RELAYED` and the writer's status, and the writer's record classifies it; a reply the writer stops
sending part-way has interruption `WriterInterrupted` in the front's record. Refusals at the front's
connection, ingress and path checks appear only in the front's log.
In those logs, `actorId` identifies the requester resolved for the request, including refused operations.
Every authenticated writer request also carries `principalTag`, a keyed tag of the sign-in identity
that stays the same for that identity in one installation and reveals neither issuer nor subject. It
names requests from identities without a current person, and those the writer refused after sign-in.
The `gate` field names the request check that refused the request, such as `HOST_MISMATCH`, `PEER_REJECTED`,
`FETCH_METADATA_REJECTED` or `BEARER_INVALID`; `hostCode` remains the wire refusal code, which several checks share.
A reply that failed because a stored record did not pass its integrity checks records `outcome: INTEGRITY_FAILED`.
Static files and browser workspace documents are outside that request log.

The number of lines a minute is limited, so that a flood of requests cannot push everything else out of
the log. The limit depends on the server's endpoints and result codes, never on what a client sends. In
each process and minute:

| Lines | Written in full | The rest |
|---|---|---|
| Requests refused before anyone was authenticated | The first for each endpoint and reason | Counted |
| Other requests without a sign-in; the front counts every relayed reply here | 60 for each endpoint and result, 300 in all | Counted |
| Signed-in requests at the writer | For each person 20 for each endpoint and result and 60 in all; 600 for everyone together | Counted, with the people named |
| Storage failures and unexpected exceptions | 60 for each kind, 300 in all | Counted |

What is counted appears when the minute ends, or when the process stops, as one line for each kind with
its `count`: `repeatedRequest` with `endpoint`, `outcome`, `hostCode` and `gate`, `repeatedStorageFailure`
or `repeatedException`. For signed-in requests, `principals` lists the ten `principalTag` values with the
most counted requests, each with its own `count`, and `otherPrincipals` states how many more there were.
A process tells at most 5,000 combinations of a person and an endpoint and result apart in a minute;
`unattributed` counts requests beyond that. A counted request leaves no `correlation` or `actorId`;
accepted changes and disclosures are recorded in the ledger and the disclosure trail regardless. Metrics
count every request.

Each component has one in-flight observation and six-second success freshness. An observation may
take two seconds, or five for the witness, whose own budgets decide first. HTTP probes read the snapshots only. Expired work retains its slot through
provider cleanup and cannot turn the snapshot green. Observations never replace the independent
witness check on protected operations. Protected responses require a committed disclosure and an
independent acknowledgement. The primary connection returns before waiting for that acknowledgement.

### Witness distance and outages

The writer allows three seconds to open a witness connection and one second for a call on an open
one. Opening takes about eight round trips and a call about four, one after another, so distance
costs more than the witness's own work:

| Round trip | Open a connection | Call on an open connection | First request on a new connection |
|---|---|---|---|
| 0 ms | 0.02 s | under 0.01 s | 0.02 s |
| 100 ms | 0.84 s | 0.41 s | 1.26 s |
| 150 ms | 1.24 s | 0.61 s | 1.86 s |
| 200 ms | 1.64 s | 0.81 s | 2.46 s |
| 250 ms | 2.04 s | over budget | refused |

These were measured over TLS 1.2 through a delaying relay on an otherwise idle machine; the TLS 1.3
handshake the witness requires takes one round trip less to open. Up to 150 ms is supported. At
200 ms a call has a fifth of its budget left for load, and at 250 ms every call fails. Every request
waits for at least one call, so prefer a nearby witness on independent infrastructure.

While the witness does not answer, protected requests are refused with `WITNESS_UNAVAILABLE` and a
change that was already recorded is answered `COMMITTED_UNANCHORED`. A request waits at most 8.5
seconds for the witness: the rest of one attempt and one of its own, each at most 4.25 seconds. Once
an outage has lasted three seconds, one request at a time tests the witness and the others are
refused at once. While the first attempts run, waiting requests hold their admission, so others can
be refused with `RATE_LIMITED`. `/health/ready` and the `recovery` probe fail within about six
seconds; `/health/live` stays successful, because restarting the writer does not help.

The writer logs `WITNESS_UNAVAILABLE` and `WITNESS_RECOVERED` as [security events](#continuous-verification),
and publishes the gauge `claimgrind.witness.available` as 1 or 0. In `storageFailure` records with
dependency `Witness`, phase `Admission` means that every witness connection was busy for the whole
budget, `Open` that no connection was made in time, and `Call` or `Commit` that an open one did not
answer; `elapsedMs` states how long that phase ran. Each such lapse is its own record. A lapse whose
connection stays silent can be followed, tens of seconds later, by a `Cancelled` record for the same
call when the provider gives the command up; it is not an operator cancellation.

Use readiness to remove a host from traffic and liveness to detect a failed host. If multiple hosts
lose readiness together while alive, check the shared register and witness before restarting hosts.
After recovery, wait for fresh successful observations.

Budget reservations for random-IV durable encryption commit before taking the ledger head lock.
Reservations are never refunded. Rotate the encryption generation when the budget is exhausted: owner
commands then answer `ENCRYPTION_BUDGET_EXHAUSTED`.
Older generations decrypt retained data and same-format backups. Store backups and their necessary
wrapping keys together under your recovery policy. Rewrapping the installation root and rotating
the active encryption generation are separate owner operations. Rotating the active generation
requires clients to start cursor traversals again.

## Installation sizing

Use the [scale stage](contributing.md#verification) to measure the candidate on representative
infrastructure. The supplied synthetic workload covers up to 20,200 cases with installation-wide
access. It exercises indexed pages, queue and summary reads, writes, export, and verification.
Account for retained effects, grant distribution, reminder density, attachment bytes, and
concurrent work when sizing a deployment.

The case lists use indexed selections. Queue counts and summary aggregates visit the authorized
selection, and a snapshot continuation checks its selection witness. Full CSV export processes
every selected row. Verification reads retained effects and checks their projections and
attachments. A bounded CSV response has a 4 MiB limit. For a selection that exceeds that limit, run
`claimgrind case list --all --format csv` for [paged traversal](integrating.md#csv-downloads).
A paged case export computes a full-selection witness on its first page and reuses it
while the build, business date, ledger prefix and recovery publication generation match.
If a continuation recomputes its witness during preparation, release can reuse that
request's witness when it observes the same generation and authorized selection. Each
page still checks authorization and compares its prepared rows with a fresh observation
before release. A generation change can require another selection-wide scan. Frequent
writes can increase export costs even when they leave the selected cases unchanged.

### Open pages

While a page is visible, the Web asks the server again every 12 seconds. Each time, a case list reads
its rows, looks for changes in the whole list and counts its views. The counts in the navigation
belong to every page. All but the rows visit every case or reminder the person may see, so the cost
grows with the register. It adds up over everyone who has a page open, whether they work in it or not.

This is the database time of one open page with 200,000 cases and 79,000 pending reminders, and how
many such pages keep one processor core fully busy:

| Open page | Database time every 12 seconds | Pages per core |
| --- | --- | --- |
| Case list, person who sees all cases | 0.84 s | 14 |
| Reminder list, person who sees all cases | 0.49 s | 25 |
| Any other page, person who sees all cases | 0.35 s | 34 |
| Case list, person who sees 1,500 cases | 0.24 s | 51 |
| Case list, person who sees 40 cases | 0.28 s | 43 |

The figures add up the medians of the single statements, measured one at a time on a development
host with all data in memory. They leave out the server's own time, the record of each read and
everything else the database does, so plan for at most half as many pages. For 20,200 cases, the
largest size the scale stage measures, the same calculation gives about 140 open case lists of
people who see all cases, if the cost falls in proportion. That has not been measured.

An open review, comparison or receipt adds one to three reads of a single case or operation to its page
every 12 seconds, so it counts as the page it is on. Each of these reads is recorded too.

A person who sees few cases still costs a noticeable amount, because some of these reads go through
the whole register. A hidden page asks for nothing.

Every one of these reads is also recorded in the [disclosure trail](#disclosure-trail). An open case list
with full pages of 50 cases adds three events every 12 seconds: 900 an hour, or 7,200 in a working day of
eight hours. They take about 0.8 MB an hour and 6.4 MB a day with their indexes, more than half of it for
the list itself, because its event names every case shown. Kept for 24 months, a list that is open on 250
working days a year comes to about 3.2 GB. The size of the events was measured; the totals are calculated
from it. Shorter lists take less.

### Process memory, crash dumps and swap

The server processes hold case data in plaintext in memory: full verification decrypts the whole
retained register while it runs, and requests decrypt the cases they read. The runtime image sets
`DOTNET_DbgEnableMiniDump=0`, and both Compose profiles set it again for the writer, the front and
administration together with `ulimits: core: 0`, so a crash writes neither a .NET crash dump nor a
core file. The Compose setting overrides an environment file. An operator who enables dumps to debug
a failure must treat every dump as containing case data, with the same protection as the database
and its backups, and remove it afterwards.

The image and both Compose profiles also set `DOTNET_EnableDiagnostics=0`. The runtime then opens no
diagnostics socket, so no other process in the container can ask it to write a dump, attach a
debugger or start a trace, even where the kernel refuses that process direct access to the
server's memory. As a result `dotnet-counters`, `dotnet-trace` and `dotnet-dump` cannot attach to the server; use the
`ClaimGrind` meter and the structured logs instead. An operator who re-enables diagnostics to
debug a failure takes on the same duty as for dumps.

Neither setting clears memory the runtime has freed, where plaintext stays until it is
overwritten; treat a host memory image like a dump. Host swap can write the same memory to
disk. Disable swap on hosts that run the writer, or encrypt it.

## Monitoring

The host closes admission on stop and starts one monotonic 30-second budget. A mutation that
crossed the invocation handoff owns settlement through provider cleanup. Queued and incomplete
requests do not cross that handoff. Both Compose profiles allow 40 seconds before external kill.
`RUNTIME_DRAIN_BOUND_EXPIRED` and `RUNTIME_TEARDOWN_FAILED` identify unsuccessful shutdown.
Inspect operation settlement by its original ID after an interrupted response. A timeout does not
establish nonacceptance.

Request diagnostics record bounded endpoint and host failure codes, whether the response started,
and whether the host wrote or interrupted the response. A host write says nothing about bytes
retained by a downstream client. A provider attempt records the register, browser session store or
independent witness, along with its phase and failure class.

Every runtime read, write, Context, session and housekeeping transaction checks its admitted
installation ID, business zone and exact baseline before accessing installation data. Startup checks
the authenticated first owner operation without decrypting the profile. Compare a separately retained
checkpoint to detect changes to its trusted prefix. Checkpoints, traffic isolation and restore admission
remain required.

Readiness checks supported installation/schema access; liveness is separate. Neither proves all work is
idle. The server publishes the `ClaimGrind` meter and bounded storage-failure diagnostics. Request metrics
use endpoint/result labels. The `ABANDONED` request outcome has metric result `abandoned`, and the
front's `RELAYED` outcome has `relayed`. Fresh
write acceptances have metric result `accepted`.
Production storage diagnostics are bounded `storageFailure` records with
`phase`, `elapsedMs` in that phase, `classification`, a distinct internal `attempt` GUID and an internal request/command
`correlation` GUID where available. Request logs share that correlation. Primary failures and cleanup
failures are distinct; diagnostics cannot replace confirmed outcomes or commit uncertainty. Records
exclude submitted values, credentials, SQL, provider messages, paths and incoming correlation strings.
Process counters reset on restart and are not a ledger inventory. Verification results include elapsed
invocation time, which is an observation rather than a response-time guarantee.

Framework exception logging retains exception types and method names instead of message/state bodies.
Request records retain endpoint, outcome, status, duration and account/operation identifiers.
The host records `ABANDONED` with `status: null` when the client cancels before dispatch or cancels
a read before a reply is classified. It sends no response and emits no exception or storage failure record
for that cancellation. Once classified, the reply keeps its outcome and metric even if the client leaves
before it can receive the response. Dispatched JSON writes complete independently of the client connection. Attachment transfers keep
their bounded transfer lifetime.
An unexpected exception is logged with `HOST_FAILURE`, including after a disconnect. Shutdown
cancellation continues to be logged as a host failure. Treat identifiers and private failure files as
sensitive when preparing support reports.

### Container log rotation

Rotate the logs of every container, or they can fill the host's disk. The front and the writer
[limit their lines](#startup-and-health) for each minute. The identity provider and the streaming edge
do not: they also log requests they refuse, so their log size follows the requests that reach them and
not the number of accounts. The evaluation Compose stack keeps at most five files of 10 MB for each
service. The production and streaming Compose files set no logging driver, so that yours applies.
Docker's default, `json-file`, does not rotate: set `max-size` and `max-file` in the daemon's
`log-opts`, or use a driver that rotates or forwards. Containers keep the settings they were created
with, so recreate them after a change. Rotation drops the oldest lines, and at a high request rate a
small limit can keep only seconds of the provider's and the edge's. Forward the logs you must keep, such
as the writer's [security events](#continuous-verification), to another system.

## Erasure limits

ERASE atomically clears private case, payment, work, reminder, note, party and relationship values
from the live register. Erasing either endpoint closes its links and clears their private contents.
Case ID, generated reference, versions, change time, attribution and ledger metadata remain.
Payment projections retain accepting IDs, parent IDs and effect positions. Erasure clears payment
dates, amounts, directions, currencies, references and payees. Removal markers remain and
rebuild restores them from retained payment effects. Closure outcomes and operation attribution
remain ledger metadata. Closing notes, reopening reasons and decision bases are erasable.

Case erasure clears all attachment bytes and private file descriptors, including withdrawn and
reattached files. Verification checks retained attachment bytes against accepted commitments.
Projection rebuild restores list membership and preview eligibility for each current canonical
filename using the verified bytes. Preview eligibility is stored only in the rebuildable
projection. Use [exact payload repair](#repair-exact-attachment-payloads)
when the accepting record is intact and you have independently retained bytes. Use trusted restore
for damage to the accepting record or its references. Withdrawn files remain in the database and
its backups until the applicable erasure and backup retention policies take effect.
Verification compares available payment facts with accepted history and checks the cleared shape
after erasure. It checks the retained opening effect for its issued reference, Case ID and uniqueness. The ledger does not preserve the entropy
used to generate an accepted reference or the contents of erased private facts. Authority identity and
grants remain.

The writer drops an erased profile from its memory once the erasure commits.

Profile erasure removes saved name/contact and earlier profile payloads/nonces, including private search
projections. Sign-in identity, enabled state, grants and work references remain. References show a former
account and short ID. A later profile update is a new recorded profile.

Erasure does not reach old row versions, WAL, replicas, exports, logs, URLs, backups, operator files
or client retry copies. Operators manage retention, custody and physical disposal. Address affected
erasures before reopening an older restore. VOID retains contents and history.

The append-only SQL guard permits parent-scoped payload clearing for erasure. The append of an
accepted erasure performs that clearing itself; the runtime login cannot clear on its own. A trusted
schema owner can misuse the exception; verification detects clearing without an accepted erasure. An owner able to
rewrite the schema and all evidence is outside that protection.

## Trust model

One PostgreSQL database owns acceptance; each read uses one consistent snapshot. The IdP, service host,
database owner and backup operator are trusted. Hashes detect inconsistency against trusted retained
evidence; they do not prove real-world facts, independent freshness or administrator honesty.
There is no tenancy isolation or deployment orchestrator.

See the [security policy](../SECURITY.md#understand-the-trust-boundary) for the primary runtime
credential's direct SQL access and the limits of application disclosure logging.

### Identity and hosting

Bearer verification checks issuer, audience and JWT type. Human subjects and service-client identities
are immutable, kind-aware identities; blank, repeated or conflicting claims refuse.
Connection, origin, credentials, media type, byte limits and antiforgery gates apply before business work.
Keep the issuer, audience, client and TLS restrictions in the
[production template](../deployment/production/compose.yaml) intact.

## Private configuration

Use absolute paths to bounded, nonempty regular files. Mode 0600 is sufficient; group read is allowed,
while other-user access and group write/execute refuse. A trusted CA certificate is public, so others may
read it, but it refuses if they may change it. Symlinks follow their final targets. Windows
private-file admission refuses. Protect containing directories, ownership, ACLs and filesystem administrators;
the reader cannot freeze a file against a directory writer.

[PrivateFile](../src/ClaimGrind.HostSecurity/PrivateFile.fs) enforces file admission and handle checks.
Use `claimgrind configure --show` to inspect public configuration without opening secret contents.
See [CLI use](integrating.md#cli-use) for settings and overrides.

### Credential exposure and replacement

If the primary runtime, auditor or witness runtime database credential or a confidential Web OIDC client secret may
have been exposed, isolate every affected writer and let admitted work drain. Keep the
database, witness, key ring and recovery evidence intact. Replacing a mounted file alone does not
revoke the credential held by its database or identity provider.

1. Use the owning database or identity provider's protected procedure to replace the exposed
   credential. Coordinate every writer that uses it. Keep secret values out of command lines,
   logs and incident reports.
2. Replace the corresponding private file named by `CLAIMGRIND_CONNECTION_FILE`,
   `CLAIMGRIND_AUDITOR_CONNECTION_FILE`, `CLAIMGRIND_WITNESS_CONNECTION_FILE`,
   `CLAIMGRIND_OIDC_CLIENT_SECRET_FILE` or `CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_SECRET_FILE` on every affected
   host. Admit its permissions as in [Private configuration](#private-configuration), then restart
   the writer with the provider and file changes in agreement.
3. After replacing a primary runtime credential, run `claimgrind-server verify --checkpoint FILE`
   against a trusted checkpoint before restoring traffic. Start the investigation with the
   divergence report to identify affected actors and cases. Requests from a person whose access
   rows disagree with their accepted history fail as integrity errors, so altered access rows
   grant nothing. So do requests from a person with a change whose author lacked the authority
   at that point of the ledger. If only projections diverged, follow
   [Register-write maintenance](#register-write-maintenance) to fence writes and run `rebuild`,
   then run `verify` again. The runtime credential alone cannot append ledger entries, because
   storage requires a seal from the [ledger signing key](#ledger-signing-key). A `SIGNATURE`,
   `LEDGER_ATTRIBUTION` or `STATE_SEQUENCE` finding means ledger history itself was altered. `rebuild` refuses it. A
   `DISCLOSURE_TRAIL` or `DISCLOSURE_ANCHOR` finding means disclosure evidence was altered, and a
   `LEDGER_ANCHOR` finding means the register was rolled back or its history replaced; `rebuild`
   repairs neither. In either case keep traffic fenced and restore from a backup taken
   before the exposure, as in [Backups and restore](#backups-and-restore).
4. Check Web [readiness](#startup-and-health), complete a fresh sign-in and protected read, and
   verify that the retired credential is refused by its provider with a synthetic, read-only probe.
   Inspect sanitized diagnostics without copying secrets into the report.

Changing an OIDC client secret does not retire already issued bearer tokens or browser tickets.
Use the identity provider's token controls and [session termination](#access-review-and-sessions)
when those credentials may also be exposed. A suspected master-key, ledger-key or key-ring exposure
needs its own response. Whoever holds the ledger key can append accepted history, and an installation
cannot replace its pinned key, so a ledger-key exposure needs a fresh installation; see
[Ledger signing key](#ledger-signing-key), [Data-at-rest keys](#data-at-rest-keys),
[Access review and sessions](#access-review-and-sessions) and [Backups and restore](#backups-and-restore).

## Streaming TLS edge and collector

Merge [the streaming profile](../deployment/streaming/compose.yaml) after the evaluation or
production Compose file. Set `CLAIMGRIND_STREAMING_DIR` to the absolute directory holding the profile
files. Set `CLAIMGRIND_PROXY_TLS_DIR` to a private directory containing only the edge
`server.pem`, `server.key` and the upstream trust chain in `ca.pem`. The edge runs as the image's
`nginx` user (UID and GID 101) with no capabilities and a read-only root: give that directory and
its files to UID 101 with modes 0700 and 0600. Its TLS 1.2 suites are limited to forward-secret AEAD,
as on the server. nginx logs that its `user` directive is ignored; that is expected.
The edge reaches the front on port `CLAIMGRIND_FRONT_PORT`, which an evaluation's `compose.env` sets
and which is 5443 otherwise. Set `CLAIMGRIND_PROXY_TLS_NAME` to the host name of the public origin, which the ClaimGrind
server certificate names; the front answers no other TLS server name. The edge listens
on `CLAIMGRIND_HOST_PORT` and preserves the configured public Host through verified upstream TLS.
Set the production port and bind address explicitly.

Run `bash deployment/streaming/configure-correlation.sh NEW_DIRECTORY FRONT_UID` with the value of
`CLAIMGRIND_FRONT_UID`, then, as root, run the `chown` commands it prints: `edge.key` goes to the front
and `headers.conf` to UID 101, and neither can read the credential otherwise. Set `CLAIMGRIND_EDGE_CORRELATION_DIR` to that private directory. The edge replaces
both correlation headers. The front checks the shared credential before logging the edge-generated
identifier. Match `edgeRequestId` in front and edge logs, including gateway failures that already
reached the front, then the front's `correlation` to the writer's `frontCorrelation`. A connection failure before the host receives the request has only an edge record.
The credential is no access control: the front serves a request without a valid one in the same way and
logs its `edgeRequestId` as `null`. Two kinds of requests come without: the front's own health checks
and, in the evaluation stack, the identity provider's [sign-out messages](#sign-outs-at-the-provider),
which reach the front on their own network, past the edge. The front's limits apply to both. In production
the provider uses the public origin, and so the edge.
Rotate by generating a new directory and restarting both services with the same credential.

The edge streams request and response bodies with buffering, compression, redirects and automatic
upstream retry disabled. It enforces the fixed request caps, including the complete upload framing
limit. Header, body and upstream I/O idle bounds are separate from the host's 180-second attachment
deadline. The edge can close first while admitted work still owns cleanup or mutation settlement.
The edge logs its own status, upstream status and elapsed time. It omits targets, forwarded
identity and authorization data. A 502 or 504 without upstream headers has no host status.

The optional collector listens on a private StatsD network and exposes Prometheus-format metrics
on a host-loopback port. A bounded host queue offers telemetry without waiting for the collector.
`metric_export_drop` records local loss. Scrape failure or expiry of series exposes collection
interruptions. UDP delivery is best effort. Configure the scraper to alert on failed scrapes and
missing series independently of the application's readiness.

The writer publishes the metrics; the front publishes none, so each gate label has one sender.
The supported topology is one writer per collector. Give each replica a distinct collector
and scrape target, and keep that target identity in monitoring queries. A shared collector scrape
can merge senders that publish identical gate labels, which can hide another process's active work.

For current in-flight work, use the absolute `claimgrind.admission.active` gauge by gate. The host
publishes a fresh snapshot every five seconds, including zero counts. The collector aggregates
on its own interval. The started and finished counters describe admission events and may lose
samples during a collector outage. Alert when `claimgrind.witness.available` is 0; see
[witness distance and outages](#witness-distance-and-outages).

`claimgrind.sessions.ended` counts browser sessions by why they ended:

| `reason` | Why |
| --- | --- |
| `logout` | The person signed out |
| `expired` | The idle limit or the 8 hours were over |
| `person-limit` | The person signed in a 21st time |
| `provider-sign-out` | The identity provider reported a sign-out |
| `accepted-methods-changed` | `CLAIMGRIND_OIDC_ACCEPTED_AMR` was changed |
| `invalid` | The account was disabled, changed or restored since, or the stored session no longer opens |

An ended session is counted when the writer next meets it: at a request, a sign-in or the regular
cleanup. Sessions that someone ends in ClaimGrind for themselves or for another account are not
counted here.

## Request admission

Each writer admits at most 256 requests at once, and each front relays at most 256. One client
address can hold 32 of them, counting each IPv4 address and each IPv6 /64 as one client; its further
requests are refused at once as busy. Clients behind one address, such as a proxy, a NAT or Docker
port publishing on a desktop, share those 32. Each authenticated principal can hold 16 in-flight
requests. The host checks that limit before reading a body and holds the slot through response
completion. The writer does not read the body of an unauthenticated API request. The 64 KiB JSON cap
bounds concurrent retained JSON payloads to 16 MiB. Uploads have separate transfer budgets.

When the writer refuses a request over HTTP/2 before its body has arrived, the front sends the
refusal and then receives and discards the body for up to two seconds. Without this, Safari's engine
can report a network failure instead of the reason. At most 32 such requests, and four from one
client address, are received at once. Any further one, and any request the front itself refuses,
such as one refused as busy, is cut off at once. A large upload from Safari can then end without a
shown reason. The change was not made, but the page may list it as unconfirmed; checking it there
settles it.

An attachment transfer gives back its place before its reply starts, so a client that reads the
reply can start the next transfer at once. A download or preview keeps the place until its file is
written. When the writer refuses an upload part-way, it then receives and discards the rest, until
the transfer's 180-second deadline or one more maximum upload. Such a request keeps its ingress and
principal slots. At most 32 of them, and four from one principal, are received at once; any further
one ends as Kestrel ends an unread body.

One principal can run two reads and queue another eight reads in arrival order. The process read
queue holds up to 256 requests in arrival order. A read can wait up to five seconds across both
queues. One principal can have one active write and four queued writes in arrival order. The
principal write queue waits at most two seconds. The process write queue defaults to eight.
Cancellation removes queued requests, and completed requests release their principal partitions.
Caller-supplied IDs and headers cannot
select a different principal.

Cookie, bearer and interactive authentication each have two active slots. Each has a queue sized
to the ingress limit and a two-second deadline for promotion. Disconnect, host stop and disposal
cancel the wait. The wait deadline ends on promotion. The provider owns its slot through cleanup.
Each request takes one authentication slot for provider work, before actor work starts. A full or
expired queue returns overload.

The front closes a connection whose request headers take longer than 10 seconds, and one whose
request body arrives slower than 1,024 bytes a second after a five-second grace. The writer bounds a
whole JSON request body at 10 seconds; uploads have their own transfer deadline.

Each client address starts sign-in with a burst of 60 requests and refills one request per second. Set
`CLAIMGRIND_WEB_LOGIN_PERMITS` to an integer from 1 to 600 to set both the burst and the number of
requests replenished per minute. A refused browser sign-in returns a recovery page with status 429
and `Retry-After`. The writer counts sign-in by the client address the front forwards, so clients
behind one proxy, NAT or Docker Desktop's port publishing share one budget.

The Web workspace and CLI retry work requests once on `RATE_LIMITED` with phase `NOT_STARTED`.
They wait for `Retry-After` when it is at most five seconds; a longer or unreadable delay leaves
the refusal standing without a retry. The Web workspace adds up to half a second at random, so that
several windows of one person that were refused together do not come back together. The host normally sends `Retry-After: 1`; an exhausted
[change budget](#change-budgets) or [upload budget](#attachment-transfer-budgets) names the delay it
needs, which for a change is at most four seconds.
If the retry is refused before execution, the CLI reports that the request was not sent and exits 3.

Set CLAIMGRIND_WEB_CORE_PERMITS and CLAIMGRIND_WEB_CORE_QUEUE within the bounds declared by
[AdmissionPolicy](../src/ClaimGrind.Server/Admission.fs). The private runtime connection string must
enable pooling and reserve `2 * CORE_PERMITS + 8` connections, or 16 with the default permits.
That covers both actor workloads, four session operations, one sign-out that the
provider reports, one primary observation, one
housekeeping worker and the ledger anchor. Add one slot when digest dispatch is enabled. The witness
pool needs four protected-work slots, a separate observation slot and a ledger-anchor slot. Other processes and owner tools need
separate capacity planning. `POOL_CAPACITY_INSUFFICIENT` identifies inadequate capacity.

Cancellation does not free a permit while provider cleanup still runs. Operation lookup releases
read capacity after the snapshot and provider cleanup. Definitive confirmation uses the head-write
queue while ingress stays bounded. An overload response leaves an earlier uncertain operation
unsettled. Check that change separately.

### Waits on the primary database

The writer allows three seconds to open a connection to the primary, ten seconds for a command and
500 ms for a cancellation response, whatever `runtime.connection` says. When the network to the
primary goes silent, a request already at work there waits about 13 seconds for the command and the
attempt to cancel it. A change cut off before its commit is refused. One cut off
during its commit is answered `OUTCOME_UNKNOWN`, because it may be recorded; sending the same request
again settles it. Requests that arrive during the silence are refused within about five seconds,
as `REGISTER_UNAVAILABLE` (503, `NOT_STARTED`), because admission reads the ledger head from the
primary first. The witness was not asked, so this is no witness outage: no `WITNESS_UNAVAILABLE`
event, and the `claimgrind.witness.available` gauge does not change. A read
abandoned on the silent path can delay admission for the same 13 seconds after the network
returns. PostgreSQL ends a transaction cut off in the middle after 15 seconds and frees the ledger
head, for which other writers wait until then.

### Change budgets

The supported rate for one principal is 800 changes an hour, which assumes that a busy person
records one change every 20 seconds, with room for a script beside them. Each principal's change
budget is ten times that: 8,192 small changes an hour, about 2.3 a second, and 1,024 at once. Larger
changes cost more. The budget is 64 MiB of request bytes an hour and holds 8 MiB; a change costs its
request body, and at least 8 KiB. The minimum is there because any change to a case, however small,
rewrites the search index of all that case's text.

A change the budget cannot hold is refused with `RATE_LIMITED`, phase `NOT_STARTED`, and a
`Retry-After` of at most four seconds, which the Web workspace and CLI wait out once. A sequential
batch from the CLI is therefore slowed to the sustained rate, not stopped. An integration that sends
its own requests must wait as `Retry-After` says. The budget is kept in memory, so a restart refills
it.

### Attachment transfer budgets

The service reserves at most two simultaneous attachment transfers per process and one per
principal. It refuses excess transfers immediately. The supported upload rate for one principal is
one full case of attachments (256 MiB) an hour. Each principal's upload budget is ten times that,
2.5 GiB an hour, and holds 281 MiB at once: one full case and one maximum file.

An upload is charged the file's bytes, and a change's minimum from the [change
budget](#change-budgets), when it is about to run. An upload refused before then costs nothing.
Resending an upload that was already accepted is charged again. An upload the budget cannot hold is
refused with `RATE_LIMITED`, phase `NOT_STARTED`, and a `Retry-After` naming when the budget holds
it. The budget is kept in memory, so a restart refills it. One principal therefore uploads at most
about 60 GiB a day, so moving existing claims with their attachments into ClaimGrind is paced over
time. ClaimGrind has no bulk-import capability; one would be designed with its own budget.

The total host deadline is 180 seconds and the shipped clients allow 200 seconds. Uploads are
buffered within those transfer slots before taking a write permit. After admission, byte
verification, preview classification and the installation-keyed digest of the frozen bytes run
before the ledger transaction. Acceptance reuses the keyed digest for lookup and append. Current
permissions, retained capacity, and exact equality with a decrypted matching blob are checked in the
transaction. New ciphertext is sealed there with the transaction’s encryption reservation and the
accepted case and blob identities. Downloads release the read snapshot and read permit before
sending bytes to the client.

The maximum upload body is 25 MiB plus a 65,536-byte JSON manifest and 4,636 bytes for framing.
The server uses a fixed 65,536-byte JSON request limit.
The default maximum is 26,284,572 bytes. Multipart boundaries are limited to 70 ASCII characters.
Run the configured proxy with at least those transfer sizes and deadlines. Preserve security
headers, the original host and origin, and identity encoding. Forward downloads and previews
without response transformations. The multipart reader tolerates bounded preamble, epilogue and
delimiter whitespace within the aggregate limit.

Attachment intake applies the blocked-suffix list to the canonical saved name. The list is a
decision rule used during replay. Before 1.0, changing it requires a fresh installation. Malware
scanning is the deployment operator's responsibility. Recipients control when and how they open
downloads.

CSV reserves one delivery per principal and two per process before materializing up to 4 MiB each.
At most 8 MiB of completed CSV output can be retained across the two delivery slots. Materialization
also holds its working byte buffer and the final copy while constructing each response.
The read and witness phases release storage capacity before socket delivery. The host starts an
abort at the 30-second total delivery deadline even while bytes are moving. Socket cleanup may
take longer. The delivery reservation remains owned until the host write ends. Consumers must
reject a truncated object, including one whose HTTP 200 headers have already arrived. Attachments have
independent delivery capacity, with two process slots and one per principal.

### Growth bounds and storage monitoring

Writes commit one at a time at the ledger head, and each principal has one write in progress at a
time. On a development host, one sequential client committed about 40 changes a second and the
writer about 85 to 89 a second with 10 to 100 concurrent writers. Treat these figures as an order of
magnitude, not a guarantee. A JSON request body is at most 65,536 bytes, an attachment at most 25
MiB, and a case retains at most 100 attachments and 256 MiB of them. The number of cases is not
limited.

These are the most one principal was measured or calculated to add, in GiB an hour. The same
principal can cause all three at once:

| Cause | Stored | Write-ahead log | Limit |
| --- | --- | --- | --- |
| Changes | 1 | 4.5 | [Change budget](#change-budgets) |
| Uploads | 2.6 | 2.7 | [Upload budget](#attachment-transfer-budgets) |
| Reads | 0.6 | 1.1 | None by the hour; only what one principal can have in flight |
| Together | 4.2 | 8.3 | |

The figures for changes multiply the largest growth measured for one change, on cases filled with
random text, by the budget. Those for uploads do the same with 25 MiB files.

Every read that is answered adds one event to the [disclosure trail](#disclosure-trail), kept for 24
months. The figures for reads take the fastest rate measured, about 310 reads a second. That was one
principal repeating the smallest request, `context`, against the in-process test server. Through the
evaluation stack with the streaming edge, the same principal got at most 152 a second, or 88 pages of 50
cases a second; on a busier host with more cases it was about 90 and 35. Your host may serve more or fewer.

There is no budget for reads, because it would hardly slow a disk filling up. To recognise an account
that reads far more than people do, compare its events in the trail with these:

| Who reads | Events an hour | |
| --- | --- | --- |
| Settings page, open and untouched | 600 | Measured |
| List of cases or reminders, open and untouched | 900 | Measured |
| Accounts and access, open and untouched | 1,200 | Measured |
| Case page, open and untouched | 1,500 | Measured |
| Person who does something every 15 seconds | about 1,600 | Measured |
| Person who does something every 5 seconds | about 2,500 | Measured |
| One principal reading without pause | up to 547,000 | Measured |

| `claimgrind case list --all` | Events | Time | |
| --- | --- | --- | --- |
| 2,000 cases | 40 | 2 to 3 seconds | Measured |
| 8,179 cases | 164 | 4 to 7 seconds | Measured |
| 200,000 cases | 4,000 | about half an hour | Calculated |

They were measured on 27 December 2026 on an Apple M4 Mac with Docker Desktop, over 15 seconds to two
minutes, and scaled to an hour. The time for 200,000 cases adds up the times of single statements. An
event takes about 560 bytes with its indexes for the smallest read and 1,400 for a page of 50 cases.
With `--format csv` one event more is recorded. Each change in a CLI batch adds one for the check of the
account.

The budgets slow a disk filling up; they do not prevent it. Several principals add up, and nothing
expires soon enough to help. PostgreSQL reuses old write-ahead log files, but where archiving is on
every file is also kept in the archive for as long as you retain it.

Monitor the free space and growth rate of the PostgreSQL data and WAL volumes, of any WAL archive,
and of the recovery witness's, and alert while there is room for at least a day at the rates above.
Disable an account that grows the register without reason. Erasure does not return space that row
versions, WAL or backups still hold.

### Request floods

The server bounds the requests each client, principal and process has in flight and refuses the
excess at once. A refused request still costs processing in the process that refuses it. In one
in-process measurement, a client that resent refused writes at once, about 50,000 to 90,000 requests
a second, raised another principal's 99th-percentile write latency to five to ten times its
unloaded value. A per-client request-rate limit at ingress left it at five to nine times, so the
server does not try to absorb floods. Protect against request-rate and volumetric floods in the
proxy in front of the server, beside the [sign-in budget](#request-admission). The evaluation
Compose stack has no such proxy: its edge is the ClaimGrind front, which has no request-rate limit.

## Browser preferences and assets

Settings owns language, regional format, green/blue accent and light/dark/system preferences, including
the sign-in dialog. The [browser preferences store](../web/src/presentation/preferences.ts) owns the
storage key and format. When saved preferences cannot be read, ClaimGrind shows a notice and uses
browser defaults. Changes apply to the current session until you
choose **Reset saved preferences**, which replaces the unreadable preferences with your current
session choices. Direction, contrast and forced-colour preferences remain effective.
These choices do not alter facts, business dates or rights.

Publish the entire frontend build directory, including the private `public-assets.json` inventory.
Startup verifies and captures the workspace and sign-in recovery documents, legal notices and source
archive, build assets and catalogs listed in the inventory. Replace the complete matching asset
set and restart the host to serve it. A tab still using a different bundle may need to reload to
request the assets listed by the replacement host.
Only verified assets without Set-Cookie receive immutable public caching. Build-bound catalogs
are content-addressed and use strong ETags. HTML, authentication, APIs, refusals and fallback routes
remain no-store. Startup refuses a missing catalog or a mismatched manifest. Failed language
activation keeps the working language and offers reload. Startup, deferred workspace views and
sign-in recovery also offer reload when the current tab's assets are unavailable. Reload leaves the identity-only
recovery journal available. A discarded request body cannot be reconstructed.

The PDF viewer at `/attachment-preview/viewer` serves a startup-verified document with its own
Content Security Policy (CSP). The workspace requires Trusted Types for script sinks and disallows
creating policies. The service sends `Cross-Origin-Embedder-Policy: require-corp` and a Permissions
Policy that disables unused browser features. For a public origin it sends HSTS for two years
including subdomains (`max-age=63072000; includeSubDomains`); for `localhost`, its subdomains and IP literals it sends none, because the
browser would apply it to every other service on that host name. Proxies must forward these
headers unchanged, including the viewer's separate CSP.

The Linux server accepts TLS 1.3, and TLS 1.2 only with forward-secret AEAD suites (ECDHE with
AES-GCM or ChaCha20-Poly1305), over HTTP/1.1 or HTTP/2. TLS 1.2 remains because .NET on macOS
negotiates TLS 1.3 only through a TLS stack that is not yet reliable, and the macOS CLI is a
supported client. A proxy in front of the server must not offer weaker settings. The front refuses
TLS renegotiation, and answers only the TLS server name of its origin's host: the handshake fails for a connection that
names another host or, for a host name origin, names none. An origin
at an IP address answers only connections that send no server name, as clients do for an address.
The sign-in correlation and nonce cookies are `__Host-` cookies, so no subdomain can set them.
ClaimGrind supports no provider-initiated sign-out: `/signout-oidc` is an ordinary workspace path
that ends no session. The session cookie is
`SameSite=Strict`; a link from another site opens the workspace, which then restores the session.
Each preview runs in a fresh opaque-origin sandbox with access to the selected PDF and the renderer
resources relayed by the workspace. The viewer's CSP permits its in-frame worker and WebAssembly
image decoders. A compromised viewer could navigate its own frame and send data to an external host.
The workspace transfers the file over a private message port, and a navigated frame receives no
further data.

## Continuous verification

The writer checks the register with `claimgrind_auditor`, a login that can read accepted history
and its projections and can only record a divergence. It cannot write, lock the ledger head,
resume maintenance or read the seal key, sessions or browser flows.

- Before it accepts requests, and then every `CLAIMGRIND_AUDIT_AUTHORITY_SECONDS` (default 300,
  1–3600), it checks that every person and role assignment equals the person folded from accepted
  history. The cost grows with the number of people, not with history. If this check cannot run at
  startup, the writer does not start. It also runs within seconds of the writer observing that a
  pause ended, however it ended.
- With the recovery witness configured, the same check confirms that the register still holds the
  ledger position the witness anchored and that the primary has not flushed less than a position
  it acknowledged, then anchors the current ledger head at the witness. A register rolled back
  behind the anchor, as by a volume or snapshot restore outside
  [Backups and restore](#backups-and-restore), is reported as `LEDGER_ANCHOR`, whatever WAL was
  written since. Each disclosure and digest acknowledgement also anchors the committed head, so a
  rollback is detected if it loses any write the witness acknowledged in either way. The pause stops
  changes. A register that is really behind also serves no case, because the witness refuses its
  acknowledgements, and each start finds it again from the witness.
  It also confirms that the disclosure trail still holds the newest position the witness anchored
  in its current trail generation, with the hash the witness recorded; a trail rolled back behind
  it, or cut past it, is reported as `DISCLOSURE_ANCHOR` before the writer is ready. Only retention
  pruning removes that position legitimately; the trail then passes only when its oldest row is a
  signed pruning boundary recorded before the retention cutoff. Older trail history is checked only
  by the full verification.
- Every `CLAIMGRIND_AUDIT_FULL_HOURS` (default 24, 1–168) it runs the full verification. Each
  completed run, passed or diverged, is recorded in `claimgrind.full_audits` with the ledger head
  it covered and its finding, and signed with the ledger signing key; the next run is due that
  interval after the last record, so restarts do not postpone it. A writer runs the full
  verification at once when it starts with no record, an overdue one, one whose signature does not
  verify (`auditScheduleUnverified`) or one whose head is not in the ledger
  (`auditScheduleBeyondLedger`). Recording a run never resumes a pause. This interval bounds how
  long a change to disclosure trail history older than its newest anchored position can go
  undetected.
- Every digest is authorized only for an address that equals the recipient's accepted history.

Each run writes one event to standard error: `auditPassed`, `auditUnavailable` with the check and
error type, `auditScheduleUnverified`, `auditScheduleBeyondLedger`, or `auditDiverged` with the check, the finding and the maintenance generation. For
`LEDGER_ANCHOR` found by the authority check, `breach` names the condition: `ENTRY_MISSING` or
`ENTRY_DIFFERS` (the register does not hold the anchored entry), `PRIMARY_BEHIND` (the primary has
flushed less than it acknowledged), `OTHER_LEDGER_KEY` or `NOT_ENROLLED`. A
divergence is recorded permanently in `claimgrind.divergences` and pauses register writes in the
same transaction, as [register-write maintenance](#register-write-maintenance) describes; further
detections keep the same pause. Alert on `auditDiverged`, `auditUnavailable` and both `auditSchedule*` events. To recover,
investigate the finding with `verify` against a trusted checkpoint, rebuild or restore as the
evidence requires, then take over the pause with its generation and pause ID from `status` and
resume. Nothing resumes automatically.

The writer also writes `securityEvent` lines to standard error, each with `event`, `count` and
`correlation`. Each event kind writes at most one line a minute; occurrences in between are counted
on one line once that minute ends, and a stop writes what is held back. `ACCESS_REQUEST_UNVERIFIED`
counts stored access requests that a read omitted because they did not verify.
`HISTORY_GAP_ACCEPTED` is written at the startup check and at each full verification while the
recovery witness lists a restore accepted under a recorded gap; its `details` name each one's
`activation`, `activatedAt`, `reason`, `waivedSequence`, `waivedHash` and `waivedDisclosures`.
`ANCHOR_CORRECTED` is written at the same points for each correction of the witness anchor; its
`details` name each one's `correction`, `correctedAt`, `waivedSequence`, `waivedHash` and
`waivedDisclosures`, but not the owner's reason. A line held back within its minute lists each
distinct gap or correction that the checks it counts listed, in the order first seen, including one
a later check no longer lists; its `count` adds up the listed items. `WITNESS_UNAVAILABLE` is written once when the
recovery witness stops answering and `WITNESS_RECOVERED` once when it answers again, with
`durationMs` and `refused`, the replies refused or sent unanchored meanwhile; a line that covers
several recoveries adds them up. `PEER_SHARES_WRITER_USER` is written once at startup when the
admitted front user is the writer's own. `IDENTITY_TRUST_LOST` is written once each time issuer
discovery or signing keys the writer had trusted are refused; its `details` give each distinct
`cause` the line counts, in the order first seen, one of
`DISCOVERY_NOT_FOUND` (such as a lost realm), `DISCOVERY_REFUSED`, `ISSUER_CHANGED`,
`METADATA_INVALID`, `KEYS_REFUSED`, `KEYS_INVALID` or `TLS_REFUSED`; trust established again resets
it. `PERSON_DIVERGED` is written once per person while the writer runs when a request finds that
person's stored sign-in, enabled state, credential boundary or roles differ from accepted history;
its `details` give the `actor` ID, and that person's requests are refused. `SECOND_FACTOR_MISSING`
counts browser sign-ins and CLI requests that proved no
[second factor](#second-factors); it names nobody. A few are normal while people set one up. Many after
a change at the provider mean that it no longer states the methods. `APPROVAL_USED` counts the
[approvals](#approvals) with which a change was recorded or the disclosure trail was opened, and
`APPROVAL_REFUSED` those that did not count for the request they came with; a request without one is not
counted. A page read later under the same approval is not counted either, nor is a proof that has ended,
but one that fails its check is, as `UNVERIFIED`. Their `details` give the
`operation` of a change or the `approval` ID of a read, the `actor` ID, the `command` or read and, when
refused, the `cause`: `UNVERIFIED`,
`SECOND_FACTOR_MISSING`, `EXPIRED`, `OTHER_PERSON` or `OTHER_REQUEST`. A held line names at most 100
refused ones and counts them all. `PROVIDER_SIGN_OUT` counts the messages about a sign-out at the
identity provider that ended browser sessions here; its `details` give the number of `sessions` and
the `actors`, the IDs of their accounts, if they had any. `PROVIDER_SIGN_OUT_REFUSED` counts the
messages that proved to be no such thing and ended nothing, with each distinct `cause`: `UNREADABLE`,
`TYPE_REJECTED`, `ALGORITHM_REJECTED`, `KEY_UNKNOWN`, `SIGNATURE_INVALID`, `ISSUER_REJECTED`,
`AUDIENCE_REJECTED`, `TIME_REJECTED`, `EVENT_MISSING`, `NONCE_PRESENT`, `IDENTIFIER_MISSING` or
`NOBODY_NAMED`. Anyone can send such a message, so refused ones alone are no alarm; after a change at
the provider they show what it now does differently. Alert on
`ACCESS_REQUEST_UNVERIFIED`, `WITNESS_UNAVAILABLE`, `IDENTITY_TRUST_LOST`, `PERSON_DIVERGED` and
`PEER_SHARES_WRITER_USER`; treat `ISSUER_CHANGED` as a possible compromise or misconfiguration, not an
outage; confirm each
`HISTORY_GAP_ACCEPTED` activation and `ANCHOR_CORRECTED` correction against your records.

`verify` needs no administration authority: any login that owns nothing may run it, including the
auditor's.

### Correcting a witness anchor

The witness refuses to move its anchors backwards: a lower ledger position, another hash at the
anchored one, a flushed position below one it acknowledged, or a digest authorized more than a day
from the witness's own date. After a rollback outside the restore procedure, reads stay refused and
every authority check reports `LEDGER_ANCHOR` until an operator corrects the anchor. Every
acknowledgement carries an HMAC under a key derived from the ledger signing key, which the witness
received at enrollment, so a stolen witness runtime credential alone cannot acknowledge anything or
raise the recorded flushed position. The witness also pins the ledger public key the register
enrolled with; a register that pins another key fails the authority check and `verify` with
`LEDGER_ANCHOR`.

Correct an anchor only after the investigation has accepted the register's current history, for
example after verifying it against a trusted checkpoint. Read the ledger `position` from `status`,
and the disclosure trail's newest position as the administration login with
`SELECT id FROM claimgrind.disclosure_head`. Then, as `claimgrind_witness_admin` on the witness
database, run:

```sql
SELECT claimgrind_witness.correct_anchor(
    '<installation-id>', '<reason, 1 to 500 characters>', <sequence>, decode('<entryHash>', 'hex'),
    <disclosure-head-id>);
```

The witness records every correction permanently in `claimgrind_witness.corrections`, with the
prior anchors, the kept trail position, the login and the time. The correction starts a new witnessed
disclosure trail. `verify` keeps checking the earlier trail's positions up to the kept one, so a
trail that lacks one of them fails with `DISCLOSURE_ANCHOR`, and lists the correction in `notices`
on every run as `ANCHOR_CORRECTED`, with its reason, the anchor it replaced and `waivedDisclosures`,
the number of acknowledged positions past the kept one. Then resume the paused register as above.

## Verification and reconstruction

Ordinary live checks authenticate the roots and selected facts they consume, with scalar projection
agreement for money and next due. They do not prove that the database supplied a complete child set.
Their bounded acquisition does not replace complete replay, verification, reconstruction or trusted
checkpoint custody, and aggregate queries can still scan a growing history.

Accepted writes serialize at one ledger head. Verification replays retained requests through the same
Domain decisions, using each entry's stored business date and authority at that position. It checks
hashes, commitments, installation format, erasure, effects, projections and the head. Rebuild writes
the replayed state as projections. It prepares and checks the replay in a repeatable-read snapshot.
Attachment evidence is read in bounded pages ordered by accepting position in that snapshot.
Publication rechecks the active pause, head, expiry frontier, key admission and recovery
publication generation before replacing and reading back projections in one transaction. If the
preparation is stale, inspect status and rerun with current evidence. After a lost acknowledgement,
inspect the trusted checkpoint, maintenance and publication generation before any further action.
Replay supplies the environment for each recorded operation and checks reproduced part changes. Erased history is checked from retained inputs and available facts,
including owner/compartment consistency; cleared private values cannot be reconstructed. First-execution
windows and present maintenance are not replayed.

A role assignment that could never be admitted can indicate projection corruption. A revocation of such an assignment fails with a storage integrity error before changing history. Verify against a trusted checkpoint and use the maintenance rebuild when only the projection has diverged.

Unknown stored task, role or principal-kind tokens are corruption. SQL keeps structural and erasure
checks; record decoding and verification check vocabulary and meaning. VERIFIED and DIVERGED are
structured results; provider failures remain failures. A checkpoint contains `installationId`,
`operationSequence`, `operationHash` and the nullable full-precision `expiredBefore` frontier. A matching
older prefix is accepted in newer verified history; a foreign installation, missing or changed prefix,
or insufficient restored expiry frontier refuses. Restore admission requires maintenance, preserves
accepted history and cannot lower the frontier.
See [Integrating](integrating.md) for results and [Support](../SUPPORT.md) for redacted reporting.

A healthy register returns `PROJECTIONS_CURRENT` after checking the fence. This path leaves both
the projections and the recovery publication generation intact. For damaged projections, the
command streams rows into transaction-local tables before acquiring the head. The live
replacement uses one delete and one insert per derived table, then verifies the live result
before committing. Existing MVCC readers keep their snapshot.

Table replacement, constraints, principal locks and readback still process installation data
while the head is held. Plan maintenance for that work.

### Repair exact attachment payloads

Use the protected attachment finding from `verify` to identify the case, blob and accepting
position. Use independently retained bytes and the administration connection during active maintenance.
Keep the payload file, checkpoint and command output private. The repair checks live retention,
the accepted descriptor and the supplied bytes, then encrypts the replacement and verifies
readback. It preserves the original accepting position. Damage to accepting history, identity
or references requires restore. A retained erasure cannot be reversed by payload repair. Verify
against the trusted checkpoint before resuming traffic.

## Licensing and modified deployments

Keep the delivered license, project/commercial notices, dependency notices and `SOURCE.tar.gz`
with each application. The web source link must work without login. Before each Compose/image build,
run `bash eng/source-archive.sh SOURCE.tar.gz`. The SDK, Web and identity asset stages run on the build
platform. The runtime and identity images use the requested target platform. The server offers its
packaged archive at `/SOURCE.tar.gz`.
A fresh evaluation realm imports nine login languages and sets the `claimgrind` theme for its account page and for the sign-in of both the web and CLI clients.
The evaluation image preserves the Simplified and Traditional Chinese script choices when Keycloak matches login languages.
Keycloak keeps existing realm settings on restart. Operators of external issuers control their own login appearance. For a modified deployment,
rebuild the source archive and include all additional Corresponding Source required by the license;
do not point users only to an unmodified upstream release. See the [project notice](../PROJECT-NOTICE.md).
