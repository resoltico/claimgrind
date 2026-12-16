# Changelog

## [Unreleased]

### Action required

- Use `reminder add` in CLI commands and read `caseReference` from `case.attachments` DATA replies.
- Start a fresh installation for the new ledger format. Use `PAYMENT` bindings for payment changes and omit `--expected-revision` from the three payment CLI commands.
- Use `configure --show --format json` in scripts that read settings. `configure --show` defaults to text.
- Read `requirement` in DATA `NOT_OFFERED` replies for case actions. Messages give the unmet requirement, such as a closed case for reopening.
- Handle exit code 2 for an incomplete amount and currency pair in the CLI. This input now produces a field refusal.
- Handle exit code 64 for CLI precondition failures. A mixed batch with malformed frames now exits 64 even when another frame is refused. Pending or unresolved results still take precedence.
- Use an unused file path for attachment downloads. An invalid or occupied path exits 64.
- Regenerate clients or update strict Actor API consumers for the new contract identity. Accept `hostFailure.problem` on `INPUT_INVALID` replies.
- Read the required `role` and `scope` on `HUMAN_PRINCIPAL_REQUIRED` refusals. Allow `restrictedGrants` in `PEOPLE` receipts.
- Allow `reviewFacts` on DATA previews when the received date precedes the incident date.

### Changes

- Review flags a received date before the incident date when opening a case or changing either date. You can still record the actual dates.

### Fixed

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
- `call` and `batch` label assigned operation IDs on stderr. CLI help describes exit 3 as a definite failure, including when a request could not be sent.
- Grant refusals name the role that requires a human account. Reviews and receipts show any capabilities the receiving account cannot use.
- CLI and Web diagnostics use localized role lists, date and currency guidance, and consistent account terms.
- CLI erasure preview and interactive review retrieve the review token from the case. Automation accepts a token file. Help shows the requirements for each form.
- The Web editor labels stale draft comparison separately from fresh review and identifies the original value as the one your draft was based on.
- Conflict comparisons show when an authorized field has no recorded value and keep the draft column in sync with the values sent for fresh review.
- CLI help groups amount and currency where they must be set or cleared together and explains which updates can accompany clearing a decision.

## [0.1.0] - 2026-12-14

- Public release.
