# Synthetic case walkthrough

Follow [Install a fresh register](../docs/operating.md#install-a-fresh-register), use fresh CLI state,
and use matching service and CLI builds. [Getting started](../docs/getting-started.md) supplies
local HTTPS, identity and owner setup. Configure the CLI using
[CLI use](../docs/integrating.md#cli-use); it receives no database credential.
Use synthetic data only. The selected account needs Case handler and Payment recorder for all cases;
Owner alone supplies no case rights.

From the repository root, open the case. Copy its Case ID into `binding.target.caseId` in the remaining sample inputs before sending them in order.

```sh
claimgrind call < examples/01-open.json
# Copy the Case ID from the receipt before sending the remaining inputs.
claimgrind call < examples/02-decide.json
claimgrind call < examples/03-record-payment.json
claimgrind call < examples/04-close.json
claimgrind call < examples/05-reopen.json
claimgrind call < examples/06-revise-decision.json
```

The sixth call changes the recorded decision. Its omitted basis stays as recorded. Include
`"field:decisionBasis": null` to clear it.

Each successful change returns ACCEPTED and exit 0. Check each reply before sending the next input. A correlated NOT_SENT preparation failure means the intended operation has not been dispatched. The case ends at version 6, open, with EUR 750 paid against EUR 800 payable. No money is transferred or refunded. Structured calls carry the task, binding and declared input-token map. Creation has no target in its
binding. ClaimGrind assigns the permanent reference. The sample policy number is a searchable business fact. Payment changes update case totals
and a payment record, so history can contain more entries than case versions. Human verbs use the same contract; after step
three, inspect the next frame offline using the reference from your receipt:

```sh
claimgrind case close CC-7K3M-Q8T2-PW6D-X9HR-49 --outcome other --expected-revision 3 --dry-run
```

`help verbs` lists the grammar. `--preview` requests a review without recording; execution checks the
locked current state and rights again. Verbs default to text; `--format json` exposes the typed reply.

The remaining changes require a human Data steward grant:

```sh
claimgrind call < examples/07-void.json
claimgrind call < examples/08-reinstate.json
claimgrind case get CC-7K3M-Q8T2-PW6D-X9HR-49 --format json
# Set binding.erasureReviewToken in 09-erase.json to the returned erasureReviewToken.
claimgrind call < examples/09-erase.json
```

The example token is a placeholder. Acquire a token after step eight and preserve it with the
reviewed request. Changes to the case, its owned contents or a covered relationship require a new
review before erasure.

The erased case retains its ID, reference and version 9. Related live case/payment/work/reminder/note payloads are
removed; change metadata remains. Erasure does not remove WAL, backups or external copies.

## Preserve the dispatched ID

The numbered files omit operationId. The CLI mints a UUIDv7 at dispatch, prints an `operation-id UUID` line to stderr and records
its identity. First execution is allowed for ten minutes; an accepted change remains replayable after
expiry while its retained content and current disclosure permit it.

For an exact retry, insert the printed ID as `input.operationId` and preserve every other input value.
Resending an ID-less file creates a separate operation. Do not infer an uncertain result from another
refusal or transport failure. Retain the exact dispatched frame until its answer is confirmed.

Reply frames contain endpoint, operationId, delivery and result. Delivery is NOT_SENT, DELIVERED or
UNCERTAIN; it describes transport progress, not acceptance. JSON calls return DATA projections for
automation. Human text verbs request HUMAN documents with the server's presentation Screen and typed
interaction context.

## Check an unconfirmed change

`claimgrind operation get OPERATION_ID` returns an accepted receipt, a pending finalAt deadline, or final
NOT_ACCEPTED for your account after locked absence confirmation. `recovery list` and
`recovery check ATTEMPT_ID` use the current account/installation; add `--format json` for automation.
Interactive checks repeat pending answers until final. Restart recovery keeps identity only and cannot
recreate a business request. See [delivery recovery](../docs/integrating.md#recover-an-uncertain-change).
