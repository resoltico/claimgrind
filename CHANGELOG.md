# Changelog

## [Unreleased]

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

### Changes

- Case views default to earliest reminder, oldest received date or latest case-fact change. Case lists report the order used.
- CLI configuration saves confirm the profile and settings on stderr. Text `configure --show` displays plain values and their sources.

- Releases publish a CLI for Linux ARM64 on musl, `claimgrind-cli-linux-musl-arm64.tar.gz`, beside the Linux x64 musl and macOS ARM64 archives.
- The server image runs on the Alpine ASP.NET runtime with full ICU data, time-zone data and CA certificates; it includes a shell and stays Linux x64.
- The server image no longer contains the unused `claimgrind-server` apphost; its `dotnet claimgrind-server.dll` entrypoint and container commands are unchanged.

- Web refusals show the core next steps used by the CLI.
- The server image carries one corresponding-source archive, served at `/SOURCE.tar.gz`.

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
- Publication qualifies the built archives on their native runners before the release job pushes the image and publishes the same files.
- The attachment fallback fixture variable is `CLAIMGRIND_ATTACHMENT_TEST_CROSS_DEVICE_DIRECTORY`; it must name a filesystem that the OS temporary directory cannot hard-link into.
- `eng/verify.sh distribution` qualifies a release directory on its native platform; set `CLAIMGRIND_DISTRIBUTION_DIRECTORY` and `CLAIMGRIND_EXPECTED_RID`.

## [0.1.0] - 2026-12-14

- Public release.
