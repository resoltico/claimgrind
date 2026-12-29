# Find the source for a change

Start at the task you can observe. Follow its declaration, the code that supplies facts, and the
adapter that exposes the result. Use [Contributing](contributing.md#verification) to prepare the
checkout and choose broader verification.

## Case identity and relationships

The case opening effect owns the Case ID and issued reference. [CaseIdentityReads](../src/ClaimGrind.Application/Reads/CaseIdentityReads.fs)
resolves selectors from retained openings. [CaseRecord](../src/ClaimGrind.RecordFormat/CaseRecord.fs)
decodes private case state with the supplied opening reference.

[Engine](../src/ClaimGrind.Application/Execution/Engine.fs) resolves operation selectors in the
decision snapshot. [OperationIntent](../src/ClaimGrind.RecordFormat/OperationIntent.fs) records
canonical case IDs for resolved selections. The [relationship read model](../src/ClaimGrind.Application/Reads/CaseLinkReads.fs)
keeps eligible detach controls separate from visible links and counts.
Run the [relationship and erasure tests](../tests/ClaimGrind.IntegrationTests/Cases/CaseLinkPostgresTests.fs)
with `FullyQualifiedName~related-case links`.

## Case listing and reporting

1. Find `case.list` and `case.summary` in the [query identities](../src/ClaimGrind.Application.Contracts/TaskIdentities.fs)
   and the [endpoint declarations](../src/ClaimGrind.Application.Contracts/EndpointDeclarations.fs)
   then find their bindings in the [Wire registry](../src/ClaimGrind.Wire/Api/Endpoints.fs).
2. Follow [ApiRoutes](../src/ClaimGrind.Server/ApiRoutes.fs) through [Service](../src/ClaimGrind.Application/Service.fs)
   to [CaseSetQueries](../src/ClaimGrind.Application/Cases/CaseSetQueries.fs). Lists and reports share the
   [Domain selection rules](../src/ClaimGrind.Domain/WorklistSemantics.fs). In the same snapshot,
   [FamilyReads](../src/ClaimGrind.Application/Reads/FamilyReads.fs) delegates lists to
   [TransactionPages.cases](../src/ClaimGrind.Application/Reads/TransactionPages.fs) and reports to
   [CaseSummaryQuery.read](../src/ClaimGrind.Application/Reads/CaseSummaryQuery.fs). Both use the
   [SQL selection predicate](../src/ClaimGrind.Application/Reads/CaseSelectionSql.fs). The route selects the
   [case list](../src/ClaimGrind.Presentation/Screens/CaseList.fs) or
   [totals](../src/ClaimGrind.Presentation/Screens/CaseTotals.fs) HUMAN presenter.
3. Run the [worklist tests](../tests/ClaimGrind.IntegrationTests/Work/WorklistQueryTests.fs) with
   `FullyQualifiedName~PostgreSQL worklist contracts` for filters, ordering
   and cursor binding. [CaseReferenceTests](../tests/ClaimGrind.IntegrationTests/Operations/CaseReferenceTests.fs)
   checks permanent references through opening, collisions, exact lookup and erasure. Pair the
   worklist checks with [reporting](../tests/ClaimGrind.IntegrationTests/Cases/CaseReportingTests.fs)
   using `FullyQualifiedName~reporting with the published case selection` and the unit filter
   `FullyQualifiedName~pure query selections` for selection and access boundaries.

## CSV export delivery

1. Find the selection, media types, paging headers and failure types in
   [ExportTransport](../src/ClaimGrind.Wire/Export/ExportTransport.fs). The
   [integration guide](integrating.md#csv-downloads) explains how to admit a complete response.
2. Follow [ExportRoutes](../src/ClaimGrind.Server/ExportRoutes.fs) to
   [CsvExport](../src/ClaimGrind.Server/CsvExport.fs) for buffering and to
   [Service.export](../src/ClaimGrind.Application/Service.fs) for preparation, reauthorization and
   audited release. [ScopedTraversal](../src/ClaimGrind.Application/Reads/QueryResults.fs) checks
   membership and ordering for explicit case and reminder pages, and includes report values
   and captions for case reports.
3. Follow [Web CSV admission](../web/src/api/csvExport.ts) or
   [CLI CSV admission](../src/ClaimGrind.Cli/Delivery/ExportBinaryCall.fs) for transport validation.
   The [host regression](../tests/ClaimGrind.IntegrationTests/Server/CsvExportHostTests.fs) exercises
   changed traversal evidence. Use `FullyQualifiedName~paged CSV rejects insertions before the cursor`.
   The [browser CSV journey](../web/e2e/csv-download.spec.ts) exercises byte admission and download.

## Payment correction and financial exports

1. Start at [CaseCorrectPayment](../src/ClaimGrind.Domain/Tasks/Case/CaseCorrectPayment.fs) for
   update inputs, payee retention and entry replacement. [FinancialPosition](../src/ClaimGrind.Domain/FinancialPosition.fs)
   owns exact balances. [CaseDescription](../src/ClaimGrind.Domain/Changes/CaseDescription.fs)
   supplies case balance differences for review, receipts and Activity.
2. Follow [PaymentQueries](../src/ClaimGrind.Application/Cases/PaymentQueries.fs) for permitted
   actions on existing entries and [Payments](../src/ClaimGrind.Presentation/Screens/Payments.fs)
   for the HUMAN payment region. [CaseSummaryQuery](../src/ClaimGrind.Application/Reads/CaseSummaryQuery.fs)
   supplies per-case currency contributions shared by the grouped report and [Cases CSV](../src/ClaimGrind.Wire/Export/CaseCsv.fs).
3. Use `FullyQualifiedName~PostgreSQL financial positions` for
   [integration checks](../tests/ClaimGrind.IntegrationTests/Cases/PaymentPositionTests.fs)
   and the [financial register journey](../web/e2e/financial-register.spec.ts) for browser,
   CLI and service agreement.

## Reminder completion

1. Start at [reminder.complete](../src/ClaimGrind.Domain/Tasks/Reminder/ReminderComplete.fs) or
   [reminder.completeAndPlanNext](../src/ClaimGrind.Domain/Tasks/Reminder/ReminderCompleteAndPlanNext.fs).
   [Reminders](../src/ClaimGrind.Domain/Reminders.fs) and
   [ReminderRules](../src/ClaimGrind.Domain/Tasks/ReminderRules.fs) own reminder state and decisions.
2. The operation routes call [OperationService](../src/ClaimGrind.Application/Execution/OperationService.fs),
   which uses [Engine.prepare](../src/ClaimGrind.Application/Execution/Engine.fs) for preview and execution.
   [WorkQueries](../src/ClaimGrind.Application/Work/WorkQueries.fs) reads the result and
   [ReminderScreen](../src/ClaimGrind.Presentation/Screens/Reminder.fs) presents it.
3. Run the [reminder tests](../tests/ClaimGrind.IntegrationTests/Work/ReminderPostgresTests.fs) with
   `FullyQualifiedName~injected second-effect failure` for atomic
   completion and planning. The unit filter `FullyQualifiedName~reminder timing` checks timing.
   [Browser acceptance](../web/e2e/reminder-completion-foundations.spec.ts) exercises the controls.

## Attachment preview and withdrawal

1. Find `attachment.preview` in the [endpoint declarations](../src/ClaimGrind.Application.Contracts/EndpointDeclarations.fs)
   and `attachment.withdraw` in [AttachmentTasks](../src/ClaimGrind.Domain/Tasks/Attachment/AttachmentTasks.fs).
2. For preview, follow [AttachmentRoutes](../src/ClaimGrind.Server/AttachmentRoutes.fs) through
   [Service](../src/ClaimGrind.Application/Service.fs) to
   [AttachmentReads](../src/ClaimGrind.Application/Reads/AttachmentReads.fs) and
   [AttachmentStorage](../src/ClaimGrind.Application/Storage/AttachmentStorage.fs), which verifies retained
   bytes. The current list reads the rebuildable preview candidate without fetching payloads.
   [Verification](../src/ClaimGrind.Application/Verification/Verification.fs) derives the projection
   from authenticated bytes and each current reference's canonical name. [WireOutcomes](../src/ClaimGrind.Server/WireOutcomes.fs) selects the media type declared by
   [AttachmentTransport](../src/ClaimGrind.Wire/Api/AttachmentTransport.fs).
3. The browser's [attachment panel](../web/src/features/case/CaseAttachments.tsx) calls
   [attachment transport](../web/src/api/attachments.ts) for preview. The
   [viewer build](../web/scripts/attachment-viewer.mjs) has a separate PDF entry. Withdrawal uses
   the [operation routes](../src/ClaimGrind.Server/ApiRoutes.fs) and
   [OperationService](../src/ClaimGrind.Application/Execution/OperationService.fs).
   [Engine](../src/ClaimGrind.Application/Execution/Engine.fs) commits the accepted withdrawal through
   the [write transaction](../src/ClaimGrind.Application/Storage/WriteTransaction.fs).
4. Run the [verification tests](../tests/ClaimGrind.IntegrationTests/Attachments/AttachmentVerificationTests.fs)
   and [ledger test](../tests/ClaimGrind.IntegrationTests/Attachments/AttachmentLedgerTests.fs) with
   `FullyQualifiedName~PostgreSQL attachment replay and metadata` and
   `FullyQualifiedName~attachment ledger binds binary acceptance` for byte proof, withdrawal and erasure. The [attachment browser spec](../web/e2e/attachments.spec.ts)
   checks the published UI and preview boundary.

## Uncertain operation recovery

1. Start with [Recover an uncertain change](integrating.md#recover-an-uncertain-change). Trace the
   operation lookup binding in [Service](../src/ClaimGrind.Application/Service.fs) to
   [OperationQueries](../src/ClaimGrind.Application/Operations/OperationQueries.fs).
2. The browser [reducer](../web/src/operation/operationState.ts) governs transitions.
   [useOperation](../web/src/operation/useOperation.ts) binds browser effects.
   The [recovery banner](../web/src/features/recovery/RecoveryBanner.tsx) opens the
   [recovery panel](../web/src/features/recovery/RecoveryPanel.tsx).
   [RecoveryContext](../web/src/recovery/RecoveryContext.tsx) owns the scoped journal and
   [recoveryLookup](../web/src/recovery/recoveryLookup.ts) owns browser scheduling and read leases.
   [OperationLookup](../web/src/features/recovery/OperationLookup.tsx) handles direct lookup by ID.
   [Owner scope](../web/src/protocol/ownerScope.ts) binds active edits to the session. The
   [journal protocol](../web/src/protocol/recoveryJournal.ts) retains principal scope across sessions
   and supplies durable records for the [IndexedDB adapter](../web/src/recovery/indexedJournal.ts).
   The [CLI recovery component](../src/ClaimGrind.Cli/Recovery/) owns its local recovery records.
3. Run the [lookup tests](../tests/ClaimGrind.IntegrationTests/Operations/OperationLookupTests.fs) with
   `FullyQualifiedName~Bounded operation lookup` for pending and final
   lookup and disclosure. The [recovery journal spec](../web/e2e/recovery-journal.spec.ts),
   [scheduler spec](../web/e2e/recovery-scheduler.spec.ts) and [browser settlement test](../web/tests/unit/operation/OperationSettlement.test.tsx)
   distinguish status lookup from retrying a submission.

## Running the checks

Build the selected project before using `--no-build`. For PostgreSQL walks, use the integration
project and its settings. Substitute the filter from the walk in this example.

```sh
dotnet build tests/ClaimGrind.IntegrationTests --configuration Release --no-restore
dotnet test --project tests/ClaimGrind.IntegrationTests --configuration Release --no-build --no-restore \
  --zero-tests-policy=strict --filter 'FullyQualifiedName~PostgreSQL worklist contracts' \
  -- --settings=eng/expecto.integration.runsettings
```

[Contributing](contributing.md#verification) gives the unit command and the published browser
spec selector. Run `bash eng/verify.sh --help` for stages and acceptance selectors.
The [runner](../eng/verify.sh) uses the same stage names for help and dispatch.

## Format owners

Use the owner’s declaration to find the current version and admission rules.

| Boundary | Declaration |
| --- | --- |
| Product release | [Build properties](../Directory.Build.props) |
| HTTPS requests and replies | [OpenAPI source](../src/ClaimGrind.Wire/Api/OpenApi.fs) and [published contract](../contracts/openapi.json) |
| Register, ledger and recovery witness | [Installation format](../src/ClaimGrind.RecordFormat/InstallationFormat.fs) and [SQL integrity](../db/schema-integrity.md) |
| Reply settlement and recovery | [Change consequences](../src/ClaimGrind.Application.Contracts/ReplyKind.fs) |
| Recommended actions and next steps | [Reply presentation](../src/ClaimGrind.Presentation/Documents/ReplyPresentation.fs) |
| Canonical business-value codecs | [ValueFormat](../src/ClaimGrind.ValueFormat) |
| Pagination tokens | [Cursor encoders and decoders](../src/ClaimGrind.RecordFormat/Cursors.fs) |
| CLI and browser recovery records | [CLI journal](../src/ClaimGrind.Cli/Recovery/RecoveryJournal.fs) and [browser journal protocol](../web/src/protocol/recoveryJournal.ts) |
| Browser preferences | [Preference store](../web/src/presentation/preferences.ts) |
| Stored browser sessions | [Session storage](../src/ClaimGrind.Application/Storage/SessionStore.fs) and [ticket protection](../src/ClaimGrind.Server/Security.fs) |
| Session limits and the person's activity | [Session end](../src/ClaimGrind.Application.Contracts/SessionEnd.fs), its [headers](../src/ClaimGrind.Wire/Api/SessionActivity.fs) and [what counts as input](../web/src/session/personInput.ts) |
| Public asset manifest | [Build plugin](../web/scripts/public-assets.plugin.mjs) and [server admission](../src/ClaimGrind.Server/PublicAssets.fs) |

## Other starting points

- [Project boundaries](contributing.md#project-boundaries) and the
  [compiled reference policy](../tests/ClaimGrind.Tests/Architecture/ProjectReferences.fs) map
  dependencies. Start the terminal path in [the CLI entry point](../src/ClaimGrind.Cli/Program.fs)
  and the browser path in [the workspace shell](../web/src/shell/Shell.tsx).
- [Contract generation](contributing.md#generated-contracts) shows how to check the output of the
  [generator](../eng/ClaimGrind.ContractGenerator/Program.fs). Change declarations and codecs at
  their source. HUMAN reads share the [document envelope](../src/ClaimGrind.Presentation/Documents/HumanDocuments.fs)
  and [screen codec](../src/ClaimGrind.Wire/Codecs/ScreenCodecs.fs). Feature presenters compose the document.
- [Schema integrity](../db/schema-integrity.md) links the storage owners and independent SQL
  witnesses. [Baseline admission](../src/ClaimGrind.Application/Storage/Schema/Baseline.fs) hashes the
  installed schema bytes. Follow [case-family acquisition](../src/ClaimGrind.Application/Storage/CaseFamilyAcquisition.fs)
  for bounded decision and receipt reads, or [person acquisition](../src/ClaimGrind.Application/Storage/PersonAcquisition.fs)
  for person restoration. [Verification and release](contributing.md#releases) describes qualification
  and publication.
