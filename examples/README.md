# Synthetic case walkthrough

Follow [Install a fresh register](../docs/operating.md#install-a-fresh-register), use fresh CLI state,
and use matching service and CLI builds. [Getting started](../docs/getting-started.md) supplies
local HTTPS, identity and owner setup. Configure the CLI using
[CLI use](../docs/integrating.md#cli-use); it receives no database credential.
Use synthetic data only. The selected account needs Case handler and Payment recorder for all cases;
Owner alone supplies no case rights.

From the repository root, make a private working copy of the samples and open the case.

```sh
claimgrind_examples="$(umask 077 && mktemp -d)"
cp examples/[0-9][0-9]-*.json "$claimgrind_examples/"
claimgrind call < "$claimgrind_examples/01-open.json"
```

Copy the receipt's Case ID into `input.binding.target.caseId` in each remaining sample before
sending it. Keep the case reference for the CLI examples below.

```sh
claimgrind call < "$claimgrind_examples/02-decide.json"
claimgrind call < "$claimgrind_examples/03-record-payment.json"
claimgrind call < "$claimgrind_examples/04-close.json"
claimgrind call < "$claimgrind_examples/05-reopen.json"
claimgrind call < "$claimgrind_examples/06-revise-decision.json"
```

The sixth call changes the recorded decision. Its omitted basis stays as recorded. Include
`"field:decisionBasis": null` to clear it.

Each successful change returns `ACCEPTED` and exit 0. Check each reply before sending the next input.
A correlated `NOT_SENT` preparation failure means the intended operation has not been dispatched.
After the sixth change, the case is open at version 6 with EUR 750 paid against EUR 800 payable.
These are records of financial activity. The sample policy number is searchable.

To inspect the close request offline after the payment, use the reference from your receipt:

```sh
claimgrind case close CASE-REFERENCE --outcome other --expected-revision 3 --dry-run
```

`help verbs` lists the grammar. `--preview` requests a review without recording; execution checks the
locked current state and rights again. Verbs default to text; `--format json` exposes the typed reply.

The remaining changes require a human Data steward grant:

```sh
claimgrind call < "$claimgrind_examples/07-void.json"
claimgrind call < "$claimgrind_examples/08-reinstate.json"
claimgrind case get CASE-REFERENCE --format json
# In your private copy, set input.binding.erasureReviewToken to the returned erasureReviewToken.
claimgrind call < "$claimgrind_examples/09-erase.json"
```

The example token is a placeholder. Acquire a token after step eight and preserve it with the
reviewed request. Changes to the case, its owned contents or a covered relationship require a new
review before erasure.

The erased case retains its ID, reference and version 9. Related live case/payment/work/reminder/note payloads are
removed; change metadata remains. Erasure does not remove WAL, backups or external copies.

## Preserve the dispatched ID

The numbered files omit `operationId`. Before dispatch, the CLI mints a UUIDv7 and prints an
`operation-id UUID` line to stderr. Submit a new operation within ten minutes of minting its ID.
An accepted change remains replayable after expiry while its retained content and current access
permit it.

For an exact retry, insert the printed ID as `input.operationId` and preserve every other input value.
Resending an ID-less file creates a separate operation. Do not infer an uncertain result from another
refusal or transport failure. Retain the exact dispatched frame until its answer is confirmed.

Reply frames contain endpoint, operationId, delivery and result. Delivery is NOT_SENT, DELIVERED or
UNCERTAIN; it describes transport progress, not acceptance. JSON calls return DATA projections for
automation. Human text verbs request HUMAN documents with the server's presentation Screen and typed
interaction context.

## Check an unconfirmed change

`claimgrind operation get OPERATION_ID` returns an authorized receipt, a pending `finalAt`
deadline, or final `NOT_ACCEPTED` after locked absence confirmation. If the operation is recorded
outside your access, lookup returns `RESOURCE_UNAVAILABLE`. Keep the original operation and pause
resend. Use `recovery list` to read the private journal offline and `recovery check ATTEMPT_ID` to
check an attempt under its account and installation. Add `--format json` for automation. The
journal keeps the identity and recovery metadata. Retain the exact request separately. See
[delivery recovery](../docs/integrating.md#recover-an-uncertain-change).
