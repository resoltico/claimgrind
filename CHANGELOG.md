# Changelog

## [Unreleased]

### Action required

- Configure production IdPs for failed-login throttling and restricted client scope and role mappings.

### Changes

- Identity provider guidance recommends MFA for Owner and Data steward accounts.

### Fixed

- Request logs distinguish origin, fetch-metadata and bearer-with-Origin refusals while preserving the `ORIGIN_REJECTED` response.

### Security

- Evaluation CAs are limited to stack names and 31 days; setup deletes the signing key after issuing certificates.
- The evaluation realm temporarily locks accounts after repeated failed logins and disables full scope on its clients.
- After primary runtime credential exposure, verify access projections and rebuild divergences under maintenance before resuming traffic.
- Request logs attribute accepted and refused operations to the identified requester instead of inferring an actor from accepted receipts.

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
