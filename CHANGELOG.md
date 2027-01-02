# Changelog

## [Unreleased]

### Action required

- Set up a fresh installation and a fresh recovery witness; a 0.5.0 register and its witness are refused ([details](docs/operating.md#install-a-fresh-register)).
- Set `ssl_groups=X25519MLKEM768` on your own register and witness servers; owner commands refuse one without it ([details](docs/operating.md#key-exchange-with-the-databases)).
- Give a database server of your own TLS 1.3; ClaimGrind no longer connects with TLS 1.2 ([details](docs/operating.md#postgresql-database-profile)).
- Check scripts that read `claimgrind-server` exit codes: a malformed command exits 64, not 2, a cancelled one 130, not 3 ([details](docs/operating.md#replies-and-faults-of-the-host-commands)).
- If someone loosened the evaluation realm's limits on codes, lockout or passkey addresses, put them back; `reset-sign-in.mjs` now refuses it ([details](docs/operating.md#reset-a-persons-sign-in)).
- If someone switched on registration or password reset in the evaluation realm, switch it off; `reset-sign-in.mjs` now refuses it ([details](docs/operating.md#reset-a-persons-sign-in)).

### Changes

- The evaluation stack's provider no longer offers signing in another device with a code, which none of ClaimGrind's clients may use.
- The options of a `claimgrind-server` administration command may stand in any order, and a refusal names the option at fault.

### Fixed

- An administration command that is cancelled, loses its connection or fails unexpectedly after its first commit answers `OUTCOME_UNKNOWN`.
- An owner command that is cancelled or loses its connection while it reserves encryptions no longer answers `DATA_KEY_INVALID`.
- Owner commands answer `ENCRYPTION_BUDGET_EXHAUSTED`, not `DATA_KEY_INVALID`, when the encryption generation is full ([details](docs/operating.md#replies-and-faults-of-the-host-commands)).
- An owner command that cannot agree on TLS with a database answers `UNSAFE_TRANSPORT`, not `UNAVAILABLE`, which asks for another try.
- `initialize` with a witness refuses a database that runs without `fsync` before it initializes anything, not afterwards.
- The supplied database access rules let `pg_basebackup` run inside the container, as the backup guide asks ([details](docs/operating.md#backups-and-restore)).
- A witness anchor correction with a reason that `verify` cannot report is refused; it could make every later `verify` fail.
- A divergence that a rebuild, restore admission or attachment repair finds no longer claims a verification time of 0 ms.
- A page whose request was refused for an outdated security token goes on with the new one and keeps typed text ([details](docs/web-ui.md#when-a-session-ends)).
- If ending your browser sessions is refused and the session cannot be checked, the page stays instead of giving way to an error.
- Settings keeps its Close button and no longer closes by itself when you open it while a page is still loading, or from an unknown address.
- Two lists on a page that show the same data no longer report a failed refresh because one cancelled the other's request.
- When your access does not cover the access history or access requests, the page data now names the role you need, as it does for other lists.
- Reminders, the case report and an action on a case keep their own heading when your access does not cover them, instead of "Cases".
- A new evaluation stack accepts an authenticator code up to 30 seconds early or late, such as one that changed while you typed it ([details](docs/operating.md#second-factors)).
- An attachment transfer sent right after the reply to an upload, or to a refused transfer, is no longer refused as busy.
- The evaluation stack's sign-in page names ClaimGrind and uses one word for signing in, in every language; Latvian texts in Web and the CLI now use that word too.
- The evaluation stack's sign-in pages, passkey errors included, no longer show English texts in the other languages.
- The evaluation stack's account page at the provider shows its texts in every offered language, in ClaimGrind's words, except a few that Keycloak fixes ([details](docs/operating.md#second-factors)).
- The evaluation stack's sign-in pages call the code of an authenticator app an authenticator code; only the operator's code is a one-time code.
- The evaluation stack's sign-in pages after the first one no longer scroll sideways on a phone.

### Contributors

- Install Node 26.15.1; the frontend checks and builds refuse another version.
- The lint tooling uses minimatch 11.0.33, which fixes GHSA-69rp-mmxg-f33g, GHSA-p9q2-3w37-w9wr and GHSA-x3pc-7mcg-p4r2. ClaimGrind ships none of it.
- Run `python3 eng/compose_smoke.py` where you ran `eng/compose-restart-smoke.sh`; it can also run [single checks](docs/contributing.md#compose-smoke).
- Run `bash eng/verify.sh format-native` where you ran `lint`. It checks F# formatting only; `frontend` lints the Web code.
- Architecture tests now refuse undeclared packages, frameworks and friend assemblies, more ambient effects in pure projects, and SQL in Execution or ReadModel.
- The frontend lint now refuses imports against the direction of its folders ([rules](web/import-boundary-lint.config.ts)).
- Run `bash eng/verify.sh browsers` before the acceptance and `automation-contract` stages; they now stop at once when a browser is missing.

## [0.5.0] - 2026-12-29

### Action required

- Set up a fresh installation: 0.5.0 refuses a 0.4.0 register and imports nothing. Save what you need with 0.4.0 first ([details](docs/operating.md#install-a-fresh-register)).
- Upgrade your own Keycloak to 26.8.4 or later: before it, a password alone can pass over an owed second factor ([details](docs/operating.md#access-review-and-sessions), CVE-2026-133221).
- Have your own provider state the sign-in methods and give everyone a passkey or a second factor; without one, nobody gets in ([details](docs/operating.md#second-factors)).
- Set `CLAIMGRIND_OIDC_ACCEPTED_AMR` to the methods that count as a second factor; the writer does not start without it ([details](docs/operating.md#second-factors)).
- Create two clients for approvals at your own provider, one for the CLI and one for the Web app; the writer does not start without their settings ([details](docs/operating.md#approvals)).
- Run `claimgrind configure --approval-client-id` with the CLI's one; without it the CLI refuses commands that need an approval ([details](docs/integrating.md#cli-configuration)).
- Send an approval with each request that changes access or erases data, from your own client too; without one it is refused ([details](docs/integrating.md#approve-a-change)).
- Sign in again to read the access and export log, open then for 30 minutes; your own client sends that approval too ([details](docs/integrating.md#read-the-disclosure-trail-with-an-approval)).
- Give the primary's connection pool one more place, `2 * CORE_PERMITS + 8` or 16 by default; the writer does not start with fewer ([details](docs/operating.md#request-admission)).
- Remove `consistentSnapshot` and `--consistent-snapshot` from case and reminder list requests, which now refuse them; `traversal` replaces them ([details](docs/integrating.md#read)).
- If you set `CLAIMGRIND_WEB_SESSION_IDLE_MINUTES` to 1, set 2 or more; the writer refuses to start with less ([details](docs/operating.md#access-review-and-sessions)).

### Changes

- The front and the writer limit their log lines per minute and count further ones, naming the busiest people, so a flood cannot push out the rest ([details](docs/operating.md#startup-and-health)).
- The evaluation stack's provider keeps sign-ins, factor changes, lockouts and operator changes for 90 days; a new command lists them ([details](docs/operating.md#what-the-provider-records)).
- The evaluation stack signs people in with a passkey, or a password and an authenticator code, never a password alone ([details](docs/operating.md#second-factors)).
- Web opens a second window when a change needs your approval and keeps the reviewed form behind it ([details](docs/web-ui.md#approvals)).
- A sign-out at the identity provider ends the browser sessions of that sign-in; at your own provider, set the address for it ([details](docs/operating.md#sign-outs-at-the-provider)).
- The evaluation stack opens at `https://claimgrind.localhost:PORT` instead of `https://localhost:PORT` ([details](docs/getting-started.md#sign-in-and-open-cases)).
- One person can have 20 browser sessions; the next sign-in ends the one used longest ago, not other people's ([details](docs/operating.md#access-review-and-sessions)).
- A script gives someone new, or someone who lost every factor, a first sign-in to the evaluation stack ([details](docs/operating.md#reset-a-persons-sign-in)).
- A new host command, `end-access`, ends a person's sessions and tokens without changing their roles ([details](docs/operating.md#end-a-persons-access-from-the-host)).
- The server logs the stage and cause of a digest mail that the relay did not accept, as `digest_send_failure` ([details](docs/operating.md#daily-reminder-digest)).
- Long lists show one page with previous and next buttons instead of growing; a refresh or a change elsewhere keeps your page ([details](docs/web-ui.md#pages-of-a-list)).
- With `traversal: KEEP_POSITION`, case, reminder and access-request lists continue at their place after a change and say so in `listChanged` ([details](docs/integrating.md#read)).
- A visible page asks the server again every 12 seconds instead of 15, about a quarter more database work for each open page ([details](docs/operating.md#open-pages)).
- In a comparison after a conflict, previous and next buttons replace "Load more", as in every list ([details](docs/web-ui.md#pages-of-a-list)).
- Export and attachment replies name the authorized account ID in `ClaimGrind-Requester`; a client can compare it before saving ([details](docs/integrating.md#csv-downloads)).
- Looking up a change that is still being recorded shows and announces a status instead of an error alert.
- Web tells you before your session ends for inactivity, with a button to stay, or at the 8-hour limit ([details](docs/web-ui.md#when-a-session-ends)).
- After a session ends, Web hides the text you typed until you sign in again with the same account ([details](docs/web-ui.md#when-a-session-ends)).
- Not yet tried by hand: passkeys on real devices, Safari, iPhone and screen readers; automated tests cover Chromium, Firefox and WebKit builds with virtual passkeys.
- Over HTTP/1.1, send `Expect: 100-continue` with a large upload; a client still sending when it is refused can lose the reason ([details](docs/integrating.md#http-admission)).

### Fixed

- Closing a dialog opened from another within half a second returns keyboard focus to its button; opening a dialog now focuses its title, and opening a calendar the chosen day or today.
- The CLI and the server accept a CA certificate file that others may read, such as the one the evaluation setup creates; one that others may change is refused, and the CLI says why.
- The owner of an evaluation stack can open the provider's account page, and so register a passkey and see their sessions there.
- A CLI query with `--all` whose first page is refused no longer says that it stopped at a cursor.
- The CLI explains a refusal caused by a wrong device clock or an expired operation instead of failing while it prints the text.
- Stopping the CLI while it prints the reply to a recorded change exits 3 and names the change, instead of 130 as if nothing was sent ([details](docs/integrating.md#cli-use)).
- In a terminal, a CLI command whose action is blocked or not offered says so with the reason the service gives, instead of only "Not recorded.".
- When an account stops offering an action while the page asks whether to start it, the page says so instead of only closing the question.
- In the CLI shell, Backspace and the arrow keys no longer print a line longer than the window again and again, or wipe a question that asks for a confirmation.
- On macOS, the CLI shell ends when its terminal closes with text on the line, instead of running on at full processor load where no hang-up signal reaches it.
- The notice after a recorded change comes back into view when the window changes its width, not when only its height changes, as a phone's browser may do while you scroll.
- The filter panel of the case and reminder lists stays open, with its choices, when it is opened before the list has finished loading.
- A page whose loading ends late, such as with a slow image, keeps its facts instead of blanking and reading them all a second time.
- Pages renew private facts before their 15 seconds end instead of blanking; a failed refresh keeps the rows until then and says so ([details](docs/web-ui.md#lifetime-of-private-views)).
- A click no longer goes missing when the page checks access or renews what it shows between press and release ([details](docs/web-ui.md#lifetime-of-private-views)).
- An open editor keeps its text, focus and step while access is checked ([details](docs/web-ui.md#lifetime-of-private-views)).
- An open account, the details of an entry and the dialog that ends sessions also stay while access is checked, without their facts; a request to end sessions then finishes instead of being cancelled.
- Someone who may not add notes to a case can still use the actions on its related cases that they are allowed.
- The page that says a sign-in could not be completed shows its link to reload ClaimGrind in your language too.
- Screen readers also say that the browser is offline while a dialog is open.
- Opening Settings from an editor moves keyboard focus to its title instead of losing it.
- An open review, comparison or receipt no longer leaves after 15 seconds; a review keeps the typed confirmation unless a fact in it changed.
- Downloads, exports and uploads that take longer than a few seconds finish while the page checks access; one that ends without a file says so.
- An open attachment preview stays while the case still offers it, and closes as soon as it does not ([details](docs/web-ui.md#lifetime-of-private-views)).
- A page returns to where you had scrolled after its tab was hidden or the browser was offline ([details](docs/web-ui.md#lifetime-of-private-views)).
- A PDF preview also finishes loading while it is scrolled out of view, instead of ending in an error after 20 seconds.
- The attachment list of a case keeps your place and focus when someone adds or withdraws a file.
- Why a check of an unconfirmed change failed shows with that change and stays until it is answered; before, an answer about another change removed it.
- That a change was recorded, with its operation ID, stays on the page while access is checked; before, the message left with each check.
- A change whose result the page already showed no longer turns up again under "Unconfirmed changes" about a second later.
- A change that one tab is still sending no longer turns up under "Unconfirmed changes" in another tab.
- Confirming a discard while the page checks access no longer opens a form that cannot go on; it waits for the check and keeps the chosen account and action.
- When a person's own roles change, an open form keeps what was typed or closes with a reason; before, most forms closed without a word ([details](docs/web-ui.md#lifetime-of-private-views)).
- "Continue current request" on the accounts list opens the unfinished form on its account's page, with the name, the entries and a working review.
- The people search and role filter, and unfolded payments and notes of a case, stay when Web checks your access again.
- After a new sign-in in another tab, an older tab goes on in the new session instead of asking for a reload, and keeps what you typed.
- A large file refused because the session ended or the page is outdated now shows that reason instead of an unconfirmed result.
- A file refused while it is still being sent over a slow connection shows the reason instead of an unconfirmed result ([details](docs/integrating.md#http-admission)).
- `attachment add` in the CLI shows why the server refused a large file instead of an uncertain result.
- A menu opened just as the notice of a recorded change appears stays open; the notice no longer takes the focus from it.
- If the identity provider fails while the server renews its signing keys, the server goes on with those it read in the last 2 minutes.
- The CLI shell ends instead of hanging at its prompt when the console fails during a confirmation.
- A refused owner recovery or attachment repair no longer logs a `storageFailure` beside its answer; the log keeps those for real faults.

### Security

- The evaluation stack runs Keycloak 26.8.4, where a password alone no longer passes over a second factor that is still owed (CVE-2026-133221).
- A page left alone ends its session after 30 minutes; before, its own refreshes kept it for up to 8 hours ([details](docs/operating.md#access-review-and-sessions)).
- A read or change during the writer's regular check no longer makes a sound register look rolled back, which paused it (GHSA-pv3c-jp8p-jwgj, [details](docs/operating.md#continuous-verification)).
- MailKit 5.2.0 and MimeKit.Core 5.2.0 bring the security fixes of their 5.1.1 and 5.2.0 releases to the digest mail that the server sends.

### Contributors

- Send every change to `main` through a pull request; it merges once its Gate has passed ([details](docs/contributing.md#verification)).
- Dispatch a release from its tag, not from `main`; the workflow no longer takes a `tag` input ([details](docs/contributing.md#releases)).
- `bash eng/verify.sh unit` no longer checks the disclosure boundary; run the `disclosure` stage for that. The default and `--fast` runs include it.

## [0.4.0] - 2026-12-24

### Action required

- Sign in to the CLI again at least every 8 hours; refreshing a token alone no longer extends a sign-in beyond that ([details](docs/operating.md#access-review-and-sessions)).
- Have your provider ask for credentials at every Web and CLI sign-in, end sessions within 8 hours and deny offline tokens ([details](docs/operating.md#access-review-and-sessions), GHSA-4c6c-p584-69cf).
- Run `deployment/require-fresh-sign-in.sh` on an evaluation stack from 0.3.0 to apply those settings; it signs everyone out ([details](docs/operating.md#access-review-and-sessions)).
- End a person's sessions at the identity provider before you disable and re-enable their account, or old tokens can work again ([details](docs/operating.md#ending-a-persons-access)).
- Replace the evaluation owner's generated password if you never have; only new evaluation stacks ask for that at the first sign-in (GHSA-372h-7mw3-jfgm).
- Let batches of small JSON changes slow to about 2.3 a second per principal after the first 1,024, and wait as `Retry-After` says ([details](docs/operating.md#change-budgets)).
- Pace uploads to 2.5 GiB an hour and 281 MiB at once per principal; the server refuses more with `RATE_LIMITED` and a `Retry-After` ([details](docs/operating.md#attachment-transfer-budgets)).
- Rotate container logs on your own deployment: refused requests are logged too and can fill the disk ([details](docs/operating.md#container-log-rotation)).

### Changes

- The CLI and Web workspace resend a rate-limited request only when `Retry-After` is at most five seconds, and otherwise report it as not sent.
- [Operations](docs/operating.md#growth-bounds-and-storage-monitoring) states storage growth bounds and what to monitor; request-flood protection is the proxy's, and the evaluation stack has none.
- The evaluation stack keeps at most 50 MB of log per service; existing containers get the limit once `docker compose up` recreates them.

### Fixed

- When a later page of a CLI export, or a CLI attachment download, is refused because the sign-in ended, the next command opens a new sign-in instead of being refused too.

### Security

- A Web sign-in is refused when the identity provider answers it from an earlier authentication.

### Contributors

- The `workflows` stage runs shellcheck on composite actions' bash steps, which actionlint does not read.

## [0.3.0] - 2026-12-23

### Action required

- Remove browser trust for evaluation CAs from 0.2.0 or earlier configurations and create new ones; those CAs were unscoped, lasted a year and kept their key.
- Start a fresh installation and recovery witness: the server refuses databases and witnesses created by 0.2.0 or earlier because their storage format differs.
- Generate a private P-256 [ledger signing key](docs/operating.md#ledger-signing-key), set `CLAIMGRIND_LEDGER_KEY_FILE` for Web, `initialize` and `recover-owner`, and back it up.
- [Provision](docs/operating.md#postgresql-database-profile) a NOLOGIN schema owner, a `claimgrind_admin` login with a client certificate, and the baseline before `initialize`.
- Initialize the [evaluation stack](docs/getting-started.md) with `run --rm administration` before `up`; `up` no longer runs the administration service.
- Provision the witness owner as NOLOGIN with a `claimgrind_witness_admin` login and client certificate, and put it in `CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE`.
- Point `CLAIMGRIND_ADMIN_CONNECTION_FILE` at the `claimgrind_admin` connection with its client certificate; owner commands refuse the schema owner and any role that owns the database.
- Run `serve-writer` beside `serve`, set `CLAIMGRIND_FRONT_UID` and split Web inputs into `writer/` and `front/` as the [operating guide](docs/operating.md) lists.
- Move database, key, key-ring, identity and digest settings from `serve` to `serve-writer`; `serve` needs only its certificate and `CLAIMGRIND_WRITER_SOCKET`.
- Point request and admission metric scrapes at the writer; the front publishes no metrics.
- Empty the writer key-ring directory before upgrading; the writer refuses keys it did not encrypt with `KEY_RING_UNPROTECTED`, and browsers sign in again.
- Provision a read-only `claimgrind_auditor` login and set `CLAIMGRIND_AUDITOR_CONNECTION_FILE` on the writer, which refuses to start until its first check runs.
- Add `Channel Binding=Require` to every database connection and connect directly to PostgreSQL; other remote logins are refused as `UNSAFE_TRANSPORT`.
- Give the `postgres` configuration directory and key to UID 999; Compose PostgreSQL runs as that user with no capabilities, a read-only root and TLS 1.3 only.
- Create a new evaluation configuration: Keycloak now keeps its realm in its own PostgreSQL, and the first owner sign-in replaces the generated password and enrols TOTP.
- Reach the server over TLS 1.3, or TLS 1.2 with an ECDHE AEAD suite: the Linux front refuses other suites, TLS 1.1 and HTTP/3.
- Send the public origin's host as the TLS server name, and set `CLAIMGRIND_PROXY_TLS_NAME` to it: the front refuses TLS handshakes naming another host or none.
- Block egress from the front's network on Docker Desktop, which ignores the Compose option that gives it no route out on a Linux engine.
- Run `serve` and `serve-writer` as an unprivileged user; both refuse root with `PRIVILEGED_PROCESS`.
- Give the streaming edge's TLS directory and correlation `headers.conf` to UID 101: the edge runs as `nginx` with no capabilities and a read-only root.
- Pass `CLAIMGRIND_FRONT_UID` to `configure-correlation.sh` and run the `chown` it prints, which gives `edge.key` to the front; otherwise the front cannot read it.
- Reserve one more pooled connection for the ledger anchor: `2 * CORE_PERMITS + 7` on the primary (15 by default) and 6 on the witness; smaller pools are refused at startup.
- Handle HTTP 202 [`COMMITTED_UNANCHORED`](docs/integrating.md#operation-lookup) by sending the same request again after `Retry-After`: the change is recorded but not yet witnessed.
- Set `CLAIMGRIND_WRITER_HEALTH_SOCKET` for `serve-writer`, in a directory of mode 0700 owned by the writer's user; it is refused with `HEALTH_DIRECTORY_UNSAFE` otherwise.
- Probe `/health/primary`, `/health/recovery` and `/health/identity` with `probe` in the writer: [the origin](docs/operating.md#startup-and-health) serves only `/health/live` and `/health/ready`.
- Treat `viewCounts` and `work.views` counts as counts of each view without the search text: they keep the other filters but no longer apply `text`.

### Changes

- The writer answers a change or a read only once the recovery witness anchors the ledger head behind it; requests waiting on the witness share its next round trip.
- The writer reaches a recovery witness up to 150 ms away, and refuses within 8.5 seconds when it is silent; see [witness distance](docs/operating.md#witness-distance-and-outages).
- The writer bounds its waits on the primary at 3 seconds to connect and 10 per command, overriding [the connection string](docs/operating.md#waits-on-the-primary-database).
- The writer logs `WITNESS_UNAVAILABLE` and `WITNESS_RECOVERED` once per outage and publishes the `claimgrind.witness.available` gauge.
- `verify` answers `UNANCHORED` or `WITNESS_DIVERGED` (exit 5), not `VERIFIED`, when the witness holds another primary or recorded a position beyond the primary's.
- During the restore `CLAIMGRIND_RESTORE_TRANSITION` names, `verify` checks the register alone and answers `REGISTER_VERIFIED` (exit 0) with `witness` `RESTORE_FENCED`.
- A request refused because the primary did not report its ledger head is answered `REGISTER_UNAVAILABLE` (503, `NOT_STARTED`), not as a witness outage.
- `/health/ready` fails while the register is paused or diverged; the private answer and `READINESS_CHANGED` log name each reason, such as `REGISTER_PAUSED`.
- The Compose writer is healthy once started, so the front starts during a witness or identity outage or a pause; the front's own healthcheck still reports unready.
- `storageFailure` records add `elapsedMs`, the time spent in the failing phase, and name a recovery-witness call as phase `Call`.
- The CLI and Web client send a `COMMITTED_UNANCHORED` change once more after `Retry-After`; unless that settles it, the CLI exits 4 and both keep it for recovery.
- The writer's [full verification](docs/operating.md#continuous-verification) is due an interval after its last signed completion record, so restarts do not postpone it.
- Ledger entries are signed and sealed with the login that appended them, and `verify` reports an entry recording another login as `LEDGER_ATTRIBUTION`.
- Identity provider guidance covers failed-login throttling, restricted client scope and role mappings, and MFA for Owner and Data steward accounts.
- Request logs name the refusing check in `gate` for every request-gate refusal, while wire refusal codes are unchanged.
- Request logs record `INTEGRITY_FAILED` for replies that failed on stored-record integrity.
- Front and writer each log a request; the writer's record carries the front's correlation as `frontCorrelation`.
- `verify` also checks the disclosure trail, and with `CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE` set, the position the recovery witness acknowledged.
- Writer request logs add `principalTag`, a keyed per-installation tag of the sign-in identity, on every authenticated request.
- `verify` no longer needs administration authority; any login that owns nothing may run it, including `claimgrind_auditor`.
- Witness administration can [correct a witness anchor](docs/operating.md#correcting-a-witness-anchor), stating the disclosure trail position kept; the witness records each correction permanently.
- `verify` lists each gap restore as `HISTORY_GAP_ACCEPTED` and each anchor correction as `ANCHOR_CORRECTED`, with the disclosure positions it waived; the writer logs both too.
- Evaluation Compose starts the writer once the witness is healthy, and the witness and identity database count as healthy only once their real server listens.
- `verify` and the writer's startup replay take time proportional to ledger length and check signatures and decryption on several cores; findings are unchanged.
- Web case and reminder tab counts count each tab's view without the search text, so searching no longer changes them; see [case work](docs/case-work.md).

### Fixed

- A daily digest is not sent when its recipient was disabled, or their address changed or erased, between its authorization and sending.
- Owner commands that wait past their database lock or statement timeout fail with `UNAVAILABLE`, which may be retried, instead of `INTERNAL_FAILURE`.
- Owner commands answer SIGINT or SIGTERM within half a second, as `CANCELLED`, or as `OUTCOME_UNKNOWN` once they sent a COMMIT, however slowly the database acts on it.
- A server that cannot reach its witness at startup logs `storageFailure` with dependency `Witness`, not `Register`.
- `--format json` erasure previews and interactive reviews write a failure frame to stdout, as other JSON replies do, not to stderr.
- Storage's erasure checks, and the reference checks a rebuild runs as it replaces people and cases, read by index rather than whole tables.

### Security

- Browser session tickets are sealed to their own database row, and the runtime login can no longer write session rows directly (GHSA-cx38-f752-cj5p).
- Credential publications are written only through a definer at the database clock, so the runtime login cannot backdate when an identity became usable (GHSA-vqpf-mg96-4q4m).
- Access requests carry a writer-held MAC; a request planted or rewritten with the runtime login is neither listed to owners nor shown as pending (GHSA-vqpf-mg96-4q4m).
- A person's `authorityVersion` comes from authenticated history, so rewritten stored grant values no longer move it.
- Evaluation CAs admit only `localhost` with its subdomains and exactly `postgres` and `witness`, last 31 days, and lose their key once setup ends or fails.
- The evaluation realm temporarily locks accounts after repeated failed logins and disables full scope on its clients.
- Access, the last-Owner check, assignee choices and digest delivery follow accepted history; altered `actors` or `grants` rows fail the request instead of granting access (GHSA-vqpf-mg96-4q4m).
- Storage refuses a grant row unless the accepted change of the same person it cites records that grant.
- Reading a person checks that each accepted change was made by someone who then had the authority, as `verify` does.
- Provisioning the first Owner checks accepted history, not the `actors` rows, for anyone already registered.
- Every ledger entry is signed with a key pinned at initialization; storage refuses unsealed appends and reads and `verify` refuse unsigned entries (GHSA-vqpf-mg96-4q4m).
- The server image and both Compose profiles disable .NET crash dumps, core files and the diagnostics socket, so no dump of process memory carries case data.
- Before it is ready, the writer checks that its disclosure trail still holds the newest position the recovery witness anchored, and reports `DISCLOSURE_ANCHOR` if not.
- The recovery witness refuses to update, delete or truncate its restore activation records, even for its owner role, as for corrections.
- The writer logs `IDENTITY_TRUST_LOST` with its cause, such as `ISSUER_CHANGED` or `DISCOVERY_NOT_FOUND`, when issuer discovery or keys it trusted are refused.
- The runtime database login can no longer append operator operations or entries without an acting person, clear erased contents directly, or move the expiry frontier past the present.
- Each ledger entry records the database login that appended it.
- The schema owner cannot log in, and administration uses a login that owns nothing, so neither login can change the schema, disable guards or read the seal key (GHSA-cqm8-p725-pg74).
- Replacing the pinned ledger public key without the master key now stops the installation opening.
- Register, witness and restore-provider functions search `pg_temp` last, and functions added later grant `PUBLIC` nothing.
- After runtime credential exposure, verify under maintenance; a `SIGNATURE`, `LEDGER_ATTRIBUTION`, `STATE_SEQUENCE` or `DISCLOSURE_*` finding needs a restore from a pre-exposure backup.
- Request logs use the resolved requester where available instead of inferring an actor from accepted receipts.
- The internet-facing front holds no database login, key, key ring or identity secret; only its user can reach the writer.
- The writer admits only the front's exact user and group (`CLAIMGRIND_WRITER_PEER_GID`), never root, and refuses a socket directory others can change as `SOCKET_DIRECTORY_UNSAFE`.
- One client address (an IPv4 address or IPv6 /64) can hold at most 32 of the front's 256 request slots, so one host cannot make the service busy for others.
- The front drops connections whose headers take over 10 seconds or whose body arrives slower than 1,024 bytes a second, and sign-in limits apply per client address.
- The writer logs `PEER_SHARES_WRITER_USER` at startup when its front runs as the writer's own user, which can read every writer key.
- Disclosure events are signed and sealed over their content, position and previous hash; `verify` reports one added, changed or removed, even re-linked, as `DISCLOSURE_TRAIL` (GHSA-2fvc-wcmx-h922).
- The recovery witness keeps every acknowledged disclosure position; `verify` reports a trail that lacks or changed one as `DISCLOSURE_ANCHOR`.
- The writer key ring is encrypted at rest under the installation data key; a plaintext key planted in the directory is ignored, not used (GHSA-2fvc-wcmx-h922).
- Every actor-bound request logs its resolved requester through one shared composition; no route can omit it.
- The writer checks people and role assignments against history at startup and every few minutes, and verifies fully each day; a divergence is recorded once per pause and pauses writes.
- Every recovery-witness acknowledgement anchors the ledger head; a register rolled back behind it serves no case and fails `verify` as `LEDGER_ANCHOR`, and a restore behind it needs a recorded gap.
- The recovery witness refuses a flushed position below one it acknowledged and a digest authorized over a day from its own date, so its runtime login cannot stop digests.
- Witness acknowledgements carry an HMAC under a key derived from the ledger key, and the witness pins the ledger public key, so a witness login alone cannot acknowledge.
- After an anchor correction or gap restore, `verify` keeps checking the earlier disclosure trail up to the position kept, so neither can hide a removed event.
- The evaluation witness admits only its two logins over TLS, both databases log each connection, and the identity provider shares no network with them (GHSA-cqm8-p725-pg74).
- The evaluation identity provider requires 15-character passwords, runs read-only without its admin console, and reaches its database only over channel-bound TLS.
- A one-shot `identity-import` service loads the evaluation realm and deletes its file and client secrets; Keycloak no longer mounts or imports realms at startup.
- The session cookie is `SameSite=Strict`, responses send COEP `require-corp`, and HSTS covers a public origin's subdomains for two years and is not sent for `localhost`.
- The front refuses TLS renegotiation, sign-in correlation and nonce cookies are `__Host-` cookies, and `/signout-oidc` no longer ends a session.
- On a Linux engine the front's Compose network gives it no route out while still publishing its port.
- The streaming collector runs read-only without capabilities, and the edge offers TLS 1.2 only with forward-secret AEAD suites.
- The administration login changes a person only with the operator operation recording it, resume checks every person against history, and the writer logs `PERSON_DIVERGED`.

### Contributors

- A [pre-push hook](docs/contributing.md#security-releases) refuses pushes from a clone holding an embargoed security fix; install it with `git config core.hooksPath eng/hooks`.
- Integration fixtures replace a container whose Docker Desktop port forward never reaches PostgreSQL; an opt-in [readiness loop](docs/contributing.md) checks fixture starts.

## [0.2.0] - 2026-12-16

### Action required

- Parse `operation-id UUID` for CLI-generated operation IDs on stderr before `call` and `batch` dispatch.
- Restart an interrupted case-list traversal when its cursor used a different order. Choose `--order reference` to keep sorting by issued reference.
- On glibc Linux, move CLI use to a musl system such as Alpine, or use the Web workspace: releases no longer publish `claimgrind-cli-linux-x64.tar.gz`.
- Install the musl build of the .NET runtime to run a Linux CLI archive; the archives start only through the musl loader.
- Treat `RECEIPT_UNAVAILABLE` as recorded in recovery integrations. Retire the recovery record and use the original operation ID to look up the receipt.
- Handle CLI and server configuration failures as exit 78. Handle invalid CLI service replies and local contract mismatches as exit 3 when delivery is definite.
- Read CLI text failures from stderr. Use `configure --format json` for structured output and handle specific `CONFIGURATION_INVALID` issue tokens.
- Read the `configuration` object on administration setup faults for the affected setting and repair guidance.
- Read startup diagnostics from the `problems` list in the server's `STARTUP_FAILURE` response and use underscore-separated codes such as `ASSETS_MISSING`.
- Request machine-readable server help with `help --json` and release identity with `version --json`.
- Use `recovery` as the recovery dependency name in server metrics.
- Grant read and search access along the physical CLI recovery journal path so the CLI can sync directory entries before sending a mutation.
- Use `reminder add` in CLI commands and read `caseReference` from `case.attachments` DATA replies.
- Start a fresh installation for the new ledger format. Use `PAYMENT` bindings for payment changes and omit `--expected-revision` from the three payment CLI commands.
- Use `configure --show --format json` in scripts that read settings. `configure --show` defaults to text.
- Read `requirement` in DATA `NOT_OFFERED` replies for case actions. Messages give the unmet requirement, such as a closed case for reopening.
- Handle exit code 2 for an incomplete amount and currency pair in the CLI. This input now produces a field refusal.
- Regenerate clients or update strict Actor API consumers for the new contract identity. Accept `hostFailure.problem` on `INPUT_INVALID` replies.
- Read the required `role` and `scope` on `HUMAN_PRINCIPAL_REQUIRED` refusals. Allow `restrictedGrants` in `PEOPLE` receipts.
- Allow `reviewFacts` on DATA previews when the received date precedes the incident date.
- Handle exit 64 for malformed CLI frames and invalid download destinations. For mixed batches, pending or unresolved delivery and typed configuration failures take precedence.
- Choose an unused path for attachment downloads. Standard output is unavailable as a download destination.

### Changes

- Case views default to earliest reminder, oldest received date or latest case-fact change. Case lists report the order used.
- CLI configuration saves confirm the profile and settings on stderr. Text `configure --show` displays plain values and their sources.
- Releases publish a CLI for Linux ARM64 on musl, `claimgrind-cli-linux-musl-arm64.tar.gz`, beside the Linux x64 musl and macOS ARM64 archives.
- The server image runs on the Alpine ASP.NET runtime with full ICU data, time-zone data and CA certificates; it includes a shell and stays Linux x64.
- The server image no longer contains the unused `claimgrind-server` apphost; its `dotnet claimgrind-server.dll` entrypoint and container commands are unchanged.
- Web refusals show the core next steps used by the CLI.
- The server image carries one corresponding-source archive, served at `/SOURCE.tar.gz`.
- Review flags a received date before the incident date when opening a case or changing either date. You can still record the actual dates.

### Fixed

- Paged case CSV reuses selection checks across pages and between preparation and release while the observed register generation matches.
- Ordered case continuations seek through separate index ranges at date ties and missing dates.
- The server image keeps its public runtime files readable after source extraction under a restrictive file-creation mask.
- A missing choice in an operation or grant scope asks the user to choose an option.
- Reject invalid selected language and display locale settings before dispatch. Copy a CLI profile without either or both private trust roots.
- CLI configuration names the failed rule and provides a repair command for the effective source. Service origins accept a missing slash and mixed case.
- CLI accepts the issuer identifier exactly as published by discovery. Presentation flags override environment preferences for live commands and configuration inspection.
- CLI configuration creates readable owner-private profiles and directories under restrictive inherited file-creation masks, and preserves profile selection when a repair cannot create a directory.
- The CLI recovery journal publishes owner-readable attempts under restrictive inherited file-creation masks.
- The CLI reads, writes and syncs the same recovery directory when the absolute state path contains dot segments.
- CLI recovery listing reports invalid journal paths as unavailable.
- When profile copies compete for one destination, only the copy that publishes the complete private profile reports success.
- Server startup reports independent configuration problems together and names the affected OIDC settings.
- A recorded inline note clears its captured draft and refreshes the case even when the receipt is withheld.
- A recorded change with a withheld receipt shows its copyable operation ID. Unconfirmed attachment uploads direct users to check the original operation.
- Web distinguishes file read failures from browser preparation and preview failures.
- A rate-limited CLI resend preserves recovery evidence for any earlier dispatch of the same operation.
- Every file in the CLI archives, and `SOURCE.tar.gz` in the server image, is readable by every user; only the CLI's native host is executable.
- Close review shows resulting payment attention. Close and reopen receipts show the note or reason recorded by the operation.
- Web conflict comparison formats values consistently and shows the latest case in Before. Revise-decision forms show the current decision values.
- Redirected CLI tables keep one record per line. Table details stay with their record, and attachment IDs appear once.
- Payment refusals distinguish malformed Party IDs from unavailable payees. Summary tables show zero for case counts with no matching amounts.
- Attachment filenames keep text on both sides of a backslash. Normalization alone produces no rename notice.
- Rate-limited sign-in shows recovery instructions and retry links in the requested language before browser scripts load.
- CLI command help keeps country and currency code lists in `help choices`.
- CLI configuration changes print a confirmation, and root help puts usage before the license notice.
- Operation lookup returns `RESOURCE_UNAVAILABLE` for hidden recorded operations. Browser recovery pauses resend when lookup refuses access.
- Offline CLI checks enforce current authoring limits. Online validation reports independent field problems together, including business-date problems.
- CLI verbs accept global options before or after their command words, and `-h` or `--help` works beside operands.
- Grant refusals name the role that requires a human account. Reviews and receipts show any capabilities the receiving account cannot use.
- CLI and Web diagnostics use localized role lists, date and currency guidance, and consistent account terms.
- CLI erasure preview and interactive review retrieve the review token from the case. Automation accepts a token file. Help shows the requirements for each form.
- The Web editor labels stale draft comparison separately from fresh review and identifies the original value as the one your draft was based on.
- Conflict comparisons show when an authorized field has no recorded value and keep the draft column in sync with the values sent for fresh review.
- CLI help groups amount and currency where they must be set or cleared together and explains which updates can accompany clearing a decision.

### Security

- Web requests with an authenticated cookie lacking stored credential proof now refuse before Core access.

### Contributors

- Native acceptance verifies declared shards against discovered tests and reports session headroom. The opt-in scale stage checks page scans and paged export growth on synthetic cases.
- CI retains short-lived amd64 server and identity payload evidence alongside the release candidate for cross-host comparison.
- Canonical value codecs live in ValueFormat. The published CLI excludes RecordFormat.
- Cross-platform image builds run the SDK, Web and identity asset stages on the build platform.
- CI runs pure tests and qualifies each release archive natively: both musl targets in the pinned Alpine SDK on x64 and ARM64 runners, and macOS ARM64 on full events.
- Publication uses the archives and server image from successful main-push CI. Native archive qualification runs once.
- The attachment fallback fixture variable is `CLAIMGRIND_ATTACHMENT_TEST_CROSS_DEVICE_DIRECTORY`; it must name a filesystem that the OS temporary directory cannot hard-link into.
- `eng/verify.sh distribution` qualifies a release directory on its native platform; set `CLAIMGRIND_DISTRIBUTION_DIRECTORY` and `CLAIMGRIND_EXPECTED_RID`.

## [0.1.0] - 2026-12-14

- Public release.
