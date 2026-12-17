# Security policy

## Report privately

Use GitHub **Security → Advisories → Report a vulnerability** for this repository. Supply the affected revision,
impact and a minimal synthetic reproduction. Exclude active credentials, claimant data and unredacted database
extracts even from a private report. Rotate exposed credentials through the operator's process.

If private reporting is unavailable, open a public issue asking for a private contact path. Keep vulnerability
details, affected components and reproductions out of that issue.

## Understand the trust boundary

An admitted OIDC client profile verifies human and service identity, token purpose and freshness.
Protected actions recheck the current binding, credential generation and scoped grants in their action
snapshot. Browser POSTs require antiforgery bound to the server-side ticket. A recovery witness and
synchronized clocks establish the restore credential floor. See the
[identity and clock requirements](docs/operating.md#access-review-and-sessions). The browser and actor CLI have no
database credentials. Owner administration uses the `claimgrind-server` administration commands with a separate
database-owner credential. The serving process uses runtime credentials.

The primary runtime database credential can read plaintext case, note and party projections directly.
Those SQL reads bypass ClaimGrind's request authorization and disclosure trail. The Web host also
has the wrapping master key and browser key ring. Treat that host and its credentials as trusted
register-data access, even when individual users have narrower grants.

The primary runtime credential can also write the `actors` and `grants` access projections.
Its holder can grant persistent read access to any principal, surviving credential replacement
until the projections are verified and rebuilt. Application writes recheck access against the ledger;
application reads trust the grant projection.

The dedicated database owner has no superuser, role creation, replication or row-security bypass
privileges. The PostgreSQL bootstrap superuser is confined to the database container's local socket
in Compose. The IdP, service host, database owner and backup operator remain trusted. Hashes detect inconsistency against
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
Exact attachment repair requires the owner credential, active maintenance, a trusted checkpoint,
retained acceptance evidence and independently retained matching bytes. The repair refuses erased
content. See [data-at-rest keys](docs/operating.md#data-at-rest-keys) and
[attachment repair](docs/operating.md#repair-exact-attachment-payloads).

[Private-file admission](docs/operating.md#private-configuration) follows secret-volume symlinks and allows group
read. It checks neither ownership nor ACLs and does not freeze concurrent changes. Protect the Web key ring
separately and back it up with the database. Database-backed session sharing is qualified under the documented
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
