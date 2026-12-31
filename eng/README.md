# Engineering commands

Use focused checks while editing and `bash eng/verify.sh --fast` for a broader checkpoint.
Run `bash eng/verify.sh --help` for stages and acceptance selectors. Run
the applicable final stages once, choosing CI or local execution as their owner. See the
[verification policy](../docs/contributing.md#verification) for scope and evidence reuse.

| Tool | Responsibility |
| --- | --- |
| [Automation contract](../tests/ClaimGrind.AcceptanceTests/AutomationContract/consumer.py) | Run the independent HTTPS and CLI witness with `bash eng/verify.sh browsers automation-contract` |
| [verify.sh](verify.sh) | Preflight, shared restore/build work, checks and per-stage TRX reports |
| [require-browsers.mjs](require-browsers.mjs) | Starts each browser that the selected stages need before they build, and refuses with the command that installs it |
| [check-disclosure-boundary.sh](check-disclosure-boundary.sh) | Builds the server from an isolated source archive and requires the same build to reject a case-detail producer that returns its raw snapshot |
| [native_test_report.py](native_test_report.py) | Requires every selected native test to pass in the fresh TRX report |
| [versioning.py](versioning.py) | Evaluated product version, lockfile and toolchain version checks, and release-note extraction |
| [compose_smoke.py](compose_smoke.py) | Builds the evaluation Compose stack and runs [its checks](compose-smoke/checks.json) in [CI qualification and scheduled runs](../.github/workflows/compose.yml), or [single ones](../docs/contributing.md#compose-smoke) on a stack that is left standing |
| [ci_policy.py](ci_policy.py) | Selects qualification work and checks required GitHub job results and .NET servicing consistency |
| [rerun_unassigned_jobs.py](rerun_unassigned_jobs.py) | Reruns the jobs of a CI run that GitHub never gave a runner, with the caller's own `gh` sign-in, and stops at a real failure |
| [action_scripts.py](action_scripts.py) | Writes composite actions' bash steps out for shellcheck in the `workflows` stage, which actionlint does not read; the stage also requires shellcheck to reject [the control](gate-controls/apostrophe-in-quoted-script.yml) |
| [validate_advisories.py](validate_advisories.py) | Checks native advisory report coverage before interpreting findings |
| [hooks/pre-push](hooks/pre-push) | Refuses pushes, except to an advisory's private fork, from a clone that holds an [embargo marker](../docs/contributing.md#security-releases) |
| [ContractGenerator](ClaimGrind.ContractGenerator/Program.fs) | Generates tracked contracts and prepares resolved browser catalogs through the shared Presentation language policy |
| [RelayFuzz](ClaimGrind.RelayFuzz/Program.fs) | Sends seeded HTTP/1.1 and HTTP/2 requests through the front's relay and requires the writer to receive each as sent, but without a body that a GET or HEAD carries, in the server stage. It covers neither TLS nor faults in how Kestrel itself parses a request. Run more with `dotnet run --project eng/ClaimGrind.RelayFuzz -- CASES SEED`. |
| [generate-cli-unicode.py](generate-cli-unicode.py) | Regenerates CLI break, direction and katakana-run properties from the pinned Unicode Character Database. Pass the extracted UCD directory and use `--check` to verify the resource. |
| [prepare-browser-catalogs.sh](prepare-browser-catalogs.sh) | Restores the pinned SDK project and emits the browser catalog input under `web/artifacts/catalogs` |
| [third-party-notices.json](licenses/third-party-notices.json) | Reviewed package/apphost notices; native and acceptance checks verify actual publication contents |

The [release procedure](../docs/contributing.md#releases) explains the owner's inputs to the
[release workflow](../.github/workflows/release.yml).
CI success records executed checks, without granting release approval.

The unit stage builds its Debug dependency closure, runs assembly-scoped ArchUnitNET controls and
qualifies a real host CLI publication: apphost execution, dependency closure, notices and source archive.
Each CLI release target runs the unit stage and qualifies its built release archive on its own CPU:
both Linux musl targets in the pinned Alpine images on x64 and ARM64 runners, and macOS ARM64 natively,
in one job because macOS runners are scarce. The disclosure stage runs on Linux x64 only.
Pull requests run the two Linux musl targets and Chromium. Main pushes, merge groups and manual dispatch
add macOS ARM64, Firefox and WebKit. Dependency advisories run on full events
and dependency-changing PRs. Compose restart runs on full events and PRs that affect the stack.
Gate checks that every job in scope succeeded.
The configuration job keeps the Docker and [Alpine qualification](../.github/actions/alpine/action.yml)
SDK images aligned with `global.json` and checks that their runtime images and runtime-band NuGet
packages use the matching .NET patch. Gate also checks the native platform matrices, with the stages of
each target, against the CLI project's release targets, and records the checksums of the release files
a main push qualified. The [release workflow](../.github/workflows/release.yml) publishes
the archives that record names and the server image from the successful main-push CI run.

CI selects a [declared native acceptance shard](native-acceptance-shards.json) via
`CLAIMGRIND_ACCEPTANCE_SHARD`. An unset selector runs every shard. Runner discovery checks
coverage before execution, and the stage reports per-test timings and session headroom. The [CI policy](ci_policy.py) builds the browser shard
matrix for `CLAIMGRIND_ACCEPTANCE_BROWSER_SHARD` and owns the shard count and per-shard budget for
each engine. Its Chromium allocation puts attachment transport and the design matrix in separate
suite budgets. Firefox and WebKit select `@engine` cases.
Each shard run owns its fixtures. With all engines selected locally, the shard selector applies to
Chromium. Without a shard or spec selector, each engine's declared shards run in turn under the same
per-shard budget, and the stage bound is derived from them.

The [CI toolchain action](../.github/actions/toolchain/action.yml) caches project NuGet packages
by runner OS and lockfiles. The formatting job restores its pinned tool separately. Jobs that
install web packages share the npm download cache keyed by runner OS and the web lockfile. The
SDK-free frontend job binds that same directory into its Node container. These caches hold
dependencies and builds still install from the locks and compile independently.

GitHub manages the separate NuGet dependency submission workflow. Set
`GH_DEPENDENCY_SUBMISSION_SKIP_CACHE=true` for that workflow to keep dependency graph submission
while skipping its package cache. [GitHub automatic dependency submission](https://docs.github.com/en/code-security/reference/supply-chain-security/automatic-dependency-submission#troubleshoot-automatic-dependency-submission)

`browsers` adds the isolated NSS profile utility after Playwright installs Ubuntu dependencies
when the CI toolchain requests it. That sequence uses one package index refresh.

`acceptance` runs both complete scopes locally. Offline CLI checks run in-process in unit with one
published smoke per category. The [verification policy](../docs/contributing.md#verification)
describes the docs-only Gate and full event coverage.
Contract generation checks catalog structure, term namespaces, producer arguments and wording
ownership. Browser production builds verify their prepared catalog input. Frontend verification
checks the full TypeScript solution and runs the browser unit tests.
[Wire boundary properties](../tests/ClaimGrind.Tests/Contract/WireBoundaryProperties.fs) exercise
decoder totality. Hand-authored boundary cases assert acceptance and refusal separately.
When qualifying a critical assertion, use a disposable checkout, run the selected case unmodified,
then change the rule and require failure at that assertion. The JSON depth limit and
[expiry frontier equality](../tests/ClaimGrind.Tests/Domain/ExpiryFrontierTests.fs) are examples.
[Durable byte examples](../tests/fixtures/durable-vectors.json) carry fixed expectations and
derivation notes and hand-authored expected bytes. [SQL baseline identity](../src/ClaimGrind.Application/Storage/Schema/Baseline.fs) derives from
exact embedded source bytes. The installation format is owned by [InstallationFormat.fs](../src/ClaimGrind.RecordFormat/InstallationFormat.fs).

For simultaneous published acceptance processes on one development host, set
`CLAIMGRIND_ACCEPTANCE_PORT_RANGE=FIRST-LAST` to a different inclusive range for each process.
Use disjoint ranges within 10000–32767. Each fixture still skips restricted, ephemeral and occupied ports.
Test containers take their host ports from the same range, on 127.0.0.1 only
([reservation](../tests/ClaimGrind.TestSupport/FixturePorts.fs)); a taken port stops the container's start.

See the [glossary](../docs/glossary.md) for project terminology.

### Image parity evidence

On image-relevant changes and full runs, the non-publishing release-artifacts job saves `amd64-image-evidence` separately from
`release-candidate`, for three days. It uses the engine-backed default Docker builder, so the
reported engine platform identifies the build platform. The evidence records the two image
identities, the checked server payload, identity assets and disk headroom around the identity build.

Use the evidence artifact's Dockerfile and the matching `release-candidate/SOURCE.tar.gz` from the
same run in an empty build context. Verify both together with `shasum -a 256 -c inputs.sha256`. The
source archive is the exact input that produced the server and identity images.

For a local comparison, use the `default` Docker context and its engine-backed builder. Build both
targets and capture their manifests:

```sh
DOCKER_CONTEXT=default docker build --builder default --platform linux/amd64 --target runtime -t claimgrind-server:compare context
DOCKER_CONTEXT=default docker build --builder default --platform linux/amd64 --target identity -t claimgrind-identity:compare context
DOCKER_CONTEXT=default bash eng/capture-image-evidence.sh local-evidence claimgrind-server:compare claimgrind-identity:compare \
  context/Dockerfile context/SOURCE.tar.gz COMMIT_SHA_FROM_EVIDENCE
```

Compare `server-files.txt`, `server-dll.sha256`, `identity-theme.sha256` and
`identity-jar.sha256` from the two hosts. JAR hashes cover names and decompressed entry
contents. ZIP timestamps can differ between hosts. The Web notice is retained separately because it can name platform-specific build dependencies.
