# Getting started

This walkthrough creates a separate local evaluation installation with an owner and case roles, records
one synthetic case and finds its worklist row. Use fictional data with the supplied evaluation certificates
and identity configuration. Read [Operations](operating.md) before using real data.

## Prepare your tools

Use macOS or Linux with Git, Bash, Docker with Compose, and the Node version in
[`.node-version`](../.node-version). Downloads need network access. With the NSS utility
`certutil`, configuration creates the isolated trusted Firefox profile automatically. Otherwise it
prints the commands to run after installing NSS tools. The Playwright browser fallback needs the
npm version in [`web/package.json`](../web/package.json). Building the optional CLI needs the
.NET SDK in [`global.json`](../global.json).

The [released CLI archives](operating.md#install-from-release-artifacts) support musl Linux x64
and ARM64, and macOS ARM64. The browser workspace is available independently of the CLI.

For certificate setup, put an OpenSSL with `x509 -copy_extensions` on PATH. On macOS, select a
compatible OpenSSL earlier on PATH if the system LibreSSL lacks this option.

Choose a new absolute checkout path:

```sh
claimgrind_source="$HOME/claimgrind-first-run"
git clone https://github.com/resoltico/claimgrind.git "$claimgrind_source"
cd "$claimgrind_source"
```

## Start a fresh installation

Choose an absolute configuration path that does not exist, an IANA business zone and two unused loopback
ports. This example uses 7443 and 7444. The zone becomes immutable at initialization. Do not reuse an
existing database, configuration directory or volume.

If you are working from a source offer extracted with private file permissions, apply the
[production database input modes](operating.md#install-from-release-artifacts) and restore the
evaluation witness and identity database input modes before running Compose.

```sh
chmod 0644 db/witness.sql deployment/witness-hba.conf deployment/identity-db-hba.conf
chmod 0755 deployment/witness-roles.sh deployment/identity-db-roles.sh
```

```sh
claimgrind_config="$HOME/claimgrind-first-run-config"
bash deployment/configure-local.sh "$claimgrind_config" "Evaluation owner" Etc/UTC 7443 7444
bash eng/source-archive.sh SOURCE.tar.gz
docker compose --env-file "$claimgrind_config/compose.env" -f deployment/compose.yaml run --build --rm administration
docker compose --env-file "$claimgrind_config/compose.env" -f deployment/compose.yaml up -d
docker compose --env-file "$claimgrind_config/compose.env" -f deployment/compose.yaml ps -a
```

The `administration` service runs only when you name it: `up` never uses the administration login.
The initializer records the first owner, profile and evaluation roles in one transaction. Its operation
ID is minted during initialization, so generated configuration has no dispatch deadline. A nonempty
database refuses initialization; inspect `claimgrind-server status` after an uncertain result.

Require a successful initializer exit before `up`, then a healthy Web service; repeat `ps -a` while startup is in progress.
Web is the HTTPS front; the `writer` service holds the database logins, keys and sign-in, and Web
relays to it. The evaluation Compose startup waits for the witness and the identity provider before starting the writer;
`identity-import` stays listed as exited once it has loaded the realm. The HTTPS host
reports local readiness separately from [identity readiness](operating.md#access-review-and-sessions).
Web and the identity provider share an internal network of their own, on which the provider
[reports sign-outs](operating.md#sign-outs-at-the-provider). PostgreSQL has no host port and the identity management listener listens on container loopback. The service uses a read-only root/configuration, bounded temporary
storage and a protected persistent key ring. Tickets live in PostgreSQL.

Configuration generation refuses existing paths and paths containing carriage returns or line feeds.
Initialization refuses unsupported schemas unchanged. Keep the database and key ring together under the
[session policy](operating.md#access-review-and-sessions).

## Trust the evaluation certificate

### Firefox

Configuration creates `$claimgrind_config/browser-profile` and imports only this installation's public
CA when `certutil` is available. Check its isolated SSL trust:

```sh
certutil -L -d "sql:$claimgrind_config/browser-profile"
```

Require `C,,` for `ClaimGrind evaluation CA`. If setup reported missing `certutil`, install NSS tools and
run the exact quoted commands it printed first. No system trust store is changed. Evaluation leaves
expire after 30 days and the CA after 31 days; retain hostname and certificate checks.

Use an installed Firefox. On Linux, for example:

```sh
firefox --no-remote --profile "$claimgrind_config/browser-profile" https://claimgrind.localhost:7443/
```

On macOS, the usual installed application is:

```sh
/Applications/Firefox.app/Contents/MacOS/firefox --no-remote \
  --profile "$claimgrind_config/browser-profile" https://claimgrind.localhost:7443/
```

If Firefox is not installed, the locked Playwright Firefox is the fallback. It uses the same isolated
profile; on Linux its dependency installation may require administrator access:

```sh
export PLAYWRIGHT_BROWSERS_PATH="$claimgrind_config/browser-runtime"
npm --prefix web ci
if [ "$(uname -s)" = Linux ]; then
  (cd web && npm exec -- playwright install --with-deps firefox)
else
  (cd web && npm exec -- playwright install firefox)
fi
claimgrind_firefox="$(cd web && node --input-type=module -e 'import { firefox } from "playwright"; console.log(firefox.executablePath());')"
"$claimgrind_firefox" --no-remote --profile "$claimgrind_config/browser-profile" https://claimgrind.localhost:7443/
```

### Chrome or Chromium

In a browser with [Chrome Certificate Manager](https://github.com/chromium/chromium/blob/main/net/data/ssl/chrome_root_store/faq.md#whats-the-chrome-certificate-manager),
open `chrome://certificate-manager`, select **Local certificates**, then **Installed by you**.
Under **Trusted Certificates**, choose **Import** and select this installation's
`$claimgrind_config/ca.pem`. Import the public CA certificate, not the server certificate bundle.
Its name constraints admit only `localhost` and its subdomains and exactly `postgres`,
`witness` and `identity-db`. It expires after 31 days, and setup deletes its private key after issuing the stack
certificates. A CA imported from a configuration created before this release has no such limits
and a retained key: remove it from **Installed by you** and create a new configuration.

Open both `https://claimgrind.localhost:7443/` and `https://identity.localhost:7444/realms/claimgrind`
using the ports chosen above. Both must load without a certificate warning. Keep certificate and hostname
checks enabled; do not use certificate-error bypass flags. The two names keep
each service's cookies apart from those of other local applications. If browser policy prevents importing the CA,
use the isolated Firefox profile above or obtain administrator-managed trust.

This manual path changes browser trust, unlike the isolated Firefox profile created by setup.
When it is no longer needed, remove only this installation's CA from the same **Trusted Certificates**
list. Use its SHA-256 fingerprint to distinguish roots with the same name:

```sh
openssl x509 -in "$claimgrind_config/ca.pem" -noout -fingerprint -sha256
```

## Sign in and open Cases

Open Cases at `https://claimgrind.localhost:7443/cases` in the trusted browser chosen above. A fresh visit opens
the identity provider directly. Sign in as `owner`. Read its generated password and one-time code
locally from `owner-login.password` and `owner-login.code` in the configuration directory. Keep credentials out of
commands, logs and public reports. The identity provider is
`https://identity.localhost:7444/realms/claimgrind` for these example ports.

Both serve the first sign-in only. The identity provider asks for a new password of at least
15 characters and has you enrol an authenticator app. ClaimGrind then says that a second factor is
required, because the one-time code is none: sign out and sign in again with the new password and the
app's six-digit code. Keep the new password in a password manager.

Have the authenticator app at hand before you enter the one-time code, which works once. If you close
the page before the app is set up, the provider refuses the password with "You cannot sign in: a
credential must be set up first". Then [reset the sign-in](operating.md#reset-a-persons-sign-in) of `owner`:

```sh
node deployment/reset-sign-in.mjs "$claimgrind_config" owner --authenticator-app
```

Register a passkey right after, under **Signing in** at `/realms/claimgrind/account` on the identity
address, and use **Sign in with Passkey** from then on. Keep the authenticator app, or add a passkey on
another device: then a lost phone does not lock you out. See
[Second factors](operating.md#second-factors).

At the first start the one-shot `identity-import` service loads the realm into the identity
provider's own PostgreSQL database and deletes `identity-import/claimgrind.json`, which holds the
client secrets. The identity provider never reads that directory itself.

The evaluation owner already has installation-scope CASE_HANDLER, PAYMENT_RECORDER and DATA_STEWARD
roles. Open Cases directly after sign-in. OWNER alone administers authority; the evaluation grants add
case work, payment entry and stewardship rights. ClaimGrind roles remain separate from identity-provider membership.

## Record a case and find its row

On a phone, use the plus button in the app bar to open a case. After recording it, use **View receipt** in the feedback banner.

Choose **Open a case**. The register assigns a reference when you record the case. Add optional facts
and party rows. Use observed dates at or before the current business date.

| Input | Value |
| --- | --- |
| Incident | Today in the installation business zone |
| Received | Today in the installation business zone |
| Country | LV |
| Claimant | Synthetic claimant |
| Insurer | Synthetic insurer |
| Claimed amount | 100.00 |
| Currency | EUR |

Leaving an optional field blank omits it. Enter claimed amount and currency together, or leave both
blank. Use the Claimant and Insurer roles for the party rows.
Incident description is optional; use it for a short account of what happened. Review the proposed
facts and choose **Open a case**. The case workspace shows the outcome. Choose **View receipt** for
the recorded details and copy the case reference. Follow the **Cases** breadcrumb and search for
that reference. Its row shows the claimant, claimed amount, headline and work attention.
**Needs attention** includes the new case. **Mine** includes it only after responsibility is explicitly
assigned to your account.

## Plan the next reminder

A newly opened case needs a next reminder. In Reminders, choose
**Add reminder**, enter a single-line action and a planned date, review and confirm. Past and future
planned dates are allowed. Creating a reminder preserves the case's financial facts.

Use the Work panel to record responsibility or an optional Handling summary. Assigning
responsibility does not grant access. Overdue, Today and Upcoming labels use the installation's business
date, which appears with the reminder. A past-due reminder remains Pending until someone explicitly
completes, cancels or reschedules it. When you complete the reminder, confirm the date the action was done.

[Case work](case-work.md#plan-case-work) explains multiple reminders, complete-and-plan-next, decisions,
payments and correction. [Integrating](integrating.md#recover-an-uncertain-change) explains recovery from
interrupted submission.

## Optional CLI setup

The CLI needs the pinned .NET runtime. If it is installed under `~/.dotnet`, set DOTNET_ROOT to that
directory and include it in PATH. Keep architecture-specific runtime roots consistent with your machine.

Keep the complete publish directory together. In a terminal using the same checkout and configuration
paths, publish the CLI with the pinned SDK and select the ready public profile generated by setup:

```sh
dotnet restore src/ClaimGrind.Cli/ClaimGrind.Cli.fsproj --locked-mode
dotnet publish src/ClaimGrind.Cli/ClaimGrind.Cli.fsproj --configuration Release --no-restore \
  --output "$claimgrind_source/artifacts/local-cli"
export PATH="$claimgrind_source/artifacts/local-cli:$PATH"
claimgrind() {
  XDG_CONFIG_HOME="$claimgrind_config/cli" \
    XDG_STATE_HOME="$claimgrind_config/cli-state" command claimgrind "$@"
}
claimgrind configure --show
claimgrind case list
```

Use the generated public CA, not its private key or a client secret. CLI PKCE opens the system browser;
if that browser does not trust the evaluation CA, copy the complete authorization URL into the trusted
browser chosen above and finish login there. The one-use 127.0.0.1 callback uses HTTP; service and issuer
traffic stays HTTPS.
Tokens remain process-local. Mutation recovery identities stay in the isolated state directory selected
above. Keep authorization URLs out of logs. Use `claimgrind shell` for multiple
commands with one sign-in. Type `case list`, then `exit`. The generated reference appears in the list.
Use that reference with `case get` to open your case from the CLI. The shell keeps history and
access/refresh tokens in memory, discards tokens after 15 idle minutes and writes no history file.

The `shell` command requires an interactive terminal and interactive sign-in. Redirected stdin or
automation mode returns usage status 64. Use `batch` for piped requests.

Offline `help`, `help configuration`, `help call`, `help delivery` and `help case open` need no
credentials. `--dry-run` validates offline and may omit a version; incomplete drafts cannot be sent. The service
still checks current business rules and rights.
Use `claimgrind help` for flags and choices, and [examples](../examples/README.md) for synthetic
requests. In a terminal, interactive review can fetch the revision for an existing case. Automation
supplies `--expected-revision` where command help requires it. Payments are independent of any
reviewed case version.

## Set up a CLI automation profile

The evaluation realm creates the service client `claimgrind-service`. The client credential is in
`$claimgrind_config/service-client.secret` with mode 0600. Create an isolated automation profile using
the same public CA, the service origin and the exact issuer identifier published by the provider.

```sh
claimgrind_automation() {
  XDG_CONFIG_HOME="$claimgrind_config/automation-cli" \
    XDG_STATE_HOME="$claimgrind_config/automation-state" \
    CLAIMGRIND_OIDC_CLIENT_SECRET_FILE="$claimgrind_config/service-client.secret" command claimgrind "$@"
}
claimgrind_automation configure --service-url https://claimgrind.localhost:7443 \
  --issuer https://identity.localhost:7444/realms/claimgrind \
  --client-id claimgrind-service --auth-mode automation \
  --service-trust-root-file "$claimgrind_config/ca.pem" \
  --oidc-trust-root-file "$claimgrind_config/ca.pem"
claimgrind_automation configure --show --format json
claimgrind_automation people requests submit
```

Sign in to the Web workspace as the evaluation owner and admit the service account from
[Access requests](people-and-access.md#handle-access-requests). Grant only the roles the automation
needs. After admission, use `claimgrind_automation context --format json` to check the account and
its scope. If it reports `SIGN_IN_REQUIRED`, follow the [automation retry instructions](integrating.md#post-a-command).

## Stop and retain data

```sh
docker compose --env-file "$claimgrind_config/compose.env" -f deployment/compose.yaml down
```

This removes this project's containers and networks while retaining its database, witness, identity database and writer key-ring
volumes. The key-ring volume binds to `key-ring` in the configuration directory. Preserve that directory
and the retained volumes together if you intend to restart: run the same `up` command. Running the
initializer again finds the existing installation and skips initialization. The realm file is imported
once and then deleted, so a configuration cannot start again without its identity database: at its next
start the identity service stays unhealthy and names the missing realm. A running identity service may keep
serving its cached realm until then. Configure a new directory instead, or restore the identity database
from backup and restart the identity service. To discard an entirely disposable installation,
remove only its own labelled volumes after confirming they are no longer needed. Host-wide prune commands
can remove unrelated work. On Linux, configuration hands its `postgres`, `witness`, `identity-db`, `identity` and `front` folders to the
container users, so removing the configuration directory needs root (or a root container) for those folders.

The [Compose restart smoke check](../eng/compose-restart-smoke.sh) uses a separate temporary
installation. It removes its Docker resources and temporary files on exit. If Docker teardown
fails, the check reports the error and keeps the temporary configuration for recovery.

For startup or login problems, inspect this project's status and private diagnostics. Check ports,
certificate trust/expiry, private-file permissions and the pinned tools. See [Support](../SUPPORT.md) for
redacted reporting and [Operations](operating.md) for backups and erasure limits.
