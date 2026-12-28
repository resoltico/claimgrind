# Integrating

Use the human CLI for interactive work, structured calls for automation, or HTTPS for your own client.
The [OpenAPI contract](../contracts/openapi.json) specifies exact requests, replies and byte bounds.
The [catalog](../contracts/catalog.json) supplies meanings and choices. `claimgrind help` derives
verbs and flags from task declarations.

Use matching server, browser and CLI builds. Regenerate integrations when the contract identity changes.
Retain pending operation IDs and recovery files when replacing builds. Check them under their original
installation and account scope before retrying. Unreadable recovery records still require investigation.
`claimgrind version --json` includes `contractIdentity`, the lowercase SHA-256 identity used in
the CLI's HTTPS requests. A typed HTTP 409 `CONTRACT_MISMATCH` can include
`ClaimGrind-Host-Contract` with the responding host's identity, including before account admission.
The CLI reports both identities in human diagnostics when it admits that header.
The generated [TypeScript client](../contracts/client.ts) provides types, endpoint/task metadata and
transport constants and structural response guards derived from Wire schemas. Invoke them after strict
byte admission; interpretation, ownership and operation correlation remain consumer checks. They preserve
strings and check declared Gregorian dates, scalar/UTF-8 bounds and complete pattern consumption. The
generator refuses unsupported scalar formats and regex syntax rather than emitting an unchecked browser
pattern. Its supported syntax is deliberately finite; it does not translate arbitrary native regexes.
The browser and CLI admit response bytes before applying the endpoint structure. Timestamp strings
retain their precision.

`case.decide` records the first payment decision on an open case. Use `case.reviseDecision` for
an existing decision. For `case.correct`, authored fields select the affected group. Use
`group:decision` with `CLEAR` to remove a decision and omit its fields in that request. Values
omitted from an update remain recorded, and `null` clears a clearable value. An update that leaves
all values as recorded returns `NO_CHANGES` without an accepted operation.

Case list replies and Cases CSV include the policy number and insurer claim reference. CSV also
includes incident date and country. Search folds accents in Latin, Greek and Cyrillic. A reference
with invalid check digits adds a notice to the search results.

Actor endpoints can return `REQUESTER_NOT_ACTIVE` with the requester state. Area access refusals
use `NOT_AUTHORIZED`, as does `case.open` for an active requester who lacks installation registration
permission. A missing item and an item outside the caller’s access return the same
`RESOURCE_UNAVAILABLE` reply. An ended browser session returns HTTP 401 before antiforgery validation.
An antiforgery token of an earlier session in the same browser returns HTTP 403 `ANTIFORGERY_REJECTED`. `sessionName`
in the `/api/session` reply stays the same for one browser session and differs for the next; it grants nothing.

A HUMAN requester document can carry `viewRefusals` on its subject. Each entry supplies the Core’s
advice for an unavailable read view, keyed by its endpoint. The browser uses that advice without
querying the unavailable view.
A separate `caseOpenRefusal` supplies the opening decision’s advice for the creation route.

## HTTP admission

The Web host reserves paths beginning with `/api` or `/health`. An unrecognized path with either
prefix returns HTTP 404 with JSON diagnostic `ENDPOINT_MISSING`. Kestrel rejects a percent-encoded
NUL in a request path during parsing. HTTP/1.1 uses status 400. HTTP/2 resets that stream with
`PROTOCOL_ERROR`. [HTTP/2 malformed messages](https://www.rfc-editor.org/rfc/rfc9113#section-8.1.1)

A pre-invocation 503 can identify session storage unavailability, service shutdown, an
unavailable witness or an inactive register generation. Treat the declared code and execution
phase together. For an operation without a conclusive receipt, use its original ID to recover
settlement. A definite `FAILED` response with `CORE_STORE_UNAVAILABLE` also uses 503 and keeps its
application reply body. Determine settlement from the admitted reply. The HTTP status alone does
not determine replay safety.
Browser sign-out reports an unconfirmed outcome separately and can be retried locally.

The OpenAPI extension `x-claimgrind-json-profile` is part of the API identity. It defines the
65,536-byte request cap (including upload manifests), the 4,194,304-byte JSON reply cap, and the
JSON byte profile used by generated TypeScript consumers. The limits include whitespace. An
otherwise valid body at the cap is admitted. The host refuses a declared overage from the headers and
an undeclared one while it reads, with typed HTTP 413 `BODY_TOO_LARGE` and `NOT_STARTED`. HTTP/1
replies then close the connection.

The host decides what the headers allow before it asks for a body, and an earlier refusal keeps its
own status, code and execution phase. If the declared length exceeds the transport cap active at the
refusal, an HTTP/1 reply sends `Connection: close`. This includes an upload refused before the
larger multipart cap takes effect. Host shutdown during a body read returns `503 RUNTIME_STOPPING`
with `NOT_STARTED` while the reply connection remains available. An oversized reply cannot settle
the request.

Send `Expect: 100-continue` with an attachment upload over HTTP/1.1, and send the file only once the
host answers 100: a client that is still sending when a refusal closes the connection can lose the
reply. HTTP/2 needs no such header. After a refusal the host still receives and discards an HTTP/2
body for up to two seconds, for a limited number of refusals at once ([request
admission](operating.md#request-admission)). When an attachment upload proves invalid part-way, the
host receives and discards the rest, at most until the transfer's deadline, and the client then gets
the reason. In three cases a client that needs more than about five seconds to send the rest still
gets `INTERNAL` with `STARTED_UNCONFIRMED` instead: during a shutdown, when any other body proves
invalid part-way, and beyond the number of such uploads that the host receives at once, four for one
principal and 32 in all. Look the operation up before you repeat it.

Actor API `INPUT_INVALID` replies can carry a `problem` with a closed reason. A `HEADER` problem
names the declared header. A `BODY` problem supplies a JSON pointer, with the empty pointer denoting
the whole body. Header checks can run before authentication. Body diagnostics require authentication.
They omit submitted values and undeclared member names.

Send an uncompressed request. Any `Content-Encoding` other than `identity` returns HTTP 415.
Send one UTF-8 JSON document with no leading BOM. Objects and arrays count toward the 32-container
depth limit, including the root container and empty containers. An attempted 33rd container is
refused. Strings and decoded member names admit Unicode scalar values except noncharacters.
An interior U+FEFF in a string is allowed. Escaped U+0000 is allowed in JSON strings and member names. Typed text fields can refuse it. Repeated decoded member names are refused even when
their escapes differ. Numbers use integer spelling, with no fractional part or exponent, and
must be in the inclusive range −9,007,199,254,740,991 to 9,007,199,254,740,991. JSON Schema
applies after byte admission. Field constraints such as `x-claimgrind-maxUtf8Bytes` can further
restrict an otherwise admitted value.

Send a single JSON Content-Type field, either `application/json` or `application/json; charset=utf-8`.
Media and charset token matching is case-insensitive. A quoted charset is allowed. Repeated,
comma-coalesced, malformed, unsupported and extra parameters are refused with HTTP 415. Apply the
same admission to JSON responses. Multipart has its own boundary, part and identity encoding rules.

API paths use exact spelling, including case. Query strings do not change route matching.
Unknown API paths return typed HTTP 404. Wrong methods return typed HTTP 405 with the supported
methods in `Allow`. On represented endpoints send at most one `ClaimGrind-Representation` field with
the exact token `HUMAN` or `DATA`. Field names are case-insensitive, and ordinary surrounding
field whitespace is allowed. Omission selects DATA. Repeated, lowercase and list values are refused.
CSV, attachment download and preview, and the host session and logout endpoints refuse this field.
Attachment upload accepts it.

## Authenticate

An administrator registers the exact principal: issuer, account kind and immutable subject/client ID.
A display name or email address grants no access. See [Accounts and access](people-and-access.md).

For the CLI, start with `claimgrind help configuration` and `claimgrind configure`. Keep public connection
settings in the profile and supply credentials through the documented private-file settings. Use
`claimgrind help shell` and the chosen command’s help for sign-in flows and failures.

A browser obtains its session through the configured identity provider. Cookie writes require the
antiforgery token; bearer clients follow their own authentication gates. Origin, session, installation
and contract checks remain server-owned. Hosting and credential admission are described in
[Operating](operating.md#identity-and-hosting).

For a direct HTTPS client:

1. For a person's token, sign in with a [second factor](operating.md#second-factors). Without one, every
   request is answered `SECOND_FACTOR_REQUIRED`.
2. Use the endpoint's declared method and representation header.
3. Send the current contract identity and installation binding where the endpoint requires them.
4. Complete the declared authentication and antiforgery requirements before dispatch. A change that
   needs an [approval](operating.md#approvals) carries it as `ClaimGrind-Approval`, one ID token
   beside the bearer token; without a valid one it is answered `APPROVAL_REQUIRED` and records nothing.
   See [Approve a change](#approve-a-change). A person who reads the disclosure trail
   [needs one too](#read-the-disclosure-trail-with-an-approval).
5. Keep credentials out of URLs, entered business facts, logs and exported files.

Host failures are separate from Core outcomes. Their HTTP status and execution phase determine whether
an operation could have started. Do not infer delivery from a generic HTTP error or an interrupted
connection; use the recovery procedure below.

A 429 reply with `RATE_LIMITED` and phase `NOT_STARTED` recorded nothing. Wait as long as `Retry-After`
says, then send the same request again. Each principal has a [change budget](operating.md#change-budgets)
and an [upload budget](operating.md#attachment-transfer-budgets).

### Approve a change

`requiresApproval` says whether a command needs an approval: in the generated client's
`taskDefinitions` for every command, and in a DATA review, where it is present and `true`. The
service checks everything else first, so a request that it would refuse anyway, and one that already
has its receipt, needs none.

1. Choose the operation ID and fix the whole request. Preview it.
2. Compute the request's fingerprint, as below.
3. Have the person sign in with the [approvals client](operating.md#approvals): the authorization code
   flow with S256 PKCE, `scope=openid`, `prompt=login`, `max_age=0` and the fingerprint as `nonce`.
4. Send the request unchanged, with the person's own bearer token and the ID token of that sign-in in
   `ClaimGrind-Approval`. The approval counts for five minutes and for that person only.

Never write an approval to a log or a URL. A batch of requests needs one approval for each.

**The operation ID must be random.** The fingerprint passes through the identity provider and the
browser's history. Whoever sees it can test guesses, such as every role for a known person, unless the
request also holds something that cannot be guessed. Use a UUID version 7 whose 74 free bits come from
a cryptographic random source, not from a counter.

The fingerprint is the SHA-256 digest of the bytes below, as base64url without padding.
[`ApprovalFingerprint`](../src/ClaimGrind.Application.Contracts/ApprovalFingerprint.fs) owns the form.
A *length* or *count* is an unsigned 32-bit big-endian integer, and *framed* means the length in
bytes followed by the UTF-8 text.

1. The framed label `claimgrind/step-up/1`.
2. The count of fields.
3. For each field: its framed name, one byte for its kind, and its framed value.

| Kind | Value |
|---|---|
| 0 | Missing; empty |
| 1 | Text, exactly as sent; a UUID in lowercase with hyphens |
| 2 | Integer, in decimal digits |
| 3 | Boolean: `true` or `false` |
| 4 | An input sent as `null`; empty |
| 5 | Case reference: as sent in the target; in an input, in its issued form |
| 6 | Case ID: a UUID in lowercase with hyphens |
| 7 | The whole installation, as a role's scope; empty |

The fields are, in this order:

| Name | Value |
|---|---|
| `installation` | Installation ID, as text |
| `person.kind`, `person.issuer`, `person.subject` | `HUMAN`, and the person's `iss` and `sub`, as text |
| `operation` | Operation ID, as text |
| `command` | Task ID, such as `people.grant` |
| `target.kind` | `case`, `payment`, `work`, `note`, `attachment`, `party`, `link`, `reminder` or `person` |
| `target.case` | The case, as reference or ID; missing for a person and for a new case |
| `target.id` | ID of the person, payment, note, attachment, party, link or reminder, as text; missing for a new one and for a case |
| `target.revision` | The expected revision; missing where the request has none |
| `target.review` | The erasure review token, as text; missing where the request has none |
| `inputs.count` | The number of inputs that are not rows |
| `inputs.` and the input's ID | One field for each input, sorted by the bytes of the name. The IDs are those in `taskDefinitions`, such as `input:role` |
| The collection's ID and `.rows` | For each collection sent, sorted likewise: its number of rows |
| The collection's ID, `[0].count` and `[0].` with each input's ID | For each row, counted from 0: the number of its inputs, then each input, sorted likewise |

Check your implementation against these examples. In all of them the installation ID is
`5f0c2a52-1f0b-4a55-9d0a-6a1f3f8a0001`, and the person's issuer and subject are
`https://identity.test/realms/claimgrind` and `owner-1`.

<!-- approval-fingerprint-examples -->
```json
[
  {
    "input": {
      "task": "people.grant",
      "operationId": "019aa6a0-0000-7000-8000-000000000001",
      "binding": {
        "kind": "PEOPLE",
        "actorId": "019aa6a0-0000-7000-8000-0000000000a1",
        "expectedRevision": 3
      },
      "inputs": {
        "input:role": "AUDITOR",
        "input:scope": {
          "kind": "INSTALLATION"
        }
      }
    },
    "fingerprint": "1GqY5m0idxtz9Phn0Wu_gfyas85RyFKBx2nDSXHDAO0"
  },
  {
    "input": {
      "task": "people.setProfile",
      "operationId": "019aa6a0-0000-7000-8000-000000000001",
      "binding": {
        "kind": "PEOPLE",
        "actorId": "019aa6a0-0000-7000-8000-0000000000a1",
        "expectedRevision": 3
      },
      "inputs": {
        "input:profile.displayName": "Anna",
        "input:profile.contact": null
      }
    },
    "fingerprint": "9QLUh1rmt8a2xju8Fv4z0uEAlVRL-EeOdlocnoWHa-Q"
  },
  {
    "input": {
      "task": "people.admit",
      "operationId": "019aa6a0-0000-7000-8000-000000000001",
      "binding": {
        "kind": "PEOPLE",
        "expectedRevision": 0
      },
      "inputs": {
        "input:principal.kind": "HUMAN",
        "input:principal.issuer": "https://identity.test/realms/claimgrind",
        "input:principal.subject": "anna",
        "input:profile.displayName": "Anna Bērziņa",
        "input:grants": [
          {
            "input:role": "AUDITOR",
            "input:scope": {
              "kind": "INSTALLATION"
            }
          },
          {
            "input:role": "CASE_READER",
            "input:scope": {
              "kind": "CASE",
              "target": {
                "kind": "ID",
                "caseId": "019aa6a0-0000-7000-8000-0000000000c1"
              }
            }
          }
        ]
      }
    },
    "fingerprint": "mZK3IqDkXnGkUSdiL3xKPXySHXc6wiO-OAvwuR5_edA"
  },
  {
    "input": {
      "task": "case.erase",
      "operationId": "019aa6a0-0000-7000-8000-000000000001",
      "binding": {
        "kind": "CASE",
        "target": {
          "kind": "ID",
          "caseId": "019aa6a0-0000-7000-8000-0000000000c1"
        },
        "expectedRevision": 7,
        "erasureReviewToken": "review-token"
      },
      "inputs": {}
    },
    "fingerprint": "nGbWCssTNlPYEHEE9_BJErl1OsfDYgPfC-K8vZ_8kHc"
  }
]
```

The first one has 14 fields. The last three are `inputs.count` with the integer `2`, `inputs.input:role`
with the text `AUDITOR` and `inputs.input:scope` with kind 7.

### Read the disclosure trail with an approval

`disclosure.trail` is the only read that needs an approval, and only of a person. A service account with
the Auditor role reads it with its own token alone; an approval or a proof that it sends changes
nothing. A person without an approval is answered `APPROVAL_REQUIRED`, after every other check, so a
client can send the read once without one to learn whether anything else is wrong.

1. Choose the filters, and draw a new ID for the approval: a random UUID. The
   [rule for operation IDs](#approve-a-change) holds here too. The filters are easy to guess, and this ID
   is all that hides them from someone who sees the fingerprint.
2. Have the person sign in as for a change, with the fingerprint of the read, below, as `nonce`.
3. Send the read with the person's bearer token, the ID token in `ClaimGrind-Approval` and the ID in
   `ClaimGrind-Approval-Id`, within five minutes.
4. The reply carries a proof in the header `ClaimGrind-Approval-Proof`. Send it back in the same header,
   without the approval, for every further page and every later read with the same filters.

The proof ends 30 minutes after the sign-in that approved the read. Using it does not extend it, and
every proof from one approval ends at the same moment. Its first part, up to the full stop, is that
moment in seconds since 1970; the rest is for the service alone. Without a proof, with an ended one, or
with one for another person or other filters, the answer is `APPROVAL_REQUIRED`. A new approval then
continues at the same cursor.

A proof does not name the session: the same person may use it after signing in again, until it ends. It
never replaces a valid session or the Auditor role, which the service checks for each page. Keep it in
memory only, never in a URL, a file or a log.

The fingerprint has the form above. After `installation` and the three `person` fields come:

| Name | Value |
|---|---|
| `approval` | The approval's ID, as text |
| `read` | `disclosure.trail`, as text |
| `filters.actorId` | Account ID, as text |
| `filters.caseId` | Case ID |
| `filters.caseReference` | Case reference, as sent |
| `filters.kind` | Event kind, as text |
| `filters.from`, `filters.until` | The instants, as sent |
| `filters.fromDate`, `filters.throughDate` | The dates, as sent |

All of them are always there; a filter that the read does not use has kind 0. The cursor and the limit
are not covered. In these examples the approval's ID is `8c1d5f6e-2b7a-4c39-9e41-7d0a5b6c8f12`; the
installation and the person are those above.

<!-- trail-fingerprint-examples -->
```json
[
  {
    "input": {
      "limit": 50
    },
    "fingerprint": "K2P9IF7sCfghThsvGsiSTs-NOuHkwoW-aMPQvsUkHBU"
  },
  {
    "input": {
      "actorId": "019aa6a0-0000-7000-8000-0000000000a1",
      "caseId": "019aa6a0-0000-7000-8000-0000000000c1",
      "kind": "CASE_READ",
      "from": "2026-11-04T06:00:00.000000Z",
      "until": "2026-11-05T06:00:00.000000Z",
      "limit": 50
    },
    "fingerprint": "E_NmXNqf_4Hq5HtdpF5jlLTZ0RbsPpt4qlsBqsRQzxc"
  },
  {
    "input": {
      "caseReference": "CC-XE9K-MAK4-MB6P-FXMR-33",
      "fromDate": "2026-11-04",
      "throughDate": "2026-11-05",
      "limit": 50
    },
    "fingerprint": "hNE8lqiy3miVv4rGa1eUb07RzHln6yt__6dDP-WPMoc"
  }
]
```

## Read

Choose a read by the question you need answered: a case, a work view, reminders, notes, attachments, payments,
people, access history or the status of an operation. Read the catalog and command help for available
filters and choices.

```sh
claimgrind help case list
claimgrind case list
claimgrind case get CC-7K3M-Q8T2-PW6D-X9HR-49
claimgrind people history
```

Every HUMAN read uses the shared `HumanReadReply` and `HumanDocument` grammar. Operation outcomes
embed that same document. Its closed subject identifies the resource; screen regions, actions, links,
continuation, observation basis, disclosure and history describe the current presentation. DATA replies
retain endpoint-specific automation types. Render the entries a document supplies: the Core leaves out
facts without a value, and an entry region, section or table region left empty carries its declared
empty message (`emptyId`). Withheld and erased details remain as `ABSENT` disclosure entries, and
correction groups (`currentGroups`) keep absent before-values. Use the supplied row recommendations,
view and column prominence, typed state details, review modes, collection labels and presentation
tones. A REVIEWED response supplies ordered facts with display mode, prominence and optional group
headings. Its subject supplies an acknowledgement or an exact confirmation target. Creation reviews
also supply missing-field labels. Before accepting consent, a human client requires a readable
subject, consequence and confirmation. Opening identifies the pending reference in place of
a consequence notice. The reviewed action, the typed subject and any selected child must agree
with the frozen request. For an existing case, `subject.case` carries the case ID and issued
reference from the same authorized observation. The displayed reference, case link and any exact
case confirmation must agree with that pair. A current authorized case read can corroborate the
pair. If the review is incomplete, return to the draft and request a new review.

Use opaque continuations exactly as returned. Cases and Reminders bind the continuation to the
requester, installation, filter and relevant business date. Changes to the authorized membership
or canonical order return `TRAVERSAL_CHANGED`. Reports also bind the underlying contributions
and account captions. On `TRAVERSAL_CHANGED`, restart from the first page. Continuation tokens
belong to the build and installation that issued them.
Case and reminder list pages carry `viewCounts` in DATA and a `VIEW_COUNTS` region in HUMAN;
the counts ignore the search text, as [work view counts](#work-view-counts) describes.
Rows and counts come from one authorized read before paging. Continued pages show current authorized
values for fields outside their membership and order. Timeline and people history traverse
immutable accepting positions and apply current disclosure on every read. The access-request inbox binds its continuation to the authorized
requester and the unexpired membership and last-seen order. A refresh that moves a requester,
a new or dismissed request, or expiry that changes membership returns `TRAVERSAL_CHANGED`.
Start the traversal again without the cursor.

`traversal` chooses what a continued case list, reminder list or access-request inbox does when it
changed since its first page:

- `END_ON_CHANGE`, the default, returns `TRAVERSAL_CHANGED`, so the pages you collected always belong
  together. Use it to read a whole list.
- `KEEP_POSITION` returns the page that now follows the position in the cursor, also when the row at
  that position moved or is gone. Use it to show one page and to read that page again. `listChanged`
  is then `true`, and stays so on later pages. It means that the membership or order of the list, as
  the requester may see it, has changed since the first page was read. A write that changes neither
  is not reported, and rows hidden from the requester never count. A first page always has `false`.

Both modes refuse the same cursors: those of the other mode, of another requester, filter or order,
and of another business date, which returns `TRAVERSAL_CHANGED`. Access is checked on every page.

A cursor is sealed, so only the server can read the position in it: for cases the order's date and the
reference, for reminders the due date and ID, for access requests the time and identity last shown.

The people directory orders by immutable account ID. Grants order by role and scope, and case
lookups use immutable IDs. These remain live selections for choosing a currently eligible item.
A row that continues to match retains its position. An item that becomes eligible behind the
cursor can appear on a fresh traversal. Case history, disclosure history, payments, notes and attachments
use immutable accepting or recording positions. Their pages apply current authorization and
retention. A newly hidden or withdrawn item can therefore disappear from subsequent pages.

An empty initial `case.list` DATA page sets `authorizedScopeEmpty` when the requester has no
readable cases with the filters removed. A zero-case `case.summary` page uses the same scope
check. HUMAN supplies the empty-state message. Derive clear-filter controls from the active
selection.

When the search text is a readable issued reference, `case.list` can return an
`exactReference` alongside the selected rows, even when filters exclude that case.
The separate match does not add a row to the list, its counts, the report or CSV.

An `Affordance` carries `task`, `labelId`, `binding`, scalar-or-null `seeds`, `editable`, contextual
`choices` and `blocked`. The task-discriminated union associates each operation with its binding
shape and its declared editable input IDs. A particular control may offer a subset. Read task kind,
endpoint, consequence, creation and input metadata from `taskDefinitions`.
A blocked case action can return `NOT_OFFERED` with a `requirement` code. For example, `CLOSED`
means that the case must be closed before the action can run. HUMAN replies describe the same
requirement in their advice message.
Operation bindings, creation basis, revision bounds, fixed-seed policy, correction-field activation and
scope-selection rules are supplied by shared declarations. Native acquisition uses the pure
`SubmissionAssembly` facade; browser acquisition interprets generated `taskDefinitions.binding`,
`defaults`, input policies and `submissionSelection`. Explicit authored atoms, including null, false,
zero and empty text, retain their presence. UPDATE seeds stay display hints until explicitly authored;
noneditable fixed inputs remain immutable. Installation scope requires an explicit selection. A case scope carries exactly one case selector.
Send `"input:scope":{"kind":"INSTALLATION"}` for an installation grant, or
`"input:scope":{"kind":"CASE","target":{...}}` for a case grant. Each admission row uses the
same scope shape. In `link.add`, use a tagged case selector in `"input:relatedCase"`.
Operation controls preview and execute. A command control posts the complete validated request from
its `COMMAND` binding to the declared endpoint, with empty seeds, editable fields and choices.
Collection rows start from the declaration's minimum rows and defaults. Recommendations live in
`RECOMMENDATION` screen regions.
A `CONTEXT` region associates form context with its supplied actions; show it for the selected task,
rather than presenting it as another set of current facts. Other section and row actions retain their
supplied bindings.

Input `choicesFrom` names a Core lookup. In the HUMAN results table, each
selectable row carries `choice: { value, label }`. The `label` is a core `PresentedMessage`
with named arguments. Keep a submitted value when it is missing from the loaded choices and show
`label.choiceNotListed`. When `retainedChoiceLabel` is set, offer the supplied seed with that label
if the seed is absent from the lookup. During payment correction this permits retaining the entry's
recorded payee after party removal. Input metadata names required declaration-level pairs through
`pairedWith`. Payment correction can change the amount or currency independently.
An operation that requires an entry declares `selection: { promptId, from }`. Use the prompt and
the case-scoped list named by `from`, and offer rows that carry the operation. Intersect the
offered choices with each applicable `choicesWhen` condition. Its optional Core message explains
the restriction. The server checks admission at preview and execution. Removing a recognized
stored role remains possible even if assigning it would now be refused.

A `Link` carries `endpoint` and an object `input`. Follow its supplied input through that endpoint's
typed request boundary. Generic HUMAN arrays use shared structural bounds; response byte bounds still
apply. Bindings share schemas by target, creation and reviewed-family shape; submissions keep typed
per-task inputs, with empty inputs referencing `Empty`.
An operation lookup link with empty input opens the ID-entry form; actual `operation.get` calls require `operationId`.
Choose the representation your consumer needs; neither grants additional permissions.

Check the document's subject and observation basis before using resource-specific fields; the generic
HUMAN grammar does not make an endpoint-specific subject or a snapshot implicit. DATA case timelines
identify each effect by `subject.{partKind,partId,revision}` and `task`. A payment change can produce
both case and payment entries. People history carries `task`, one compound person change description,
`privateAvailable` and references; it does not invent separate profile, role and enablement positions.
Disclosed case timeline entries can carry a typed `overview.activitySubject` used for the activity
headline. When current disclosure withholds or erases a subject, only its visible act is shown.

Keep the observation basis with the data you display. It identifies the server observation and the
business date/time zone. Changing a display locale does not change a recorded date or amount.

Omit the case-list `order` to use the selected [view’s default](case-work.md#find-work). Omit the
view to use the All order. DATA returns the applied `order` in the page and HUMAN reports it as an
Order entry. Keep the same effective order when continuing a case list.

Follow supplied continuation cursors for the same selection and installation. Do not interpret or edit
cursor contents. CLI `--all` traverses supported page commands while preserving their filters; help
shows where that option is available.

Current access governs each read, including receipts and history. Discard cached private data when a
new observation tightens disclosure or changes the account/installation. A previously visible action
or document does not authorize a later write.

### Case reports

The [OpenAPI contract](../contracts/openapi.json) defines the `case.summary` selection and page
fields. DATA returns the observation, whole-selection counts, `groups` and a continuation.
Each group carries its case count once and contains currency totals for claimed, payable and net
paid. Absent measures are null. A group without money carries an empty currency list. The overall
currency breakdown has one group with a null key.

The page limit still counts currency rows, with one slot for a group without money. A group can
continue on the next page. Its count covers the whole group, including when a page contains only
some of its currencies. A continuation binds the requester, installation, selection and business
date. A change to authorized membership, facets, contributions, group keys or responsible-account
captions refuses the continuation. Restart from the first page.

HUMAN report tables place each group's title and case count in `groups` and list its currencies
as member rows. Read the presented `title`, including message titles for reminders and related
cases. The required `countKind` (`cases`, `reminders` or `links`) selects a localized message
with the group's `count`, so every group heading uses counted wording. Regions
that declare a count kind use the same counted wording. A region's `count` describes its whole set
and is the single source for the count heading. The region's own sections omit count entries.
Notes and payments retain their totals across pages. Activity declares a count when its first
page contains the complete timeline.

CSV keeps one row per group and currency and a blank-currency row for groups without money.
The `casesInGroup` column gives the group's case count, repeated on each of its currency rows.
The measure columns that end in `Cases` count cases contributing that measure in the row's currency.

Use `claimgrind case summary --format=csv` for the bounded complete report. Add `--all` to
stream audited server pages with one header.

### Case and reminder work selection

In case list, summary and export selections, `view: "DUE_TODAY"` matches active, open cases
with any pending reminder on the observed business date. `nextReminderTiming` filters the case's
earliest pending reminder. The same case can match `DUE_TODAY` and have `nextReminderTiming: "OVERDUE"`.
Case work returns `nextReminderDate` and `nextReminderTiming`. In a case list or its CSV, `nextReminder.due`
is the reminder date and `nextReminder.timing` is its classification. Summary facets use
`nextReminderTiming`. The reminder selection still uses `due` for individual reminder dates.

In Cases and Reminders, `view: "MINE"` selects active, open work assigned to the requester
while they have both Read case and Manage case work. `assignment: "ASSIGNED_TO_ME"` selects
the recorded assignment within current read scope and intersects with the other filters. Use
the applicable inactive selection to include readable closed assignments. Case selections use
`nextReminderTiming` for the earliest reminder.

### Work view counts

Send `{}` to `work.views` for the shell-wide overview within current access. The native
`claimgrind work views` command shows this overview. Supply `--cases JSON` or `--reminders JSON`
to request scoped counts from the CLI. For tab counts, send `cases`, `reminders`, or both with the
same selection used by the relevant list. The selections omit paging fields.
Each count replaces the supplied view with its own tab view and keeps the other filters except the
search text: a count belongs to its view, never to a search, so it is the same with and without `text`.
Reminder counts retain the target and use the defaults for a standard view. An unreadable
target receives the same refusal as the reminder list. When selections are supplied, the
reply contains counts for the requested areas from a single read observation.

### Reminder query selections

`reminder.list` distinguishes an omitted state from explicit `state: "ANY"`. With no standard view,
omission retains the Pending default; `ANY` adds no state constraint and includes Pending,
Completed and Cancelled rows permitted by the remaining selection. A standard view retains its own
predicates, so an explicit state filter intersects rather than replaces the view.

Omitted `includeInactive` defaults to false without a view and true with a view. Explicit false and
true always remain explicit, including in Core links, URL serialization, page requests and CSV
export selections. The browser renders effective defaults from generated owner metadata rather than
reimplementing those rules. Case reminder links supply explicit `ANY` and `includeInactive: true`.
The query uses `reminderStateSelection`. Each recorded reminder is Pending, Completed or Cancelled.

## Submit a change

Start with the task's help and the current target. Use the offered versions and identities, and author
only the fields that the task declares. Send `{operationId, task, binding, inputs}` with verbatim input
tokens. Omit Update inputs to keep values; use `null` only where `clearable` permits it. Existing-person
changes select an account ID and require `binding.expectedRevision`. Acquire the positive account
`revision` from the DATA `people.grants` reply (or use the supplied HUMAN action binding). Creation
of a case or person uses an explicit zero revision and no new-target selector. ClaimGrind assigns
the permanent case reference at acceptance. Record external identifiers in business fields such as
policy number or insurer claim reference. Creating a reminder or note selects its parent case, without a
child identity or child revision. Binding schemas distinguish case, reviewed erasure, payment
selection, work, reminder, note and person shapes. A nonledger command control supplies its typed
request directly.
CLI automation supplies reviewed version flags where the task declares them; interactive commands can
acquire and freeze those preconditions for review.

Case erasure requires `binding.erasureReviewToken` from the authorized DATA `case.get` reply or
HUMAN erase control. CLI automation supplies `--expected-revision`, `--confirm CASE-REFERENCE`,
and one token source, `--erasure-review-token` or `--erasure-review-token-file PATH`.
Freeze the selection, case revision and token through preview and confirmation. Each read issues a
fresh token bound to the requester, installation and case. Treat tokens as opaque and keep them out
of URLs and logs. `REFRESH_PRECONDITION` calls for a fresh read and explicit review.
The original requester can retry an accepted erasure with the same operation ID, revision and token
even after erasure or encryption generation rotation. Current authority and the settlement window
still apply.
Use `claimgrind schema operation.preview request` or `claimgrind schema operation.execute request`
to inspect the submission schema.

Revision conflicts report the actual revision and authorized changes for the reviewed record. Case
actions including payment corrections use the case revision. Work, reminders and parties use
their own revisions. A readable empty range is an empty page. A withheld range indicates that
history access is unavailable. Follow the supplied cursor to continue the frozen range under
current access and erasure rules.

The DATA opening preview identifies an `OPENING` target and supplies typed `opening` changes.
The accepted opening supplies the Case ID and permanent reference. Preserve the same inputs and
operation ID from review to submission. Use the accepted Case ID to navigate to the current record.
Replay and operation lookup apply current disclosure rights before releasing historical detail.
Treat a null Activity `subject` as recorded operation evidence with withheld details.
A DATA receipt with subject kind `RECORDED_CASE` identifies the source case and settles the
operation without supplying its action or link handle.

Generated references use `CC-XXXX-XXXX-XXXX-XXXX-DD`, with sixteen Crockford Base32 payload symbols
and two decimal check digits. Exact selectors require the hyphens and validate the check digits.
ASCII letter case is ignored for exact reference identity. Partial search accepts fragments.

Typed offline checks apply the same ranges and applicability rules to supplied preconditions.
Draft syntax may omit metadata for later explicit acquisition; complete erasure input requires the
reviewed case revision and the opaque erasure-review token. Offline syntax does not establish current state, authorization or acceptance.

```sh
claimgrind help case record-payment
claimgrind help work update
claimgrind help reminder complete-and-plan-next
claimgrind help people grant
```

Review before committing. A preview checks the proposed change without appending it. A review is an
observation, not a reservation: execution checks access, versions, dates and eligibility again against
the state used for the write. For interactive exact confirmation, a mistyped value prevents sending
and prompts for the displayed value. Scripted CLI calls use the task's declared confirmation option
and report input errors separately from server refusals.

Use one operation ID for one intended change. When a request might have been sent, preserve its exact
bytes and identity. In the live history, resending those same bytes can confirm or replay the accepted
operation. Changing its intent while keeping the identity is an idempotency conflict. A new intent
requires a new identity. The host refuses submissions with a mismatched contract. Use a matching
client to look up pending operations under the original installation and requester. Retain the
operation ID and exact request. Browser recovery stores settlement identity and requires a fresh
review for a new attempt. The CLI supplies an omitted identity where supported. Follow the
[operation lookup procedure](#operation-lookup) before retrying after a restore.

Optional updates distinguish omission from an explicit clear. Use the task's declared controls and
help rather than treating blank text, null and absence as interchangeable. Collection issues identify
the input token and submitted row ordinal; correlate that ordinal with the immutable submitted rows.

Disclosed case receipts include nullable `disposition` from that accepted operation. Human Activity
pages show one row per opening or payment operation. Full history shows the parties recorded at
opening in that row’s details. DATA, CSV and conflict evidence retain effect-level history.
DATA timeline changes use `DISPOSITION` for the same typed void/reinstate reason. Later case updates do not replace
the reason recorded by each accepted operation. Current permissions and owner erasure control
disclosure of these values in both representations.

Successful payloads vary by endpoint. Rejections use the shared representation-specific rejection
shape, and failures use the common fault shape with a Core message ID. Input issues target declared
input tokens. Use structured codes and actions for automation; do not parse translated prose.

### Case and payment contracts

Case receipts expose `payments`, an ordered list of entry differences, and `balances`, exact
per-currency net differences from the accepted case revision. Activity attaches each transfer to
its payment effect and each operation's changed balances to the case effect. A missing endpoint
means the currency had no current entries at that revision. A recorded net of zero is present.
Current disclosure permissions and erasure govern both the entry differences and balances.

Payment operations use a `PAYMENT` binding. `case.recordPayment` supplies the case target, while
`case.removePayment` and `case.correctPayment` also supply the selected `paymentId`. The service
checks the current entry and case under the write lock. These operations advance the case version,
so decisions and closures reviewed before an intervening payment conflict. The reviewed balance
is advisory, and the receipt gives the exact accepted balance change. Reuse the original operation
ID for retries of the same request.

For `case.correctPayment`, send the facts
to change. Amount and currency can be edited independently. Omit an input to keep its value.
Send null to clear the reference or payee. You can keep a payee removed from the case's party list.
A changed payee must be a current party on the same case.
An effective no-op is refused. The accepted operation removes the former entry and records the
replacement in order. Review shows both entries, their IDs, and per-currency balance changes.
The DATA review carries the authorized payee labels and retained removed-party status when available.
DATA payment page items carry independent correction and removal actions.
Payment and correction reviews explain when the entry uses a different currency from the decision.
The payment section explains that non-decision-currency balances are excluded from coverage.

Human-only case actions return `HUMAN_ACCOUNT_REQUIRED` for service accounts with access to the case.
Grant and admission reviews and receipts show capabilities unavailable to the receiving account.
`HUMAN_PRINCIPAL_REQUIRED` includes the role and scope that require a human account.

Use `receivedDate` for the date the office received the claim. Registration facts other than the
reference are optional. Claimed money is an optional pair. Party rows and edits use the supplied
collection and binding declarations. Payment entries carry direction, their own money,
evidence reference and payee ID. Exact case-reference queries match the issued reference
case-insensitively under current read access.

The case handling status is open or closed. Close takes a required outcome and an optional note.
Reopen takes a reason. Observation-time case summaries support business date filters, grouping and
signed net-paid totals with contributing-case counts. Reminder kinds and deadline completion outcomes
are available through list and export contracts. Use the published shape for stage values and
operator or actor attribution rather than inferring it from a display name.

### Case attachment transfers

Use `case.attachments` to obtain current metadata and typed transfer controls with their Core labels,
request inputs and a `delivery` expectation. Both representations supply the canonical name, byte
count and lowercase SHA-256. Both list every current attachment the requester can read, up to
the retained file limit of 100. The HUMAN attachment region uses an ungrouped table. The HUMAN list,
attachment receipts and timeline expose an `attachmentObservation` with the case ID and sequence. Use it to discard older list, receipt and
history views after a newer attachment change. A file always belongs to the selected case.

Review `attachment.add` with the normal preview endpoint. Its input includes the operation ID,
tagged case selector, filename candidate, unsigned decimal byte count and SHA-256. Leading zeroes
in the byte count and uppercase hexadecimal digits in the input digest are admitted. The reply
represents the count as a number and the digest in lowercase. Present the returned
portable name and reattachment consequence before confirmation. A review names both the
supplied and stored filename when it changes. A blocked suffix produces an
`ATTACHMENT_TYPE_REFUSED` violation on the attachment name at review and execution. Freeze the
selected file across review and delivery. The protected multipart endpoint `attachment.upload`
accepts the operation envelope as `manifest.json` in the `manifest` part, then the exact bytes as
`payload.bin` in the `file` part. The standard JSON execution path refuses attachment addition. Use standard review
and execution for `attachment.withdraw`. If delivery is uncertain, use `operation.get` with the
original operation ID.

Core declares the binary `attachment.download` and `attachment.preview` actions. Their protected
POST endpoints take a tagged case selector and attachment ID. Bind the request to the exact case
ID and attachment ID from the current authorized list for the confirmed installation. On binary
success verify `ClaimGrind-Installation`, `ClaimGrind-Case`, `ClaimGrind-Attachment`, media type,
identity encoding, full byte count and `Content-Digest`. Compare the SHA-256 of the received bytes
with the independent `delivery.sha256` before releasing them. `ClaimGrind-Requester` holds the account ID
of the person or service that the server authorized. Compare it before you release a file if the session can
change while the transfer runs. Downloads use
`application/octet-stream` and `Content-Disposition: attachment; filename*=UTF-8''<encoded>`.
Compare that filename with `delivery.name`. Keep delivery digests out of URLs, logs and recovery journals.
Eligible previews use `image/png`, `image/jpeg` or `application/pdf` according to the verified bytes.
The DATA field `previewCandidate` and the HUMAN **Try preview** control reflect the media profile of the
verified bytes and canonical filename. Report preview readiness after decoding or rendering.
Keep Download available if preview fails. JSON transfer refusals pair the authorized DATA diagnostic
with HUMAN advice in `outcome.rejection`. Use `diagnostic.code` to distinguish resource access
refusals from `ATTACHMENT_PREVIEW_UNAVAILABLE`.
Use the returned attachment ID to distinguish same-name files. HUMAN row details provide the full
ID.
If an accessible file lacks a supported preview, the endpoint returns the typed
`ATTACHMENT_PREVIEW_UNAVAILABLE` refusal in JSON. The file remains available for download. Use the
generated OpenAPI contract for the complete request and response grammar.

A known oversize local file produces CLI usage exit 64 before review or upload. The
[usage schema](../src/ClaimGrind.CommandLine/UsageError.fs) represents this with
`ATTACHMENT_FILE_TOO_LARGE`, an integer `maximumBytes` and a decimal-string `actualBytes`.
Server upload admission independently enforces the byte and framing limits. Declare the byte count
in canonical decimal text using ASCII digits with no leading zero except for `0`. Preview refuses
noncanonical counts. Upload returns 400 for malformed declarations and 413 for a canonical count
over 25 MiB, including counts outside the host integer range. A complete equal-length body with a wrong digest returns a typed operation refusal.

## Post a command

Post to the endpoint named in the `COMMAND` binding. The binding supplies any selected identity.
`context` reads requester state. Submit or refresh an access request through
`people.requests.submit` with `{}` whenever Core offers that action. Former identities receive
`FORMER_IDENTITY` without an actor link. A current binding awaiting fresh proof returns
`SIGN_IN_REQUIRED`. Automation newly admitted or rebound may receive this state even with a
newly issued bearer. Read `context` in DATA representation with that credential. If the reply
includes `signInRetryAt`, wait until that UTC instant before requesting a fresh client-credentials
token. With no retry time, request the fresh token immediately. Retry the original request once
after obtaining the token. If the requester still needs fresh proof, report the refusal and check
the issuer clock and token issuance. A CLI preparation failure with requester state
`SIGN_IN_REQUIRED` is `NOT_SENT`, so it is safe to repeat that command after the same check. A
person's sign-in is honoured for 8 hours, counted from the token's `auth_time`. Refreshing alone does
not move that time, so an older token receives `SIGN_IN_REQUIRED`; start a new sign-in instead.

For dismissal, send the kind-aware principal from the request:

```json
{
  "input:principal.kind": "HUMAN",
  "input:principal.issuer": "https://issuer.example/",
  "input:principal.subject": "waiting-account"
}
```

Command requests admit their declared semantic input keys. Render the returned HUMAN document
for command feedback.

### Browser-session termination transport

`session.terminateOwn` takes `{"input:operationId":"UUIDv7"}`.
`people.terminateSessions` takes that same UUIDv7 request identity and `"input:actorId":"UUID"`.
The selected-person command requires current ManageAccess. Own-session termination for a bound
account requires current credential proof, including for roleless accounts. A verified principal
without a current account binding can end only its own sessions. Every mode requires
`ClaimGrind-Installation` with the intended register UUID from the typed requester termination
scope. Missing or invalid values return `INPUT_INVALID`. A different installation returns
`INSTALLATION_MISMATCH`. Both refusals occur before the command changes tickets or its cutoff.

A confirmed reply contains the measured number of deleted tickets and whether the caller selected
their own tickets. To recover an uncertain result, use the original request ID and selection with
`"input:settleOnly":true` under current authority before the request window closes. Settlement
returns the saved count or `OUTCOME_UNKNOWN` when no saved result is available. Settlement leaves
current tickets intact. A conflicting intent or expired ID refuses. The
[operation lifetime](../src/ClaimGrind.Domain/OperationLifetime.fs) owns the time window.
Requester context exposes a read-only, installation-bound `retirementCutoff` in its
termination scope. IDs issued strictly before that committed cutoff are permanently out of scope
for settlement. The current recovery window uses the separately observed server clock.

Either termination command accepts `"input:confirmRetirement":true` with an admissible new
request ID. This mode takes precedence over settlement and runs under the same current authority.
It advances the cutoff and prunes expired results without issuing a cut, saving a termination result
or deleting tickets. A committed confirmation returns `RETIREMENT_CONFIRMED`. Read the current
scope again before treating a saved ID as retired.
Session termination has no ledger entry or `operation.get` result.


## Recover an uncertain change

Before sending a mutation, retain enough identity to confirm it after interruption. The built-in
clients maintain a local recovery journal without storing the request body or entered personal facts.
Recovery records belong to a specific service, installation and account. The
[CLI journal](../src/ClaimGrind.Cli/Recovery/RecoveryJournal.fs) stores the task token and the
operation and attempt IDs. The [browser journal](../web/src/protocol/recoveryJournal.ts) also
records the task subject. Each journal admits its own record format and leaves incompatible
records intact.

The clients retire a fresh recovery entry after a definite refusal or a host failure before
execution. A later refusal, including a rate limit before execution, cannot settle an earlier
dispatch of the same identity. The CLI keeps caller-supplied identities recoverable in that case.
The [generated client consequences](../contracts/client.ts) describe which replies and failures
retire the record or allow an exact resend.

`claimgrind recovery list` reads the local user's private journal offline, including attempts under
other local profiles, and marks the listing `NOT_CHECKED`. Checking an attempt still requires the
matching service, installation and authenticated account.

Use a local filesystem that honours file and directory flushes for the CLI journal. The CLI flushes
the record before publishing it and syncs the containing directory before dispatch. On macOS, the
pinned runtime requests a full device flush for the file where supported and falls back to
`fsync` otherwise. Browser publication requests strict IndexedDB transaction durability before
dispatch. These guarantees rely on the platform, browser, filesystem and storage honouring the
requests. Abrupt-process checks do not establish behaviour after hardware power loss.

The Web client preserves saved operation identities across reloads in its browser recovery database.
It reports recognized incompatible recovery stores and leaves them intact. Record the operation IDs of
unconfirmed changes before replacing a build, then confirm outcomes against the installation
that received each change.

### Operation lookup

If delivery is uncertain in the live installation:

1. Keep the original operation ID and frozen request bytes.
2. Query `operation.get` or use the client's Unconfirmed changes view.
3. Follow the returned status and expiry information.
4. Resend only the exact original request when the status permits it.
5. Start a changed intent only after resolving the original outcome.

A recorded operation remains recorded when erasure or current access withholds receipt detail.
On execution or replay, `RECEIPT_UNAVAILABLE` confirms recording and withholds the receipt.
The clients retire the recovery entry, and the CLI returns a delivered reply with exit 3.
Look up the original operation ID if you need the receipt. A recorded ID outside the requester's
lookup visibility returns `RESOURCE_UNAVAILABLE`. Keep the original operation and pause resend
while access is unresolved. A final `NOT_ACCEPTED` settles absence for the original ID.
Treat `PENDING` and transport failures as unresolved, and keep the original ID after a lost reply.

The writer answers a change only after the recovery witness anchors it. When the change is recorded
but the witness cannot anchor it yet, execution returns HTTP 202 with `COMMITTED_UNANCHORED` and
`Retry-After`. The result is not final: send the exact original request again after that delay, and
the reply confirms the one recorded change. The CLI and Web client send it once more themselves; if
it is still unconfirmed, the CLI exits 4 and both keep the operation for recovery.

After a restore, the same guarantees apply to earlier outcomes covered by the verified ledger prefix
and expiry cutoff or by verified WAL replay. The operator must establish coverage of the particular
earlier observation. A lookup describes the restored history. Its `NOT_ACCEPTED` response alone
cannot settle whether the operation was accepted before the restore.

If the operator cannot establish that coverage, keep the original operation ID, any frozen request,
and any earlier receipt or response. Mark the earlier outcome unresolved and pause automatic retry,
replay and replacement. Ask the operator to reconcile the retained evidence with the restored
business history. Resume only after the earlier outcome has been resolved or an authorized person
has decided how to proceed after reviewing the unresolved effect. The installation ID and the
operation's elapsed lifetime do not establish coverage. See [Backups and restore](operating.md#backups-and-restore).

### Browser recovery coordination

In Web, a visible tab renews a 2.5-second automatic-recovery lease for its account and
installation. Hiding, suspending, or closing the tab lets another visible tab take over.
The tab that sends a change holds a browser lock for it from before it is saved until it has the
answer or gives up, so other tabs neither list nor look up that change meanwhile. The browser frees
the lock when the tab closes or crashes, and another tab then takes over. Each request of a send ends
by itself at its deadline: 20 seconds for a change and 200 seconds for an upload. In a browser without such
locks, another tab may look the change up early, which changes nothing.
A browser that suspends the sending tab may keep its lock although none of its deadlines run. Another
tab therefore stops waiting once it has seen the lock for longer than a send can take: 101 seconds
for a change and 461 seconds for an upload. That covers two requests with their deadlines, the second
between them, and a minute for the late timers of a hidden page. The tab then lists the change and
looks it up. When the suspended tab wakes, it reports its own result as usual.
Each identity keeps its backoff. A lookup renews a three-second permit while its tab can
run. If the permit expires, another tab can make the same read under its own authorization,
even if the original network request has yet to finish. Recovery discards replies from
expired permits. The browser passes identity-only handoff between tabs and never resends a
change automatically. If browser storage blocks coordination, the workspace shows the
problem and pauses automatic lookups for that account and installation. It checks whether
coordination storage is writable before resuming. An explicit check can issue a fresh
authorized read of the selected operation if its permit cannot be maintained. The attempt
stays in the journal until an authorized terminal result is available. Keep evidence of an
unresolved pre-restore outcome separately, since a terminal result from the restored history
can retire the journal entry.

A damaged record cannot block publication of an unrelated attempt. A conflicting attempt key
or an unavailable journal prevents that attempt from being sent. Use the authorized Operation ID
lookup when a saved attempt is unreadable. CLI JSON recovery listings include a `damaged` count
alongside healthy records. The CLI text listing reports when some entries could not be read.
Keep any unreadable attempt as evidence and resolve its outcome before attempting the change again.
If the state directory itself is unusable, preserve it and select a fresh private
`XDG_STATE_HOME` before sending new mutations. The CLI journal requires a filesystem
that supports hard links. The CLI uses the system `/bin/sh` and `/bin/mkdir` to create
missing journal directories. It resolves dot segments in the absolute state path
before using it for journal reads, writes or directory sync. Each publication
requires read and search access to the directories from the filesystem root
through the journal so the CLI can sync the attempt and its directory entries.
A missing journal lists as empty. An invalid or inaccessible journal reports
`RECOVERY_UNAVAILABLE`.

See `claimgrind help recovery`, `claimgrind help delivery` and [Operating](operating.md) for local journal,
checkpoint and restored-installation procedures. Restore admission changes session validity; clients
must establish their current account and installation again.

## Export

Text tables include every primary and secondary column. When normal spacing does not fit, the
CLI tries a compact grid with one-cell vertical dividers. Both grids wrap labels, text, captions
and joined chip lists at Unicode line-break opportunities after whitespace and after hyphens
(Unicode classes HY and HH). Captions and free text also break after other break-after
characters (class BA, such as U+2013 EN DASH and U+007C VERTICAL LINE). Han and Hiragana can wrap
between graphemes, and UAX #14 non-starters stay with the preceding grapheme. A maximal run of
Katakana-script characters, U+30FB and U+30FC is one unit, like a word. Party and actor names
break only at whitespace and after HY and HH, because a name split at a dash or bar would misread.
When these opportunities leave a free-text or name token longer than 24 cells, the token can
wrap at grapheme boundaries; captions never break inside a word or katakana run. Identifiers,
references, dates, instants, counts, amounts and supplied messages stay whole. Money stays on one
line and is right-aligned. Among the column widths that fit, the CLI chooses those that render
the page, header included, in the fewest lines. Ties prefer fewer breaks between Han or kana
graphemes, then fewer wrapped lines inside cells, then the column farthest from its natural width.
When neither grid fits the widest indivisible unit in each column, the CLI prints complete
labelled records, with indented values and blank lines between records. Joined values follow
the [data table rules](web-ui.md#data-tables). In an `--all` traversal a table heading is printed
again when its layout changes, including when a table resumes after records. A table region
without rows prints its empty message and no column header; a section without entries prints its
title and empty message. Entry blocks place the colon directly after each label and align values by
terminal cells. A multi-line value continues under its value column in entry blocks and under the
record value indent in records; blank lines inside a value stay empty.

Piped text output keeps each table record on one line, independent of terminal width. With
`--details`, supporting row details appear in an extra column. Terminal output with `--details`
and supporting row details uses labelled record blocks.

On a terminal, each table line containing right-to-left text starts left to right and isolates
the contents of each cell. The framing takes zero terminal cells and keeps columns in their
logical order. Record layouts and redirected output use plain text without this framing.

In HUMAN list documents, `PARTY_NAMES` carries a display string for grouped party names.
Use DATA JSON when you need typed facts and proof fields. CSV is available on the commands
advertised by help. Web and CLI get CSV from the same server export capability. The server owns its
columns, canonical scalar formatting and RFC 4180 serialization.

CSV cells beginning with formula-trigger characters are prefixed, including after leading spaces.
Preserve that prefix when passing exports to spreadsheet software. CSV is not a new authorization or
retention boundary: exported copies remain the recipient's responsibility after source erasure.

### Financial CSV rows

Cases DATA keeps one item and one cursor position per case. Its `contributions` array contains at
most one object for each currency, sorted by code. Cases CSV expands each selected case to one
row per currency. A case with no contributions has one row with blank currency and amounts.
Stable `caseId` identifies the case independently of the display reference. Repeated metadata
belongs to the case. The `claimed`, `payable` and `netPaid` columns apply only to that row's
currency. An empty amount contributes nothing. Zero contributes to both the sum and its count.

To reconcile the same selection, authority and business observation against `case.summary`,
derive month keys from `registeredOn`, `receivedOn` or `closedOn`. Group by `outcome`,
`responsible.actorId`, or the published days-open bands using `daysOpen`. Blank keys form the
report's missing groups. Count distinct case IDs per group and distinct IDs with each measure
present per currency. Sum exact decimal amounts within their currency. `latestTransferDate`
is the latest date among current payments and returns.

For example, suppose case A contributes claimed EUR 0, payable EUR 0 and net USD 0. Case B
has no money. Cases CSV emits these three rows (excerpt).

```csv
caseId,currency,claimed,payable,netPaid
00000000-0000-4000-8000-000000000001,EUR,0,0,
00000000-0000-4000-8000-000000000001,USD,,,0
00000000-0000-4000-8000-000000000002,,,,
```

Activity CSV adds `beforeCurrency` and `afterCurrency` to monetary difference rows. A claim
or payable can change currencies. Absent endpoints have blank currency and amount. An admitted
negative net is written as a canonical signed number. Spreadsheet formula protection still applies
to free-text values such as references.

Amounts and exact totals admit at most three fractional digits. A selected currency may allow fewer.
Attachment SHA-256 digests use lowercase hexadecimal text.

## CSV downloads

`POST /api/export` is a separate media contract. Its closed `query` selects `case.list`,
`case.summary`, `case.timeline`, `reminder.list` or `people.history`; `selection` uses that query's existing filters
without `cursor` or `limit`. Bounded mode starts a fresh traversal. Supply the normal contract,
authentication/origin/antiforgery and installation headers. Omit `ClaimGrind-Representation` on export requests.

A success is complete UTF-8 `text/csv` with identity content encoding, exact `Content-Length`, a fixed
safe attachment filename, the confirmed `ClaimGrind-Installation` and the requester's account ID in
`ClaimGrind-Requester`. JSON failures retain typed
Core refusal/fault meaning or bounded-export resource advice. A Core refusal contains
`outcome.rejection.diagnostic` and `outcome.rejection.advice`. Check `diagnostic.code` for decisions.
OpenAPI describes both media bodies and identifies headers required for CSV success only, including the installation binding.
Each successful response is buffered before delivery and bounded by the CSV complete-object limit of 4,194,304 bytes.
A successful empty list has a CSV header and zero data rows. An ungrouped case report retains
its explicit overall zero-count row when the selection is empty. A refusal has a JSON body
and no CSV download or completion headers.
The Server cancels processing after 15 seconds, independently of the browser's response deadline;
request abort and host shutdown also cancel it. Read admission remains held through actual cleanup
and delivery. A later-page refusal, storage failure, impossible continuation or size overflow does
not produce a successful partial file. Narrow the selection or use existing CLI traversal when the
bounded download is insufficient.

All pages in a bounded download are prepared in one read-only snapshot. Before release,
ClaimGrind takes a fresh authorized snapshot and checks the protected subjects and values
against the buffered output. A changed or erased disclosure fails the download. The fresh
observation is the disclosure cut. Revocation after that cut applies to subsequent requests.
ClaimGrind commits the disclosure audit event and obtains independent recovery acknowledgement before sending successful bytes.
CSV scalar formatting is canonical and fallback account captions use the source English catalog.
For an explicit page traversal, send `ClaimGrind-Export-Page-Size` on every request and pass
`ClaimGrind-Export-Next` back unchanged as `ClaimGrind-Export-After`. Use the same installation,
account, selection and page size. Export cursors are separate from JSON read cursors.
Each CSV success has `ClaimGrind-Export-Complete: true` or `false`. A bounded export or final
page has `true` and no next cursor. A nonfinal page has `false` and exactly one next cursor.
The CSV header appears only on the first page. Admit the declared number of bytes and the
expected media, filename, identity encoding and installation on every page before using it.

Each page has its own authorized release cut and audit event. Cases validate selected IDs,
sort keys and whether case contents remain present. A case continuation can reuse its selection
witness while the build, business date, ledger prefix and recovery publication generation match.
Release can also reuse the witness recomputed by the same continuation when it independently
observes the same generation and authorized selection. Each release reauthorizes the requester,
reads the current page and compares its manifest before recording the disclosure. Reminders validate
selected reminder IDs and due order. Case reports validate membership, facets, contributions, groups
and responsible account captions. The CSV group key for a responsible person is its stable account ID. An
insertion before the cursor, a change in order, a report change or a change to the authorized
selection can refuse even the final page with `TRAVERSAL_CHANGED`. Start a fresh traversal
after this refusal. Loss of access can also refuse the request.
History continues below the accepted effect position, with current authorization and
disclosure at each release. Newer history belongs to a fresh traversal.

A completed traversal requires an admitted final page. The completion claim is limited
to the page release cuts. Facts that change after the final cut belong to a later observation.
CLI `--all --format csv` keeps bytes already written to stdout and exits nonzero with an
incomplete-export notice on stderr if a later page fails. Use a fresh traversal to replace
those bytes. `--traversal` is for text and JSON; combining it with CSV is a usage error. Web requests a bounded download and validates the
complete body and owner scope before creating a Blob.

## CLI use

```sh
claimgrind help
claimgrind help case open --format json
claimgrind schema invocation
claimgrind schema response
```

Human verbs, `call`, `batch`, `shell` and recovery commands are documented by their own help topics.
`configure --show` displays the effective settings and their sources in text. Use `--format json`
when reading the settings from a script.
Text reads show the data, any core recommendation and a command for the next page when available.
Use `--actions` to print the available commands with a case reference or row number in a shell comment.
Supply the requested values for placeholders. Use `--dry-run` to check authored values without
sending a request. The service checks the installation business date and current state. An incomplete
amount and currency pair is a field refusal with exit code 2. Online erasure preview and interactive
review acquire the token from the current case. Automation accepts `--erasure-review-token-file PATH`
or `--erasure-review-token`.

Successful output goes to stdout. Usage errors, text-mode failures and refusals, and human guidance
go to stderr. JSON reply frames, including failures, go to stdout. CSV uses stdout for data and
stderr for failures. Each machine reply ends with LF. Inspect the invocation and response schemas
before writing a structured adapter. Batch input
has a 131,072-byte allocation per frame excluding LF. A preceding CR counts, and EOF may end the
last frame. Call counts all stdin bytes against the same allocation. Invocation and response
schemas publish `x-claimgrind-cli-framing`, including the wrapper depth and reply-byte headroom.
The enclosed service payload follows the HTTP profile, including its outbound re-encoding limit.
Scalar usage errors name the rejected option or operand, its supplied value and the rule on one
line. The next line gives the relevant help command. Malformed collection diagnostics identify
the structural problem without repeating private record contents.

A command that needs an [approval](operating.md#approvals) is reviewed first. If the service would
record it, the CLI writes the command and the exact IDs it will send to stderr and opens the browser for
the approval. Compare those IDs with ones you know from elsewhere, because names come from the service.
An approval that fails emits a `NOT_SENT` frame with step `APPROVAL`. `batch` never asks: such a line
is refused with `APPROVAL_REQUIRED`, and stderr says to send it on its own with `claimgrind call`.

`disclosure trail` asks in the same way, once for each invocation, and writes the filters that the
approval covers to stderr. With `--all` the further pages need no other sign-in. If the approval's 30
minutes end part-way, the CLI writes the cursor it reached and stops.

An attempted command that cannot obtain a required scope emits `NOT_SENT` with the attempted
endpoint, any known operation ID and `result.preparationFailure`. Its step and cause distinguish an
observed requester state and action, Core refusal, Core fault, host failure with its phase, and
local admission or transport failure. A direct context read can successfully report a requester
who cannot send the attempted action. The selected requester is checked again at execution.
Routine named verbs can run without a terminal, including `note add`. An attachment add or withdrawal
requires `--confirm yes` when you have no terminal. Case erasure uses `--confirm CASE-REFERENCE`
and profile erasure uses `--confirm TARGET`. The CLI exits 64 before any request when required
consent is unavailable.
Declining a text review exits 130. For named JSON verbs, confirmation guidance goes to stderr. Declining or abandoning consent emits
one correlated `NOT_SENT` frame with step `CONFIRMATION` and exits 130. This includes handled SIGINT and SIGTERM while the confirmation prompt is active.
In the shell, Ctrl-C returns to the command prompt after publishing the frame. SIGTERM publishes the
frame before exiting when stdout is available.

When `call` or `batch` supplies the UUIDv7 for an `operation.execute` input that omitted
`operationId`, it flushes `operation-id <uuid>` followed by LF to stderr before the first
dispatch. The UUID is lowercase and hyphenated. Retain it and use `operation get` if stdout does
not deliver the correlated frame. The line records dispatch intent. Use the operation outcome
to establish whether the write was recorded.

Use individual frames for per-request outcomes. At clean EOF the batch exit precedence is 4 for
pending or unresolved results, 78 for a local configuration failure, 64 for a local precondition
failure such as a malformed frame, 3 for a definite failure, 2 for a refusal, and 0 for success. A local configuration failure has delivery state `NOT_SENT`. Invalid service replies
and contract mismatches use exit 3 when delivery is definite. A dispatched write without a
conclusive result uses exit 4. An empty batch completes with 0. A pending operation lookup does
not stop later frames.
An uncertain write, cancellation, unexpected internal failure, output failure, or an oversized
line without a bounded delimiter stops processing. Earlier complete frames remain readable. A
closed or incomplete stdout causes failure. If the reply confirmed recording, the CLI exits 3 and
reports the recorded operation ID on stderr. SIGINT or SIGTERM while such a reply is written does the
same; in the shell, Ctrl-C then returns to the command prompt. A write with no conclusive reply
preserves exit 4 and recovery guidance. Cancellation before dispatch or during a read exits 130,
because that request can have changed nothing. An unexpected internal failure exits 70.
Authentication failure before dispatch exits 3 with its cause in a `NOT_SENT` frame. Supply an
unused file path for attachment downloads. An occupied or invalid path, including `--output -`,
is refused before authentication with exit 64.

Third-party clients should validate their own inputs and admit complete replies against the current
contracts. Preserve integer spelling/precision and the declared UTF-8 byte profile; the OpenAPI
`x-claimgrind-maxUtf8Bytes` annotations and generated transport constants are authoritative. The browser
trusts the same server that supplies its JavaScript and keeps transport identity, echo and byte checks.

For implementation and verification commands, see [Contributing](contributing.md#verification).
For the business workflow and terminology, see [Case work](case-work.md) and the [Glossary](glossary.md).

### Option syntax

CLI existing-case reads and actions accept the issued reference as an operand, or select the Case ID
with `--case-id UUID`. For grant and revoke commands, choose one of `--installation`,
`--case-id UUID`, or `--case-reference CASE-REFERENCE`. Initial grants use separate explicit
JSON rows with `--grant`. Use lowercase choice tokens and unprefixed field names in CLI rows.
For example, `--party '{"role":"claimant","name":"Alex Example"}'` adds a party. Select a grant’s
scope with `"scope":"installation"`, a `"case"` reference, or a `"caseId"` UUID.

Case opening has a combined record limit. The submitted private inputs and the private facts that
the opening records must fit together within the [32,768-byte canonical compartment bound](../src/ClaimGrind.RecordFormat/Compartment.fs).
Preview and execute report `OPENING_CONTENT_TOO_LARGE` on `parties` when they exceed that bound.
Shorten the party names or details, or record additional parties after opening the case.

In a terminal, `case erase REF` reads the case, shows the consequences and asks you to type the
authoritative reference before sending the prepared operation. `case erase REF --preview` stops
after review. Both forms acquire the current token and honor any supplied `--expected-revision`.

Copied ledger action hints use `--preview`; operational hints use `--dry-run`. Hints retain the
supplied binding and do not allocate an operation ID or refresh a reviewed version. Private text is
represented by acquisition placeholders. The CLI renders the supplied semantic receipt. Use
`--details` to include supporting receipt details and any linked current case view.

Put `--format`, `--language`, `--display-locale`, `--details`, `--actions` and `--dry-run`
before or after the verb where supported. Named option values can use `--flag=value`. Use this spelling when a value begins with `--`;
shell quoting alone does not change option classification. A separate named value such as
`--text -h` remains text; `-h` and `--help` request command help only when not consumed as a
value and before the `--` marker. For example,
`claimgrind people list --text='--urgent'` preserves the exact text filter. Repeated choices and
collection rows use repeated assigned options, such as `--lifecycle=active --lifecycle=voided`.
Run `claimgrind help choices` to list the supported country and currency codes.

`--` ends option parsing. Put options before the marker. Tokens after it are operands, and each
operand still has to satisfy its normal validation. The CLI inserts profile defaults before the
marker. These dry runs build a read request and a close preview without contacting the service.

```sh
claimgrind --format=json case get --dry-run -- CC-7K3M-Q8T2-PW6D-X9HR-49
claimgrind case close --expected-revision=7 --outcome settled --preview --dry-run -- CC-7K3M-Q8T2-PW6D-X9HR-49
```

Text acquired from files, stdin or an editor is passed as an assigned value and cannot become an
option. Contextual read-form hints include required acquisition placeholders such as
`<operation-id>`. Replace the placeholder with the intended value.

### CLI configuration

Run `claimgrind configure --show` for a text table of effective settings and their sources. Select
`--format json` for structured output. Plain `configure` requires at least one setting, and
`configure --language en` can set a preference on its own. Run `claimgrind help configure` for
arguments and `claimgrind help configuration` for the profile location and environment bindings.

Supply an HTTPS service origin, with an optional trailing slash. ClaimGrind uses and stores the
canonical origin. Copy the OIDC issuer identifier exactly as published by discovery, including
case and any trailing slash. ClaimGrind uses a parsed HTTPS URL for transport and compares the
configured identifier verbatim with discovery. For [approvals](operating.md#approvals), name the
provider's client for them with `--approval-client-id`. Without it, the CLI asks for no approval and does
not send a command that needs one. Keep client secrets outside the profile in a private file and set
`CLAIMGRIND_OIDC_CLIENT_SECRET_FILE` to its absolute path for automation.

Remove a bad environment override to use the profile setting again. If ClaimGrind refuses the
profile file, create and select a fresh private directory before configuring the new profile.
The original profile remains available for inspection or restoration.

```sh
claimgrind_profile_home="$(umask 077 && mktemp -d)" &&
  export XDG_CONFIG_HOME="$claimgrind_profile_home"
```

A custom CLI trust root applies only to a local HTTPS origin. A trust-scope
failure gives a command that copies the saved profile to a fresh directory, removes
the root for the refused endpoint, and clears that endpoint's environment override.
For example, the repair for a public service origin is:

```sh
claimgrind_copy_home="$(umask 077 && mktemp -d)" &&
  claimgrind configure --copy-with-system-trust "$claimgrind_copy_home" --trust-endpoint service &&
  export XDG_CONFIG_HOME="$claimgrind_copy_home" &&
  unset CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE
```

Use `--trust-endpoint oidc` for the issuer. Omitting `--trust-endpoint` removes both
roots from the copy. The copy requires an absolute destination directory, keeps the
original profile, and refuses to overwrite an existing destination profile. If
several copies compete for one destination, only the one that publishes the profile
succeeds. The destination filesystem must support hard links. Other environment
overrides retain their precedence.

### CLI language and display locale

Human CLI output selects wording independently from dates, times, numbers and money.
Every command accepts `--language` and `--display-locale` before or after its command words.
After `--` they are ordinary arguments. Use `--display-locale`, `CLAIMGRIND_DISPLAY_LOCALE`,
or `claimgrind configure --display-locale de-DE`. The finite shared display-locale catalog is printed
in command help. Selection uses flag, environment, profile `displayLocale`, then the selected
language's regional default. An explicit unsupported selected locale refuses visibly, including
offline preparation, shell startup, and valid frames sent to `call` or `batch`.
Offline help remains available with a usable display locale when the profile or its locale
preference cannot be used. `claimgrind configure --show` reports effective public settings and
their sources, including the display locale. Use `--format json` for machine-readable output.

The wording selection uses `--language`, `CLAIMGRIND_LANGUAGE`, profile `language`, then `LC_ALL`,
`LC_MESSAGES` and `LANG` through supported language matching. For example,
`claimgrind case get REF --language en --display-locale lv-LV` uses English wording with Latvian
date and numeric conventions. CLI and Web use medium dates for the selected display locale. Explicit preferences at shell startup
are defaults for commands in that shell. Each command resolves a fresh presentation context; review, paging, receipts and recovery keep
that command's context. If the client's timezone database lacks the supplied installation zone,
observation output shows the same instant explicitly labelled UTC; the server's business date is
retained. Changing a preference does not reinterpret a previously authored amount or
date. JSON requests/replies, DATA output, CSV, identifiers and protocol tokens remain canonical.

On a first visit, Web checks each browser language preference in order. It uses an exact display
locale when available, then the matched language's declared display locale. A display-only language
with a single regional format supplies that format. For example, `ar` selects `ar-AE` and `ar-EG`
selects its exact format. Saved preferences take precedence over browser negotiation.

A ledger request's identity and installation are frozen at its first preview. A long confirmation
cannot silently allocate another operation or switch installations. Expiry requires an explicit new
review. Session termination has its own recovery. Fresh named commands can omit the request
ID and use the current typed termination scope. An explicit request ID or `--dry-run` requires
`--installation-id UUID`. JSON invocation frames require `installationId`, including during
settlement or retirement. After uncertain termination, use the settlement-only frame printed
by the CLI against its original installation. An uncertain retirement prints its original bound
request. These commands use no ledger journal and never repeat automatically.
