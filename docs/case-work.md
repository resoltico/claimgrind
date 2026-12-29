# Case work

Use **Find a case** from the sidebar or the phone toolbar. Suggestions appear inside the dialog. Press Ctrl+K, or Command+K on Apple
platforms. Choose a suggestion, enter an exact reference, or search All with your text. **Filter this
view** limits the current worklist. Use the **Cases** breadcrumb to return to your last worklist.

Tables show the columns relevant to each view. Secondary values sit under the first primary value
on narrow screens. Row menus offer additional controls and **View details** opens a dialog.
The worklist checks for updates when you return to the window. Its footer shows the last update and
supports a manual refresh.

Adding a note and completing a reminder from its primary button record the change in one step.
Choose **Complete with details…** in the reminder's menu to edit the completion date and review
it. The result remains visible until you dismiss it or leave the case.

Start in **Cases** to find a claim, record its facts, decide an amount, record payments or plan work.
ClaimGrind records assertions; it does not decide coverage or transfer money. Use fictional data for
[getting started](getting-started.md).

## Find work

Cases opens at **Needs attention**. Use the view tabs, **More views**, and **Filter this view** to narrow the results.
On phones, swipe the view tabs to reach More views or open **Filters** for the list filters and export.

| Case views | Default order |
| --- | --- |
| Needs attention, Mine, Overdue, Due today | Earliest pending reminder first to bring scheduled work forward |
| No pending reminder, Unassigned, Undecided, Decided, not fully paid | Oldest received date first to bring long-waiting cases forward |
| Closed, Voided, All | Most recently changed case facts first to surface recent activity |

Missing dates sort last. The case reference breaks ties. Choose **Order** to override a view’s
default, including ordering explicitly by issued reference. The list shows the order used.

**Mine** finds active, open cases you are assigned to and can currently read and manage. Choose
**Assigned to me** to find readable cases with your recorded assignment in the selected view,
including closed cases in the Closed view. **Unassigned** finds active, open cases with nobody
responsible. Supervisors can find active assignments for unavailable people through People and hand
the work over without clearing its reminder dates.
**Decided, not fully paid** includes partly paid cases. Cases ready to close and active cases with financial exceptions need attention too.
A case with several attention reasons counts once. **Due today** includes any active, open case
with a pending reminder on the business date, including cases that also appear in **Overdue**.
**Next reminder timing** classifies the earliest pending reminder. Select **Today** in Reminders for
individual reminders dated today.

Search matches issued references, policy numbers, insurer claim references, party names and
contact details, and current narratives. Percent, underscore and backslash are literal text.
An exact readable issued reference has a separate **Open** link even when the filters exclude
the case. The link opens the stable Case ID. Policy numbers and insurer claim references are
searchable facts. Exact lookup uses the issued reference or Case ID.

An empty worklist distinguishes a view with no matches from an accessible scope with no cases.
Use **Clear filters** to remove applied filters while keeping the view.

When search text is incomplete or invalid, Cases keeps your draft and the last valid selection.
Submit the draft to see the correction needed. For a malformed bookmark, correct or clear the listed
filter before loading results. For a repeated single-value filter, choose the value to keep, edit
it if needed and apply it. Other filters stay in place.

Case and reminder tab counts retain the applied filters, including a selected case in Reminders,
but not the search text: a count shows how many items its tab holds, searched or not.
Each tab counts its full view using the same read as the list rows. The main navigation badges summarize all work you
can read across the installation.

Open a row for its workspace, or use **Reassign** to hand it over directly. Totals use the same selection
and remain separate by currency. **Next page** and **Previous page** move
through the list.

```sh
claimgrind case list --view needs-attention
claimgrind case list --responsible-actor ACCOUNT-ID
claimgrind case list --view closed --assignment assigned-to-me
claimgrind case list --view due-today --next-reminder-timing overdue
claimgrind case summary --view mine
```

Responsibility leaves read permissions as they were. Dates and overdue labels use the installation's
business date.

In Web, a list shows one page of up to 50 rows. A change in the register does not move you to another
page: your page shows what now follows your place in the list, and **This list has changed.** offers
the first page. If your place is no longer valid, for example after the business date changes, the
list shows its first page and says so. Printing and the browser's own search cover the page on
screen; **Download CSV** has the whole selection.
Report pages also restart when the facts contributing to their totals change.

Find shows policy numbers and insurer claim references beside matching cases. A reference with invalid
check digits shows an explanation beside the results. An unmatched search shows an empty state.

## Open a case

Choose **Open a case** to open the centered work dialog. On a short screen, scroll the dialog to reach **Review changes**. The register assigns a reference when you record the case, and the receipt
shows the assigned value. Use the policy number or insurer claim reference to record external identifiers.
You can add the incident date and country, received date, narrative, policy number, insurer claim
reference and claimed amount with its currency. The received date is when your office received the claim. Each observed date must be a valid calendar date at
or before the business date. If the received date is earlier than the incident date, the review
asks you to check that the dates are not swapped. You can still record the actual dates.

Case pages and receipts leave out facts that are not recorded; tables and correction forms show
**Not recorded**. An unrecorded country represents an unknown country. Explicit
zero claimed money remains visible and contributes to summaries. An amount and currency are
recorded or cleared together. Amend or correct facts as they become known.

Use the party rows while opening the case or manage parties from the workspace. A case can have up
to 20 current parties, with multiple claimants, insurers, representatives or other parties. Record a
name, contact details or both. Party changes require Register and access to the case. Removing a
party hides it from current party lists. Its history stays available to authorized readers until
case erasure. Case CSV joins current claimant and insurer names in creation order.

From the CLI, `claimgrind case open` records the case and returns its assigned reference.

## Link related cases

Adding a link requires Manage case work on the source and read access to both live cases. You can
include a note. The source shows readable outgoing links. The target shows readable incoming links,
newest first, with a count of readable sources. Each case can have up to 20 outgoing links. A source
handler can detach an inaccessible link using a separate control. Erasing either case closes the link
and clears its private target and note, including links detached earlier.

## Open the case workspace

The header identifies the case. The tracker shows recorded stages; Claim, Payment decision and payments,
Notes and Activity occupy the main column. Work and Reminders sit beside them. The primary action is
the core's recommendation. **More actions** groups the other offered changes, including data stewardship.
Activity and receipt details show the recorded comparisons and IDs,
versions and copy controls.

Payable coverage uses current net payments in the decision currency. The tracker gives closure its own step.
Voided and erased cases show their disposition. A reinstatement notice remains until the next fact change.
A blocked task link explains what the action requires and shows any offered alternative while preserving the workspace.

An authorized reference bookmark opens the canonical Case ID URL and keeps its selected reminder
or editor. A malformed reference stays on its original URL with input guidance. A valid unavailable
selector receives the same refusal whether the case is missing or outside your access.

## Decide and record payment

Choose **Record payment decision** to enter the decision date, payable amount and currency, and
optional decision basis. On an open case with a recorded decision, choose **Change payment decision**
to update it. Omitted values stay as recorded. Clear the basis explicitly when it no longer applies.
A change that would leave all values as recorded is refused without adding a version. You can revise
or withdraw a decision independently of recorded payments. A zero-payable decision with zero net
paid shows **No payment due**. Enter amounts to the currency’s minor-unit precision.

Use **Record actual payment** for each transfer or return. Enter the direction, the actual payment
date, a positive amount and its own currency. Include the bank or letter reference and a payee
from the case's current parties when known. A payment can precede the decision or use another
currency. The payment date must be at or before the business date.

Payment changes can be recorded independently of other case edits. A review's balance is advisory.
The receipt shows the exact balance change. Payments advance the case version, so a decision or
closure reviewed against an earlier version needs a fresh review.

The case shows exact net paid for each currency with current transfers. Equal payments and
returns leave a recorded zero. Removing the last entry removes the currency balance.
Progress compares the decision's payable amount with the net in that currency and shows the
exact amounts alongside a meter when comparable. Transfers keep their own dates. **Latest
transfer date** is the greatest date among current payments and returns.

An overpayment, negative net in any currency, or a Settled outcome without a covered positive
payable raises **Payments need review** on an active case. It suppresses **Ready to close** and
the seeded close outcome. Authorized users can deliberately close by choosing an outcome.
Active closed cases remain eligible for payment recording, correction and removal. These changes
preserve the recorded closure and can bring a closed case into **Needs attention**.

The workspace shows the latest three entries and their total count. **Show all payments** opens
the paged list, also available through `claimgrind case payments`. Use **Remove payment entry** for
an assertion recorded in error. **Correct payment entry** asks which facts to change and keeps
the other facts. The original payee can be kept even after removal. A changed payee must be a
current party on the same case. Clear a reference or payee explicitly. A successful correction
records both entry identities in one operation.

## Plan case work

Set a responsible person and write a Handling summary in Work. Assignment requires an active open case;
summary edits also permit a closed active case. If someone loses access or is disabled, their assignment
remains visible as unavailable so another handler can take over. Summary author and time follow actual
text changes, independently of assignment.

Add next reminders with a short action and planned date. Choose Follow-up or Deadline. Pending
deadlines past their due date appear first in case attention. To complete a reminder, enter when
the action was done or use today's business date. A completion date cannot be in the future.
Deadlines completed by their due date show Met. Later completions show Missed. **Complete and plan
next reminder** records both changes together. Reopening a completed or cancelled action requires a date.

Closing or voiding preserves pending actions and their dates. Reopening a closed case or
reinstating a previously open case returns pending actions to active queues. A previously closed
case stays closed after reinstatement. Complete/cancel can clean up actions on a closed active case. Erasure clears work and reminders.

## Add and review notes

Write a note in the Notes composer and confirm **Add note**. Notes permit up to 2,000 Unicode scalar
values and 8,192 UTF-8 bytes, with LF line breaks. You can add or remove them on an active open or closed
case when you have Read case and Manage case work. Voided or erased cases refuse note changes.

Unsent inline text stays in memory for the same signed-in account and case through read refreshes,
Settings, and unrelated reminder or financial changes. Leaving a dirty case asks for a decision.
Cancelling a copied review keeps the inline text; only its own unchanged accepted note or explicit
discard clears it. Signing out or changing the account/session clears it; it is never saved for restart.
Same-case read refreshes preserve the active composer and caret while checking facts and access.
An access refusal keeps the composer hidden until a fresh read permits adding notes.

The workspace shows the latest three current notes and their count. **Show all notes** expands the list
in place and pages through the rest. Removing a note removes it from the current list. Full history can
still disclose its text until case erasure; summary history does not reveal note text.

```sh
claimgrind note add CASE-REFERENCE --text "Called the claimant; awaiting documents."
claimgrind case notes CASE-REFERENCE --all
claimgrind help note remove
```

Notes are independent changes and do not require a case or work revision.

## Add, download and withdraw attachments

Open **Attachments** in the case workspace. Anyone who can read the case can list and download
current files. A human case handler can add and withdraw files on open and closed cases while
writes are available. Voided cases retain readable files.

Use **Choose a file**, or drop or paste one file on **Drop or paste a file** when your browser
supplies a file. Review its saved filename before confirming. The register refuses file types
that can run programs, such as `.exe`, `.js` and `.msi`. Put a refused file in an archive if the case
needs it. The register preserves the exact bytes and stores one copy of identical bytes per case.
Each file can be up to 25 MiB, including empty files. Each case can retain up to 100 distinct files
and 256 MiB in total. The attachment row menu offers **Download**, **Try preview**,
**Withdraw attachment** and **View details** as available. **Try preview** is available for static PNG and JPEG images and PDFs that
match the supported media profile. A preview is ready after the browser decodes the image or renders
a PDF page. The PDF viewer displays pages and static form appearances in a read-only view.
**Download** remains available if the preview fails.

Use **Cancel transfer** while ClaimGrind reads the selected file or receives a preview or download.
The picker becomes available when a cancelled file read has finished settling.
After ClaimGrind hands a verified download to the browser, the browser manages the save. You can also
cancel a confirmed upload. If it has already been sent, check the original operation ID for the
recorded outcome.
Same-name files show their attachment IDs. Use **View details** to copy the full ID of any file.

Withdrawal records who acted and when. It hides the selected attachment's details in current
reads, earlier receipts and history. Its bytes still count against the case's limits. Uploading the
exact bytes again requires a new review and creates a new attachment ID that can be read. The
earlier ID remains withdrawn. Whole-case erasure removes the retained files and private details.

```sh
claimgrind case attachments CASE-REFERENCE --details
claimgrind attachment add CASE-REFERENCE --file ./evidence.jpg
claimgrind attachment download CASE-REFERENCE ATTACHMENT-ID --output ./evidence-copy.jpg
claimgrind attachment withdraw CASE-REFERENCE ATTACHMENT-ID
```

Use `--details` to find the attachment ID in the list. The CLI refuses an occupied output path
before authentication, including an existing directory or symlink. It checks the identity, name, size
and SHA-256 against the current authorized list before publishing the verified bytes. It normally
publishes atomically from a private staging directory in the
system temporary area. When the destination is on a different filesystem or the filesystem rejects
hard links as unsupported, the CLI creates the destination exclusively and writes the verified bytes
there. Both methods refuse existing entries, including symlinks, and request owner-only permissions.
On filesystems such as FAT and ExFAT, the volume's mount policy controls permissions. An abrupt stop
can leave a private staging file or an incomplete destination. Direct creation opens the requested
path once with no overwrite. For failure cleanup, the CLI holds the parent directory open separately
and only attempts removal when it can match the directory entry to the file it created and the
directory is protected against replacement by another user. In the shell, Ctrl-C before publication
cancels the save. A save that completes while Ctrl-C arrives reports success. Review any remaining
file before retrying. Downloaded copies remain under the recipient's
control after withdrawal or erasure.

## Work attention and queues

Open **Reminders** for actions across readable cases. Select **Pending**, **Mine**, **Overdue**,
**Today**, or **Upcoming** from the tabs. **More views** contains **Completed** and **Cancelled**.
**Filter this view**, the toolbar filters, and **Download CSV** use the current selection.

Open **More filters** to use **Manual filters** or change **Include inactive case work**. Manual
filtering uses **Pending** when no state is selected. Choose **Any** to include completed and cancelled
reminders. The toolbar shows the effective defaults for the selected mode. Including inactive case work
includes closed or voided parent cases where the selection permits them.

An overdue plan still counts as a plan. A case can appear in both overdue and today action queues.
Counts and loaded pages can change as others work; refresh for current results.

Reminder links select the exact reminder within its parent case, including completed or cancelled
reminders. Direct URLs and reloads read that reminder directly. A known return to the queue restores its
filters, scroll and focus under the same workspace owner; direct entry falls back to the reminder queue.

## Close or reopen

Choose **Close the case** when handling is finished. Confirm the outcome and optionally record a
closing note. When no financial exception needs review, the core suggests Declined for zero
payable or Settled when net paid covers a positive payable. You can choose any listed outcome.
The review shows **Payments need review** when the resulting closure would need financial
attention. The receipt includes any closing note. The Closed tracker stage shows the outcome
and the business date of the close.

Choose **Reopen the case** and enter a reason. The receipt and authorized history record it.
Reopen and close again to record a new outcome. Each close remains in history.

## Correct existing facts

Choose **Correct case facts** to revise selected registration and decision facts together. An open case needs an
existing decision; a closed case can be corrected with or without one. Unselected facts stay unchanged.
Correction requires an existing decision for changes to the decision group. You can clear the decision
basis or withdraw the decision while keeping payment entries. A refused correction records nothing.

Edit forms show current values immediately. Values that match the observed values are omitted from an
update. Emptying a clearable value clears it. An untouched update is refused without recording a version.
Enter amounts in the selected display locale. The input shows an example and the currency’s decimal limit.
When another change conflicts with your draft, the comparison shows money with its currency and
refreshes the Before panel with the latest case values. Your draft stays as entered until you choose
how to continue.

## Case stewardship

A Data steward can **Void case record**, **Reinstate case record** or **Erase case** when offered. Void records an entry-error reason
and stops business work while preserving contents. Reinstate records a reason and restores the previous open or closed handling. Each
accepted reason remains attached to its own receipt and full history entry, including after later
changes; current rights and case erasure control disclosure.

Erase permanently clears saved business contents, including earlier facts, payments, work, reminders,
notes, attachments, parties and related-case links. The issued Case ID and reference remain. Read the
consequence and type the shown reference to confirm.
The erasure review covers owned work, notes, reminders, parties, attachments and retained relationships
even when the case revision stays fixed. If the review becomes stale, read the current case and
review the erasure again. Confirmation also checks current permission.
Erasing either case closes the relationship and clears its retained target and note, including
a link detached before erasure. An authorized source handler can detach an active link using
its handle when the target is inaccessible. Free text authored independently on another case
keeps that case’s own erasure lifetime. See [erasure limits](operating.md#erasure-limits) for
backups and external copies.

## Review, confirmation and delivery

Forms keep applicable hints, precise input rules and input issues with their fields. Language and
regional formats are independent. A format change does not reinterpret an amount already entered.
Input-issue summaries link to the corresponding controls.

A new visible review starts at the beginning and focuses its heading. Reading position stays with the
same review through Settings and display changes; returning to edit restores the authoring position.

Review the proposed changes and confirm once. An interactive CLI command can read an omitted version
and freeze it for review; automation supplies its expected version. Technical versions appear under
Technical details or CLI `--details`. A conflict keeps your draft and requires an explicit fresh review.
The CLI never silently rebases.
When someone changes a case while its browser form is open, the page refreshes and the form keeps
its original values and your draft. Choose **Review against latest** to compare the current, original
and drafted values. If access lapses, the form is hidden until a fresh read confirms access.

In the browser, accepted case receipts show the recorded facts at
full available width, with Close above them; closing the receipt returns to the case workspace.

If delivery is uncertain, keep the original change identity. **Unconfirmed changes** checks it
automatically. If browser storage blocks coordination, open **Unconfirmed changes** and choose
**Check now** on the affected operation. Checks only read the recorded outcome. Reload retains
the identity. Keep the original request separately if you may need to resend it. Follow
[delivery recovery](integrating.md#recover-an-uncertain-change) before starting another change.

The browser asks before leaving authored changes, a pending review or an uncertain delivery.
Closing an untouched invalid attempt needs no discard confirmation. A Settings detour keeps the
draft and reading position. Reload or departure from the workspace can show the browser's native
warning while a change needs protection or delivery is in progress. Draft fields are held in the
current page. The recovery identity can be checked after reload.

## Report on current case facts

Open **Case report** from Cases to report on the current selection. Use the **Cases** breadcrumb
to return to that selection. The Cases queue itself loads the case list. In wide case tables,
ordinary amounts and their currencies fit on one line. Very long amounts can wrap between
digit groups when the full number does not fit.
Use **Filters** to enter both ends of a registered, received or closed date range, then apply them together.
Date ranges are
inclusive. Inactivity uses the latest case-family activity on or before the selected date. A missing
date falls outside a date filter. These reports describe current facts at the observation time.

The report uses the Cases toolbar for changing the selection. Clear any applied filter with its chip.
**Group by** is in the toolbar, and **Export report CSV** is beside the heading. The report URL
keeps the active filters and grouping when shared, reloaded or reopened from browser history. When
you change grouping, focus stays on **Group by**. Submitting or clearing a search keeps focus
in the search field. Clearing an applied filter moves focus to search.
Each group heading gives its case count once per page, above rows that start with currency.
The ungrouped report shows the selection count above the currencies.

Choose a summary group for registered, received or closed month, outcome, responsible person or
days open. Each report page shows the whole selection's case counts and a page of its groups and
currency breakdowns. Claimed, payable and net-paid totals include counts of the cases that
contribute them. A group can contain cases with no recorded money. In the CLI use
`claimgrind case summary --group-by received-month`.

Use **Next report page** to continue and **Restart report** to return to page 1. When a page link
becomes invalid, restart the report to refresh the selection. For a temporary read failure,
**Try again** reloads the requested page.

**Case list (CSV)** in the Cases **Export** menu and **Export report CSV** download the current selection. A case report
can be exported with or without grouping. The export uses the selected grouping and filters
regardless of the report page on screen. If a continuation is refused, restart from the first
page to confirm the current selection before exporting. Empty results distinguish a filter
with no matches from an accessible scope with no cases.

Activity and reminders retain **Download CSV** for their own selections. The reminder export
includes kind, completion date and deadline outcome. A denied, oversized or interrupted
export displays an explanation and leaves no partial download. See
[CSV downloads](integrating.md#csv-downloads) for the API and CLI completion rules.

## Daily reminder digest

An Owner can add a digest email address to a person's profile. With SMTP enabled, ClaimGrind makes
at most one delivery attempt per business day for an eligible recipient with reminder counts for
readable work assigned to them. The message links to the Reminders queue, which supplies current
dates and attention.
See [Digest configuration](operating.md#daily-reminder-digest).

### Case reminder queue

The case workspace supplies a **Reminders for this case** link for a readable case that has not been erased.
It opens the queue with that case reference, an explicit **Any** state selection and inactive cases
included, so pending, completed and cancelled reminders on closed or voided cases remain reachable. The queue visibly identifies whether the restriction uses a case
reference or ID. State, due, assignment and text selections compose with it and survive reload.
**Clear case restriction** removes only the case target, preserving the remaining filters and
starting from the first page. The query still checks current access; the caption does not establish
that a requested case exists or is readable.
