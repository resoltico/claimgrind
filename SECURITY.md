# Security policy

## Report privately

Use GitHub **Security → Advisories → Report a vulnerability** for this repository. Supply the affected revision,
impact and a minimal synthetic reproduction. Exclude active credentials, claimant data and unredacted database
extracts even from a private report. Rotate exposed credentials through the operator's process.

If private reporting is unavailable, open a public issue asking for a private contact path. Keep vulnerability
details, affected components and reproductions out of that issue.

## Fix and disclose

Before 1.0, only the latest release receives security fixes. A flaw that no published release,
source archive or image contains is fixed in public, and so is a flaw in this repository's own
automation, which is exploitable as soon as it is found. Any other flaw, and any whose reach is
unclear, is fixed in the advisory's temporary private fork. The fix, its changelog entry and the
advisory become public together on release day, following the
[security release sequence](docs/contributing.md#security-releases). Before 1.0 the owner may waive
that and fix in public; the advisory records the waiver.

## Understand the trust boundary

An admitted OIDC client profile verifies human and service identity, token purpose and freshness.
Protected actions recheck the current binding, credential generation and scoped grants in their action
snapshot against the state folded from accepted ledger history. Browser POSTs require antiforgery bound to the server-side ticket. A recovery witness and
synchronized clocks establish the restore credential floor. See the
[identity and clock requirements](docs/operating.md#access-review-and-sessions). The browser and actor CLI have no
database credentials. Owner administration uses the `claimgrind-server` administration commands with a separate
administration login that presents a client certificate and owns nothing; the CA that issues it must
issue certificates for this installation's administration alone. The serving process uses runtime credentials.
The schema owner cannot log in; only the database superuser, through the provisioning step, acts as it.

The primary runtime database credential can read plaintext case, note and party projections directly.
Those SQL reads bypass ClaimGrind's request authorization and disclosure trail. The writer process
also has the wrapping master key, the ledger signing key, the browser key ring and the identity client
secret. Treat the writer and its credentials as trusted register-data access, even when individual
users have narrower grants.

The server runs as two processes. The internet-facing front terminates TLS, serves the browser
documents and relays API, sign-in and readiness requests over a Unix socket. It holds no database
login, key, key ring or identity client secret, runs as its own user, and reaches no network but its
listener's. In the evaluation stack it also shares an internal network with the identity provider,
which reports sign-outs there; so a compromised front could reach the provider's HTTPS port, which
the host publishes anyway. The writer accepts socket connections only from the front's exact user and group, never
root, in a socket directory only the writer can change. A front running as the writer's user could
read every writer key, so production must run them as separate users; the writer reports a shared
user at startup as `PEER_SHARES_WRITER_USER`. The writer takes the scheme and
host from its own configuration and only the client address from the front, and authenticates every
cookie and bearer token itself.

The primary runtime credential can also write the `actors` and `grants` access projections; an
altered row grants nothing and fails the request that reads it, as described below.

## What an approval protects

A change to someone's access, a case erasure and every other change that cannot be undone needs an
[approval](docs/operating.md#approvals): the person signs in again, with a second factor, for that one
request. So whoever holds only a stolen session or access token cannot make such a change. They can
still read what the person may read and make ordinary changes in their name until it ends.

Reading the [disclosure trail](docs/operating.md#disclosure-trail) needs one as well. It covers one
choice of filters for 30 minutes, so a stolen session cannot open the trail.

- The identity provider's page tells you that you are approving a high-impact change, but not which
  one. If the ClaimGrind web server itself is compromised, it could show you one change and submit
  another.
- The command line fixes exactly what is submitted, so the web server cannot change it afterwards. But
  the names it shows you also come through that server, so they could be wrong. Compare the ID it shows
  with one you know from elsewhere.
- A compromised web server can make at most one such change each time someone completes an approval,
  and only as that person. After an approval to read the disclosure trail it can read all of the trail
  that the person may read, for 30 minutes.
- The approval to read the disclosure trail is not tied to one session. Until its 30 minutes end, the
  same person may use it after signing in again. It never replaces a valid session or the Auditor role.
- Only people are asked. **Whoever holds the secret of a service account with the Auditor role can read
  the whole disclosure trail without an approval.** Give that role to a service account only if you need
  it, and protect and rotate its secret.
- An approval does not stop someone who has the password and the second factor, or malware on the
  device while the person approves.
- While the identity provider is down, nobody can approve anything, disabling someone included.
  [Ending their access](docs/operating.md#end-a-persons-access-from-the-host) still works.
- Before 0.6.0 the ledger does not prove that a change was approved. The writer's
  [security events](docs/operating.md#continuous-verification) name each approval used or refused.

## What a sign-out at the identity provider ends

A provider that is set up to report sign-outs ends the matching ClaimGrind browser sessions within
moments. Do not rely on it to cut someone off:

- Keycloak reports nothing when an account is disabled or deleted there, and never repeats a message
  that was lost. [Operations](docs/operating.md#sign-outs-at-the-provider) lists the cases.
- CLI access tokens already issued work until they expire.
- Anyone who can reach the server can send such messages. A forged one is refused by its signature
  before it reaches the database, but a flood of them can keep out a genuine one.
- Whoever controls the provider or its signing keys can end any browser session, as they can already sign
  in as anyone.

## Threat model and current limits

ClaimGrind's security target names seven adversaries. The last column states what this revision
delivers; treat any target it does not meet as unmet.

| Adversary | Has | Target | This revision |
|---|---|---|---|
| A1 | The writer's database credential, or SQL injection | Reads what that credential can see; cannot change history, escalate access, take over accounts, erase, persist, mint sessions or forge the audit trail | Partly met: the credential cannot append ledger entries, and altered access rows fail closed instead of granting access, and it changes sessions only through database functions that seal each ticket to its row and never revive an ended session; a superuser who reinserts an ended row byte for byte is outside this target and detected only by later anchoring; it can append disclosure events only through a sealed append that needs the ledger signing key; access requests it plants or rewrites fail their writer-held MAC and are omitted, but it can put back a dismissed, still-unexpired request verbatim, which grants nothing; credential publications are written only at the database clock; the writer's witness login acknowledges only with an HMAC under a key derived from the ledger signing key, so on its own it cannot move the witness's positions or block reads |
| A2 | Full control of the Web process: credential, key ring, memory | Acts only as users whose live credentials pass through it while compromised; no operator operations, arbitrary actor attribution or erasure | Met for the front, not for the writer: a compromised front holds no credential or key and can act only with the session cookies and bearer tokens it sees, which stay usable until they expire or end; a compromised writer cannot append operator operations, but holds every other runtime privilege and the ledger signing key, so it can attribute operations, erasures included, to any person |
| A3 | The database owner, a DBA, or a backup or snapshot operator | Any rewrite, forgery or rollback of history is detected by `verify` against the witness and ledger signatures | Partly met: an entry rewritten or appended without the ledger signing key fails reads and `verify` with `SIGNATURE`, and repinning the ledger key without the master key stops the data key opening, and a register rolled back or truncated behind the ledger position the witness anchored fails `verify` and the writer's authority check with `LEDGER_ANCHOR`. Every witness acknowledgement (disclosure, digest and authority check) anchors the committed ledger head, so a rollback that loses an acknowledged write is detected whatever WAL was written since, and a restore checkpoint behind the anchored head is refused unless the witness owner records a gap; the writer answers a change only once the witness anchored it, so only a change answered `COMMITTED_UNANCHORED` and not yet sent again can be lost undetected. A disclosure event rewritten, added, or removed inside the chain, even with the chain re-linked, fails `verify` with `DISCLOSURE_TRAIL`; removing the newest events, and a trail that lacks or changed a position the witness recorded, fails only against the witness, with `DISCLOSURE_ANCHOR`; an anchor correction or gap restore keeps the earlier trail checked up to the position kept, and `verify` lists it on every run |
| A4 | Persistence after credential rotation | Nothing planted survives undetected; divergence is found automatically and fails closed | Met within the checks' intervals: a read-only auditor login checks every person and role assignment against history at writer startup and every few minutes, and runs full verification on a schedule counted from its last signed completion record, which restarts cannot postpone; a divergence is recorded permanently and pauses writes until an operator resumes. Reads of a planted row fail closed in between. A tamper that full verification alone sees, such as a forged note, is found only at the next full run |
| A5 | A network peer or another container | TLS 1.3 with channel binding everywhere; databases unreachable from the identity provider and the internet | Met for the databases, partly for the front: ClaimGrind reaches a database with TLS 1.3 only, remote database logins require verified, channel-bound TLS, administration refuses a register or witness without a hybrid post-quantum key exchange, and the evaluation databases share no network with the identity provider. The front also accepts TLS 1.2, restricted on Linux to forward-secret AEAD suites, because the macOS CLI cannot yet negotiate TLS 1.3 reliably |
| A6 | A person's live browser session or access token, but not their means of signing in | Cannot change access, move a sign-in identity, erase or read the disclosure trail; loses access within 8 hours of the sign-in, or at once when the account is disabled in ClaimGrind | Met for people, within the limits under [What an approval protects](#what-an-approval-protects); service accounts are not asked for approvals. It can still read and export every case the person may read and make ordinary changes in their name. The idle limit does not stop a thief, whose requests can claim that someone is at the screen. The records name the person but not the session, so what a thief did cannot be told apart from what the person did |
| A7 | A person's password, second factor, or the account that syncs their passkeys | A password alone signs nobody in; a false sign-in page gets nothing usable from a passkey | Met where the provider states the [second factor](docs/operating.md#second-factors) truthfully. An authenticator code can be passed on by a false page, and whoever holds a person's password and second factor, or their passkey, is that person to ClaimGrind, approvals included |

Access comes from accepted ledger history, not from the `actors` and `grants` rows. Before a person
acts, is offered as an assignee or receives a digest, their rows must equal the state folded from
their accepted changes; any added, removed or altered row fails that request as an integrity error.
The last-Owner check counts Owners from history. Storage refuses a grant row that cites anything but
an accepted change of its own person.

Every ledger entry is signed with an ECDSA P-256 key whose public half the installation pins, and
storage appends an entry only with a seal derived from that private key. A holder of a database
credential, including the owner, cannot add an entry that reads or `verify` accept. The wrapped data
key authenticates the pinned public key, so replacing the pin without the master key makes the
installation refuse to open. Whoever holds
the [ledger signing key](docs/operating.md#ledger-signing-key) can; today that is the writer and
administration, so a compromised writer can still append history in any actor's name. After a suspected
compromise, keep register writes fenced, start from the `verify --checkpoint` divergence report, and
follow [Credential exposure and replacement](docs/operating.md#credential-exposure-and-replacement).

The schema owner cannot log in and has no superuser, role creation, replication or row-security bypass
privileges. The administration login owns no object, so it cannot change the schema, disable its
triggers, truncate tables or read the ledger seal; it appends only operator operations and rewrites
rebuildable projections. The runtime login likewise owns nothing. The PostgreSQL bootstrap superuser
is confined to the database container's local socket in Compose. The IdP, service host, database
superuser and backup operator remain trusted. Hashes detect inconsistency against
trusted retained evidence; they cannot establish independent freshness or defeat an administrator rewriting all
evidence. Live erasure cannot reach old row versions, WAL, exports, replicas or backups. Even retained references
may identify people. Read [Operations](docs/operating.md) before handling personal data.

Protected disclosure requires a committed trail event and durable acknowledgement from the
recovery witness before the service releases content. CSV export also rechecks authorization
and compares the selected evidence in a fresh read before release. Installation-wide Auditors
can review the trail. Its rows keep identifiers, outcomes and structured export selections
for 24 calendar months, including after whole-case erasure. See the
[disclosure trail](docs/operating.md#disclosure-trail).

Attachment bytes and private ledger compartments are encrypted in PostgreSQL with an
installation data key. Keep the wrapping master key outside the database and back it up
separately. Case snapshots, search text, notes and parties remain readable in projections.
Exact attachment repair requires the administration credential, active maintenance, a trusted checkpoint,
retained acceptance evidence and independently retained matching bytes. The repair refuses erased
content. See [data-at-rest keys](docs/operating.md#data-at-rest-keys) and
[attachment repair](docs/operating.md#repair-exact-attachment-payloads).

The server bounds requests in flight per client, principal and process, one write in progress per
principal and each principal's upload bytes, but a flood of requests it refuses still costs it
processing. Request-rate and volumetric flood protection belongs to the proxy in front of it; the
evaluation Compose stack has none. See [request floods](docs/operating.md#request-floods).

[Private-file admission](docs/operating.md#private-configuration) follows secret-volume symlinks and allows group
read. It checks neither ownership nor ACLs and does not freeze concurrent changes. The writer key ring is
encrypted under the installation data key; an unencrypted key is refused at startup and ignored while
running, so write access to the directory alone cannot plant a key. Still back it up with the database. Database-backed session sharing is qualified under the documented
clock conditions; arbitrary multi-host deployment is outside that evidence.

ClaimGrind supplies separate Compose templates for evaluation and operator-managed hosting. Operators
own identity restrictions, TLS, deployment qualification, monitoring, backups, retention and incident
response. Each register trusts its operators and has no tenancy isolation. Identify the affected
revision in reports. Unmaintained revisions carry no security-fix commitment.
See [production hosting](docs/operating.md#install-from-release-artifacts).

Dependency/image declarations are pinned in source and lockfiles. Image or dependency changes need review and
verification. ClaimGrind ships no PostgreSQL image. See the [database declaration](db/postgresql-baseline.json)
and [dependency guidance](docs/contributing.md#dependencies).

See the [glossary](docs/glossary.md) for project terminology.
