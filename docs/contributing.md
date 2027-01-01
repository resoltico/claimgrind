# Contributing

Use this guide to build, change and verify ClaimGrind. User tasks belong in [Case work](case-work.md),
client contracts in [Integrating](integrating.md), and deployment tasks in [Operating](operating.md).
Trace a behavior to its owners and checks in the [source guide](source-guide.md).

## First checkout

Install the exact SDK in [global.json](../global.json) using a [Microsoft SDK download](https://dotnet.microsoft.com/download/dotnet/11.0)
or Microsoft's [dotnet-install script](https://learn.microsoft.com/dotnet/core/tools/dotnet-install-script) with `--jsonfile global.json`.
Install Node from [.node-version](../.node-version) and npm from [web/package.json](../web/package.json). Bash and Python 3 are required. Docker is required for
PostgreSQL, Server, published acceptance tests and workflow checks.
NSS `certutil` is required by certificate acceptance (`nss` on Homebrew, `libnss3-tools` on Ubuntu).
The [CI workflow](../.github/workflows/ci.yml) declares the supported verification platforms.

From the repository root:

```sh
dotnet tool restore
dotnet restore ClaimGrind.slnx --locked-mode
npm --prefix web ci
dotnet build ClaimGrind.slnx --configuration Debug --no-restore
```

Ordinary .NET builds do not run npm or generation. From a clean checkout, prepare browser
catalogs with `npm --prefix web run prepare:catalogs`, then run `npm --prefix web run build`
or `npm --prefix web run dev`. The Vite server loads the frontend. For sign-in and register
operations, use the [local evaluation deployment](getting-started.md).

Reprepare after changing authored catalogs and restart the Vite server. The preparation step uses
the pinned .NET toolchain with locked restore. Vite reads the manifest and catalog bytes from `web/artifacts/catalogs`. Docker
prepares them in its SDK stage and copies them to the Node stage. To reclaim space, remove the
local catalog cache between runs and prepare it again. Publish the complete apphost directory,
including its notices and assets.

The Web build checks prepared catalogs against the current authored source and language policy
and admits each entry using the same shape checks as the browser. Server publish verifies the
package inventory before copying it. Run
`node web/tests/qualification/catalog-cutover.mjs` after a successful Web build to qualify
hash-consistent malformed inputs, stale authored sources and a Chromium reload across two
compiled Web packages served over local HTTP. Unfiltered browser acceptance runs that witness on
the first Chromium shard before the browser journeys.

After isolated verification, inspect registrations with `git worktree list --porcelain`.
For an earlier run’s checkout that still exists, confirm its owner has approved cleanup, inspect
`git -C PATH status --porcelain --untracked-files=all`, and check that no process is using the
checkout. Leave dirty or active checkouts registered. Preserve ignored output that is still needed
before removing a clean checkout with `git worktree remove PATH`.
For expired registrations whose checkouts are gone, run `git worktree prune --dry-run --verbose`
and prune only when the preview lists the intended registrations.

## Project boundaries

The table below defines project ownership. Supported contracts are documented in
[Integrating](integrating.md), and runtime and recovery procedures in [Operating](operating.md).

| Project | Responsibility |
| --- | --- |
| Json | Strict JSON, codecs, schemas and writers |
| Domain | Values, task declarations, checks, decisions, aggregates, part descriptions and access policy |
| Application.Contracts | Use-case contracts, endpoint declarations, client task metadata, typed assembly and outcomes |
| ValueFormat | Canonical business-value codecs and precise UTC cutoff representation |
| RecordFormat | Current durable grammars, literal spellings, limits and cursors |
| Application | Execution, reads, verification, storage and administration; PostgreSQL transactions and projections |
| Presentation | Semantic regions, screen presenters, messages and language policy |
| Wire | Endpoints, transport codecs, catalog, build and legal identity; references Presentation |
| HostSecurity | Private files, HTTPS origins and TLS purposes |
| Server | Authentication, request gates, host bindings, static assets and owner administration |
| Cli | HTTPS client, command grammar, local recovery and terminal rendering |
| CommandLine | Shared exit codes, usage errors, help and version frames |

The [evaluated edge policy](../tests/ClaimGrind.Tests/Architecture/ProjectReferences.fs) owns exact project
references. Domain is independent of transport and JSON. Application does not depend on Wire
or Presentation. Its internal Storage namespace owns connections, concrete transactions and ledger
writes; Reads owns SQL, and Administration supplies the operator facade. Npgsql is compile-private.
The published CLI excludes Application and RecordFormat. Product internals are visible only to test projects, their shared support library and, for Server, the
development-only relay fuzzer; an
[architecture test](../tests/ClaimGrind.Tests/Architecture/ArchitectureTests.fs) lists every friend.
It also lists the packages and frameworks that each product project may declare. Execution and ReadModel
run no SQL.
Application.Contracts declares reply, host and transport consequences. CLI maps the core disposition to
process exit codes, and Web consumes the generated consequences. Presentation declares recommended-action
properties and next-step messages for both clients.

[ValueFormat](../src/ClaimGrind.ValueFormat) sits above Domain and the generic Json library. Wire and
RecordFormat share its canonical codecs for business values and precise UTC cutoffs. The project keeps
value serialization independent of transport, durable records and their respective grammars.

## Source vocabulary

Change a value in its owning Domain module. [CaseFields](../src/ClaimGrind.Domain/CaseFields.fs) declares
field kinds and money relationships; typed records retain validated structure through execution.
[CaseSearch](../src/ClaimGrind.Domain/CaseSearch.fs) owns search projection policy; [CaseSummaryQuery](../src/ClaimGrind.Application/Reads/CaseSummaryQuery.fs) owns the shared reporting read relation. [FieldPresentation](../src/ClaimGrind.Presentation/Catalog/FieldPresentation.fs) owns human
listing and prominence. Human layout changes do not change Domain or the machine summary selection.

[Identifiers](../src/ClaimGrind.Domain/Identifiers.fs) owns UUIDv7 operation IDs and their lifetime.
[Task modules](../src/ClaimGrind.Domain/Tasks/Registry.fs) own declarations, checks, availability and decisions.
[CaseFamily](../src/ClaimGrind.Domain/Aggregates/CaseFamily.fs) and [Person](../src/ClaimGrind.Domain/Aggregates/Person.fs)
apply accepted parts, retaining identity and provenance when private content is erased. The case family
owns case facts, payments, work, reminders and notes; the person combines identity, profile, enablement
and role assignments. Task decisions produce part changes; shared before/after descriptions serve
reviews, receipts and history.
[CaseIndex](../src/ClaimGrind.Domain/CaseIndex.fs) derives the family index.
[Engine](../src/ClaimGrind.Application/Execution/Engine.fs) shares preview and execution decisions;
[Fold](../src/ClaimGrind.Application/Execution/Fold.fs) re-decides available inputs and facts for replay, rebuild and verification.
[TaskDeclarations](../src/ClaimGrind.Application.Contracts/TaskDeclarations.fs) combines Domain declarations with
[endpoint declarations](../src/ClaimGrind.Application.Contracts/EndpointDeclarations.fs) for clients; [OperationSubmission](../src/ClaimGrind.Application.Contracts/OperationSubmission.fs) assembles
selected authored values with a real reviewed basis. Presentation attaches wording to those identities.
Generated types and task metadata live in `contracts/client.ts`; collection row keys stay outside submissions.

RecordFormat owns durable record grammars, including stored input maps and the installation format. Wire owns closed submission maps and transport choices. Domain vocabularies supply business tokens. [Compiled negative controls](../tests/ClaimGrind.Tests/Architecture/NegativeFixtures.fs)
exercise the architecture boundaries, including direct calls, closures and task bodies.

`Codec.validate` admits strict structural JSON without invoking semantic constructors. `Read` and
`Codec.decode` also interpret typed values; `interpret`, `refine` and `buildResult` can apply additional
core constraints without changing the schema. Structural `restrict` declarations provide an explicit
raw validator. Check native structural admission against authored examples; arbitrary
codec records and interpretation predicates do not establish schema equivalence.

[IStore](../src/ClaimGrind.Application/Storage/Store.fs) is the internal transaction seam,
not an integrator custom-store contract. It supplies snapshot read and head-locked write
callbacks. Writes decide against that locked state and commit only an accepted result. A final absence
lookup uses the write callback without appending. Current authorization governs every disclosure.
Live decisions and availability use [DecisionFacts](../src/ClaimGrind.Domain/Aggregates/DecisionFacts.fs),
which cannot enter complete `CaseFamily` APIs. Acquisition loads the current case/work roots, scoped
children and their origin anchors, plus financial/date/due aggregates from the same snapshot or locked
action state. It checks consumed projections against those roots. Queried identities distinguish known absence from
unacquired children, and authoring facts are tied to their operation identity. Core admission rejects
reuse outside that explicit scope. No ordinary loader falls back to
complete family acquisition. Pages acquire the bounded child rows whose controls they present.
Accepted retries check fresh requester authority and the supplied target before comparing immutable
operation intent; they do not reacquire decision facts. Receipt disclosure reads bounded accepted
case/child revisions, independently of rebuildable payment and reminder projections. Current child
projection damage must remain detectable by decisions and verification without hiding an already
accepted operation. Current rights, revision visibility and erasure still govern disclosure.

Materialized rows, roots and round trips are bounded by the selected scope rather than unrelated child
counts. Aggregate SQL may scan many rows; this is not constant SQL effort or a latency budget. Scalar
projection agreement and selected anchors do not authenticate completeness of the whole child set.
Complete replay, verification and rebuild still reconstruct every child independently. Live projection
deltas preserve unrelated money, work, search and next-due state; erasure clears all owned private
records with guarded bulk writes without acquiring per-child application roots.

Pre-1.0 durable changes require a fresh installation. There are no migrations or cross-version readers.
The [SQL baseline](../db/baseline.sql) enforces structure, append-only storage and erasure authorization;
RecordFormat decoding and verification enforce task meaning. The ledger stores opaque task tokens,
public bindings, retained inputs, effects and erasable owner compartments. SQL checks gap-free part
revisions, aggregate ownership and authorized clearing; it does not re-derive tasks, roles or business
bounds. Do not move business vocabulary into SQL.

The [schema integrity inventory](../db/schema-integrity.md) identifies storage guards, their owners
and direct SQL witnesses.

## Generated contracts

After changing a declaration, codec, message or language policy:

```sh
dotnet run --project eng/ClaimGrind.ContractGenerator --no-restore -- --output contracts
dotnet run --project eng/ClaimGrind.ContractGenerator --no-restore -- --check
```

The generator's contract command owns only [contracts](../contracts/). Its explicit browser
preparation command packages the resolved Core and browser text with the same language policy used
by native rendering. Only contract outputs are tracked. Check mode compares generated contents
and does not repair them. Review changes with their producers.
A custom output directory contains the contract artifacts only. HUMAN reads share one document/reply
grammar; affordances and links are generic, while operation submissions and DATA replies remain typed.
Binding definitions are shared by target shape. Review remaining identical schemas by meaning rather
than merging every equal JSON shape.

## Core presentation and copy

Host bindings compute locale-neutral screens with semantic regions through
[screen presenters](../src/ClaimGrind.Presentation/Screens). Actor replies negotiate distinct
HUMAN documents and DATA projections. A HUMAN document owns its subject, Screen, affordances, generic query links,
observation, disclosure and cursor. Rows carry their own controls. DATA carries no Screen; browser and native text consume documents,
while JSON and CSV consume DATA. Review documents carry changes and bindings without full snapshots.
[Domain declarations](../src/ClaimGrind.Domain/Tasks/Registry.fs) own semantic inputs, retention and choices;
the [client facade](../src/ClaimGrind.Application.Contracts/TaskDeclarations.fs) includes endpoint metadata;
[submission assembly](../src/ClaimGrind.Application.Contracts/OperationSubmission.fs) owns their command construction.

Keep action eligibility, lifecycle, reminder timing, disclosure and recommendations in their core owners.
A client formats values and handles interaction; it does not compare replies against its submitted
business facts. Preview and execution retain the typed operation-ID echo check.

English is the source in the Presentation, CLI and Web catalogs. Each English entry provides `text`
and declares its `terms` from [the closed concept set](../src/ClaimGrind.Presentation/Messages/concepts.json).
Each concept and language has one `term`. Its `forms` share the declared `stem`. An `irregular` form
that lacks the stem records its `reason`, such as a broken plural. Approved forms have one owner and
cannot also be rejected. Match the longest form first so a compound such as “related case” accounts
for the whole phrase. Use a `not` entry with `term` and `sense` only when the word has another meaning.
Share an existing message when meaning and grammar agree.
When either differs, give the entry a `context` describing that difference. `--check` applies these rules
in all three catalogs and verifies every translated message against the source concepts.
Each non-English entry records `text`, `source` and `machineMade: true` while its locale awaits fluent review. The `source` is the first twelve lowercase
hex digits of SHA-256 over the English text's UTF-8 bytes. Translate the changed English, then record its
hash. Presentation fills stale or missing entries with English during browser asset preparation and native catalog loading. The generator checks the same resolver and reports translation issues on stderr.

`--check` gates translation coverage for `en`, `lv` and `ar`. Other languages warn; malformed templates,
invalid placeholders and rejected vocabulary forms still fail the contract check. Generated outputs must
match in every case. The [language policy](../src/ClaimGrind.Presentation/Messages/Localization/LocalizationPolicy.fs)
owns development-required languages, aliases, direction and regional defaults.

Release qualification checks every offered language with
`dotnet run --project eng/ClaimGrind.ContractGenerator -- --check-translations`; any missing or stale
entry refuses publication. The release workflow checks out the verified tag and uses its pinned SDK
before this check. Ordinary PRs permit development fallback for languages outside en, lv and ar.
The contract generator validates the vocabulary in every authored catalog. A stem needs at least
four letters or the complete term when the term is shorter. The rule uses the Unicode script of
each letter in the term. Terms written entirely in Han, Hiragana, Katakana or Hangul are exempt.
List inflections separately when they cannot share that stem, and explain irregular forms.
Record fluent reviews in the language policy. Every message with a `count` argument uses a complete
cardinal plural family, selected using the language before formatting the count for the display locale.

Use the [glossary](glossary.md). Keep GUI hints short and put exact syntax in rules. Shared scalar wording
uses input-specific arguments derived by `ScalarGuidance`; equal rule text does not imply equal bounds.
Merge keys only when their concepts agree. Keep grammatical gender and singular/plural contexts separate.
Use labelled counts, rather than choosing a singular template from a numeric comparison.
Automated checks establish structure, not human linguistic approval; record the language and review scope.

## Theme and layout

[Theme tokens](../web/src/theme/tokens.json) own colours; run `npm --prefix web run theme` after editing
and `npm --prefix web run theme -- --check` to check generation. Components use semantic tokens and shared
`ui/` controls. [layout.css](../web/src/ui/layout.css) owns responsive boundaries. Keep strict CSP,
keyboard access, forced colours, bidi isolation and exact money/date formatting intact.

Domain scenarios under `tests/ClaimGrind.Tests/Domain` use Domain and pure builders:
[DomainInputs](../tests/ClaimGrind.TestSupport/DomainInputs.fs),
[CaseFixtures](../tests/ClaimGrind.TestSupport/CaseFixtures.fs) and
[CaseBuilders](../tests/ClaimGrind.Tests/Domain/CaseBuilders.fs). Keep codec, presentation and compiler
boundary checks with Contract or Architecture. Builders supply inputs; expected business outcomes
remain hand-authored. Retain storage/transaction checks, security controls and user journeys when
removing repeated per-task adapter cases.

Browser units live under `web/tests/unit`, interactions under `web/tests/flows`, and fixtures under
`web/tests/support`. Type-aware lint and the strict protocol TypeScript project enforce import boundaries.
The existing frontend lint also rejects task/endpoint literals outside generated contracts and the
transport/types/routing adapters. Select operations from Core controls and definitions; lookups use
choicesFrom, and all matching choicesWhen conditions constrain choices. Core owns business wording
in all nine catalogs; interaction chrome stays with the browser.
Local Vitest name filters may deliberately deselect tests. The completion lint rejects authored skips,
expected failures, conditional exclusions and focused-test APIs. Required CI checks actual results
for every selected test. Declare browser engine scope in the runner configuration.

See the [web UI guide](web-ui.md) for building blocks, tokens and accessibility.

## Verification

Start with the least costly check that can reject the change. Build current native inputs before
`--no-build`; check declarations and authored fixtures before starting containers.

```sh
dotnet build tests/ClaimGrind.Tests --configuration Debug --no-restore
dotnet test --project tests/ClaimGrind.Tests --configuration Debug --no-build --no-restore \
  --zero-tests-policy=strict --filter 'FullyQualifiedName~exact decimal totals' \
  -- --settings=eng/expecto.runsettings
npm --prefix web run test:unit -- tests/unit/presentation/presenter.test.ts
```

Use `bash eng/verify.sh --fast` at coherent checkpoints. For final qualification, use CI on the delivered
commit. PRs run the Linux musl x64 and ARM64 targets and the Chromium shards defined by [CI policy](../eng/ci_policy.py).
A PR that changes the Playwright browser bundle also runs the complete Firefox qualification.
Main pushes, merge groups and manual dispatch add macOS ARM64 and all three engines. Use the automatic full main-push result for a release candidate.

GitHub can be short of macOS runners and cancels a job that waits too long for one. A full run
therefore asks for a single macOS runner, after both Linux targets have passed their unit stage.
Rerun only the cancelled job: `gh run rerun RUN_ID --failed` keeps every other result and the built
release files. `python3 eng/rerun_unassigned_jobs.py RUN_ID` repeats that until the run passes, and
stops at any job that ran and failed or that somebody cancelled.

The required Gate includes [Compose restart](../.github/workflows/compose.yml) on full runs and on
PRs that affect the image build or stack. It also runs weekly and on demand. For a focused local check,
run `python3 eng/compose_smoke.py`. The [CI policy](../eng/ci_policy.py) owns change selection
and checks that every required job completed.

### Compose smoke

While you work on one check, build a stack once and run that check against it:

```bash
python3 eng/compose_smoke.py up /tmp/claimgrind-stack
python3 eng/compose_smoke.py check /tmp/claimgrind-stack front-tls
python3 eng/compose_smoke.py down /tmp/claimgrind-stack
```

An edited check or `web/e2e` script takes effect at once; any other change to the stack's inputs needs
a new stack. Only the run without arguments qualifies a change. A new check is one script in
[checks](../eng/compose-smoke/checks) and one entry in [checks.json](../eng/compose-smoke/checks.json).
It ends with `passed` and what it has shown, and it must pass alone. Write a condition as
`[[ ... ]] || fail "..."`: the Bash of macOS ignores a bare one that fails.

Repository [rulesets](https://github.com/resoltico/claimgrind/rules) let changes reach `main` only
through a pull request whose Gate passed, and refuse to move or delete a `v*` tag once it exists. An
administrator can merge a pull request past a missing Gate; only a security release calls for that.


Locale goldens keep exact dates, times, offsets and surrounding wording. They admit verified
locale-data variants, including the wide Korean day periods `오전` and `오후` and the abbreviated
`AM` and `PM` supplied by different ICU data sets. The pinned Alpine SDK image supplies full ICU
data. Preserve production formatting and retain wrong-locale and wrong-date negative controls.

The [integer plural fixture](../tests/fixtures/integer-plurals.json) records Node ICU cardinal
categories for all nine languages. The core and browser tests both read these independent values.
The sample covers 0–204, multiples of 9,973 through 1,994,600 and boundaries near one and two million.

Each CLI release target publishes and runs the CLI apphost on its own CPU against a synthetic HTTPS
identity provider and service, and qualifies its dependency closure, notices and source archive.
The distribution job then qualifies the built release archive for each target the same way; on macOS
that job runs the unit stage too. Complete
published service/client integration runs on the Ubuntu x64 runner.

The attachment fallback cases need `CLAIMGRIND_ATTACHMENT_TEST_CROSS_DEVICE_DIRECTORY` on a filesystem
the OS temporary directory cannot hard-link into, such as a tmpfs in a container or a RAM disk on macOS.
Without it those cases are not registered; CI sets it on every native unit lane and requires them by name.
Web license checks and packaged notices use the production packages selected by pinned npm.
The notice generator checks license text before it writes the Web assets.

Docs-only PRs run configuration, native formatting, workflow checks, unit and a release artifact build
without publication.
All changed paths must be under `docs/` or be Markdown outside `src/`, `web/` and `tests/`.
`LICENSE`, `PROJECT-NOTICE.md` and `LICENSE-COMMERCIAL.md` always require the full PR set.
Main pushes, merge groups and manual dispatch run the full set.
Offline CLI usage, help, schema and dry-run checks run in-process in unit; acceptance keeps one
published smoke for each category.

Do not duplicate that full qualification locally. Diagnose failures from their output
and rerun the affected paths; preserve earlier failures in the report. Passing focused checks does not
establish that unrun stages passed. Avoid duplicate full runs solely because both local and CI are available.

Run `bash eng/verify.sh --help` for stage names and supported acceptance selectors.

Native shards are declared in [native-acceptance-shards.json](../eng/native-acceptance-shards.json).
Current runner discovery must assign every native test exactly once. Add a new test to the
shard with enough measured room. The acceptance stages report per-test timings and elapsed
session time and issue a CI warning above 75% of the session limit. Published fixtures share one
augmented Keycloak image and keep independent identity containers, realms and credentials. Use a single shard to reproduce
a CI job, or omit `CLAIMGRIND_ACCEPTANCE_SHARD` to run all native shards.

The opt-in `scale` stage uses a fresh [evaluation installation](getting-started.md) and its
admitted automation profile with permission to open and read cases at installation scope. Point
`CLAIMGRIND_SCALE_CONFIG` at that installation’s configuration and `CLAIMGRIND_SCALE_CLI` at the
matching CLI apphost. Run `bash eng/verify.sh scale` before qualifying a release for larger
installations. It measures the fixed workload at 2,000, 12,000 and 20,200 synthetic cases.
It restarts the evaluation writer before each group of up to 1,000 cases, and so does `--seed-only`.
One account's changes have a [budget](operating.md#change-budgets) that would otherwise pace the seeding, so the
write times show the speed of the register and not what one account may do.
Set `CLAIMGRIND_SCALE_BROWSER=1` to time the first worklist navigation after sign-in in a fresh
Firefox profile. Browser sign-in is timed separately.
The stage inspects indexed first pages and deep continuations through tied and missing dates.
It bounds their candidate row work separately from request timings that include counts,
summaries and snapshot witnesses. It times the same paged CSV command at each size and compares
bounded CSV responses that fit the response limit. Both paths check CSV structure and require
every seeded policy number exactly once. Use
`python3 eng/scale.py --config CONFIG --cli CLI --seed-only N` to seed a fresh register
without timing it. Dispose of the evaluation installation after collecting the results.

The [engineering guide](../eng/README.md) describes the verification tools and hosted checks.
The acceptance stages, `automation-contract` and a scale run with a browser start the browsers pinned
by Playwright. `bash eng/verify.sh browsers` installs them, with their Linux dependencies. A stage that
needs one that does not start stops before it builds anything.
Run the focused independent consumer with `bash eng/verify.sh browsers automation-contract` from a
clean checkout. It requires Docker, the pinned .NET, Node and npm toolchains, and Python 3.14.11.
Set `CLAIMGRIND_AUTOMATION_BOOTSTRAP_PYTHON` if that interpreter is installed under a different name.
The stage installs [pinned Python dependencies](../tests/ClaimGrind.AcceptanceTests/AutomationContract/requirements.txt)
in a temporary environment. It builds the Release applications and production Web
bundle, then runs one published fixture with strict discovery. It sends the synthetic descriptor over stdin. The consumer
uses direct HTTPS, published JSON schemas and CLI subprocesses, including PTYs. Its handwritten
assertions are independent of the product codecs.

With current Release applications, acceptance assembly and frontend assets built, select a browser file:

```sh
CLAIMGRIND_ACCEPTANCE_BROWSER_ENGINE=chromium \
CLAIMGRIND_ACCEPTANCE_BROWSER_SPEC=localization-correction.spec.ts \
dotnet test --project tests/ClaimGrind.AcceptanceTests --configuration Release --no-build --no-restore \
  --zero-tests-policy=strict --filter 'FullyQualifiedName~published browser acceptance' \
  -- --settings=eng/expecto.acceptance.runsettings
```

The file selector passes directly to Playwright. `session-limits.spec.ts` gets a server whose sessions
end after two and five minutes, and its tests wait side by side; a run without a selector does that at the
end of each engine's first shard. Retain the acceptance settings' one-worker bound so
fixture setup, authentication and teardown do not overlap. Chromium covers the complete journeys;
Firefox/WebKit cover CSP, sessions, IndexedDB, keyboard interaction, RTL and forced colours. The design
matrix uses eight representative Chromium contexts and 1280-pixel and phone frames on the other engines.
Its 200% equivalent reflow case uses the resulting 320-CSS-pixel viewport, including responsive media
queries; it does not inject CSS `zoom` or claim actual browser zoom coverage. See
[Reflow guidance](https://www.w3.org/WAI/WCAG22/Understanding/reflow.html).
Do not multiply independent language, theme and viewport choices into a full Cartesian product.
Failed browser jobs retain synthetic failed-spec traces, screenshots and bounded service captures for
three days in their verification artifact. Authentication-state files and private fixture configuration
are excluded. Individual request/assertion bounds remain separate from multi-step workflow budgets.

To verify deployed behavior, follow the [local evaluation setup](getting-started.md) from a clean
checkout of the commit under test. Use synthetic data with a dedicated Compose configuration, CLI
state and browser profile. Record the commit, probes and results in the verification report.
Keep authentication state in the test setup. Then [stop the test setup and discard its disposable volumes](getting-started.md#stop-and-retain-data).

Store contracts use the single pinned PostgreSQL 19 image from [postgresql-baseline.json](../db/postgresql-baseline.json).
With Testcontainers resource cleanup enabled, ordinary store fixtures copy a read-only initialized
cluster into their own tmpfs, then provision their roles and register independently. Physical
recovery and other explicitly fresh-cluster fixtures initialize their own data directories.
See [PostgresFixture](../tests/ClaimGrind.TestSupport/PostgresFixture.fs).
On macOS, Docker Desktop occasionally publishes a fixture's port with a forward that never reaches
the container: PostgreSQL inside is ready, but the host session is reset or never answered. The
fixture replaces such a container at most twice and logs `Owned PostgreSQL host forward did not
answer`; a failed start prints every host-path readiness attempt.
Tests discover vocabulary from product declarations; reviewed contract diffs, hand-authored business cases and [durable vectors](../tests/fixtures/durable-vectors.json)
provide independent expectations. Builders supply inputs, never expected business outcomes. There is no
fixture update mode. Keep `--zero-tests-policy=strict` and fail-on-focused controls.

Decoder properties use a bounded, deterministic mix of arbitrary bytes, directed malformed
samples and edits of admitted inputs. The CLI corpus has separate invocation and reply seeds
and includes the production classified invocation path. Transport admission shares each strict
HTTP parse across the endpoints with that direction’s byte limit. Structural mutations check
each endpoint’s closed members and tags with permissive negative controls.

Each native stage writes its report and fixture evidence in a fresh private directory under
`artifacts/verification/`. The runner removes successful reports after checking that every selected
case passed. On failure it prints the retained path, and CI uploads the evidence. A failed published
initializer records the exit code, a recognized operator fault and stdout and stderr byte counts in
`service-captures`. The raw administration streams stay in the private fixture directory. Use separate
checkouts for concurrent verification so each invocation owns its build outputs.

Private failure directories can contain credentials. Inspect their logs locally and share redacted
findings only. Retain useful failure evidence; remove only owned temporary resources. Teardown and
cancellation must preserve leases until provider cleanup actually finishes.

For an observed problem, the opt-in `CLAIMGRIND_TIMING=1` integration probe prints read timings.
It is excluded from the gate, has no thresholds and writes no reports. It is not required verification.
The opt-in fixture readiness loop starts `CLAIMGRIND_READINESS_STARTS` fixture containers,
`CLAIMGRIND_READINESS_PARALLEL` at a time (default 2), and fails unless every start becomes ready.
It is also excluded from the gate:

```bash
CLAIMGRIND_READINESS_STARTS=50 dotnet test --project tests/ClaimGrind.IntegrationTests --filter "FullyQualifiedName~opt-in fixture readiness loop"
```

## Dependencies

[Directory.Packages.props](../Directory.Packages.props) and reviewed lockfiles pin .NET dependencies;
[web/package.json](../web/package.json) and its lockfile pin the frontend. Retain container image digests.
Use locked restore and `npm ci`; update affected consumers, notices and checks together.

[Dependabot](../.github/dependabot.yml) checks the deployment Dockerfile and both Compose files.
Its .NET group combines SDK, Dockerfile and NuGet updates. Review the
[Alpine qualification](../.github/actions/alpine/action.yml) SDK and runtime images alongside the group. The [CI policy](../eng/ci_policy.py) checks all these servicing pins together.
The Keycloak fixture reads its image pin from the Dockerfile's `keycloak` stage. Update the
[Dockerfile](../deployment/Dockerfile) JDK major deliberately when Keycloak's runtime Java changes;
Dependabot ignores `eclipse-temurin` major updates but still proposes Keycloak majors. Update the
[Mailpit fixture](../tests/ClaimGrind.TestSupport/MailpitFixture.fs) and
[actionlint](../eng/verify.sh) image pins by hand. When Dependabot proposes a PostgreSQL image
update, update both Compose files and [the PostgreSQL baseline](../db/postgresql-baseline.json)
together. CI checks those pins against the baseline.

React Aria clears announcement logs with `replaceChildren()`. The hash-checked
[LiveAnnouncer transform](../web/scripts/react-aria-live-announcer.plugin.mjs) removes inline
announcer styling so [external CSS](../web/src/ui/aria-layout.css) hides the live region.
Review that transform and the separate layout adaptation when updating React Aria. Run Chromium
Trusted Types acceptance and the LiveAnnouncer unit regression. The workspace policy requires
Trusted Types and disallows creating policies.
The [Playwright pin](../web/package.json) must support Firefox accessible names across execution
worlds. Run the full Firefox acceptance job when updating the browser bundle.
Keep actual authentication, CSP, origin/antiforgery, erasure, private-file and disclosure controls intact.

Published acceptance uses host port reservations for public origins and subprocess listeners
that require their addresses in advance. The fixture holds the reservation through restart and
teardown. The cross-process test exercises contention and an occupied listener.

Axe and the browser accessibility tree verify structure, focus and accessible names or
descriptions. Record screen-reader speech and participant comprehension as separate observations
when qualifying human workflows.

## Releases

Versioning, tags and publication require owner authorization. The release publishes the tagged
commit's dated CHANGELOG section, its source and CLI archives with checksums, and its server image.
See the [release workflow](../.github/workflows/release.yml).
Prepare dependencies, documentation and dated release notes on the same candidate.
[Directory.Build.props](../Directory.Build.props) owns the product version. After changing it,
regenerate contracts and refresh the NuGet lockfiles so their project-reference versions also
reflect the release. Locked restore verifies package resolution and accepts stale project-reference
versions. Review the refreshed lockfiles before qualifying the candidate.

```sh
dotnet restore ClaimGrind.slnx --force-evaluate -p:RestoreLockedMode=false
dotnet restore ClaimGrind.slnx --locked-mode
dotnet run --project eng/ClaimGrind.ContractGenerator --no-restore -- --output contracts
python3 eng/versioning.py check
```

Keep an empty `Unreleased` section above the dated section.

When preparing the candidate through a pull request, merge after review and the automatic PR checks
pass. For release qualification, use the automatic main-push CI result for the exact release commit.
After that Gate succeeds, create and push an annotated `vMAJOR.MINOR.PATCH` tag at that commit, which
cannot be moved afterwards, then
dispatch publication from that tag. Start from a clean main checkout synchronized with origin and
confirm its SHA matches the successful CI run:

```sh
claimgrind_release_sha="$(git rev-parse main)"
claimgrind_release_version="$(python3 eng/versioning.py version)"
claimgrind_release_tag="v${claimgrind_release_version}"
git tag -a "$claimgrind_release_tag" "$claimgrind_release_sha" -m "Release $claimgrind_release_tag"
git push origin "$claimgrind_release_tag"
gh workflow run release.yml --ref "$claimgrind_release_tag" -f expected_sha="$claimgrind_release_sha"
```

The tag must match the commit at dispatch because the attestations identify that commit. The
workflow checks the version, dated notes and translations. It retrieves the server image and native-
qualified archives from the successful main-push run for the tagged commit, requires them to be the
files that run's Gate recorded as qualified, and publishes them. It refuses a version that is already
released. The CI artifacts are available for fourteen days.

Confirm the workflow succeeded and the public release contains the dated changelog section,
archive checksums and server image digest. Verify the attestations using the
[release installation instructions](operating.md#install-from-release-artifacts). Set a newly
created GHCR package to Public and verify that the recorded digest can be pulled anonymously
with an empty Docker client configuration.
[GitHub personal-account package visibility](https://docs.github.com/en/packages/learn-github-packages/configuring-a-packages-access-control-and-visibility#configuring-visibility-of-packages-for-your-personal-account).
Keep public reports free of private inputs.

### Security releases

[Fix and disclose](../SECURITY.md#fix-and-disclose) decides whether a fix is embargoed. While one is,
create `$(git rev-parse --git-common-dir)/embargo` in each clone that holds the fix, listing the
advisory identifiers. The [pre-push hook](../eng/hooks/pre-push) then refuses every push from that
clone except to an advisory's temporary private fork; install it once per clone with
`git config core.hooksPath eng/hooks`. Develop the fix for the fork, which runs no CI and enforces
no branch protection, so run the local stages before pushing to it. Write commit messages and the changelog entry as for any change, with the
advisory identifiers; they become public with the fix.

Before release day, open the pull request in the fork as the record of the fix, pass the local
stages, and merge everything that is public already.

On release day, in one sitting:

1. Publish the fix from another clone, one without the embargo marker, that receives the private
   commits only now. Push the branch to this repository, open a public pull request and merge it at
   once, as an administrator past the Gate that has not run yet. The fix is public from this push on.
   Leave the ruleset for `main` enabled: GitHub refuses to merge from the advisory while it is, and
   this order does not need that merge.
2. Wait for the main-push CI run of that commit, then release it as described above.
3. Close the fork's pull request, because an open one keeps the advisory from being published. GitHub
   allows no comment there. Then set the advisory's patched version to the release and publish the
   advisory, which deletes the fork.
4. Remove the embargo marker.

If main CI fails after the merge, the fix is already public: fix forward in public at once and
publish the advisories without waiting for the release.

## Licensing and contributions

Read the [project notice](../PROJECT-NOTICE.md) before contributing or distributing modified builds.
Submitting a contribution accepts the [contribution terms](../PROJECT-NOTICE.md#contribution-terms).
Confirm your agreement using the checkbox in the pull request template.

Stage new source files before publishing. Publications capture tracked working files in `SOURCE.tar.gz`.
The CLI supplies a root archive. The server qualifies and serves the single archive in its Web asset
inventory. Keep inputs stable through frontend and native publication and inspect the archive before delivery.
Source archives retain a `SOURCE-FILES` inventory for rebuilding publications without Git. When adding
files to an extracted source tree, initialize a Git checkout and stage its source before publishing.
Build and publish require Git (for checkouts), Bash, tar and gzip, in addition to the pinned .NET and frontend toolchains.
