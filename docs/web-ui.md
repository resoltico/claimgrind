# Web UI

The [workspace components](../web/src/ui/) own the interface. Page places the heading and primary
action before the operation feedback, view tabs, toolbar and content. Section keeps its heading,
count, secondary actions and body inside one card. The outcome banner takes focus and links to the
receipt after a change.

Field owns control labels, hints, rules and errors. Text, date, select and combobox controls share
the sizing and border tokens in [field.css](../web/src/ui/field.css). The control box draws the
only border and focus ring. Its inputs and date segments stay inside the box, and its inner button
sits at the inline end with a transparent background and zero border. Focused date parts use
the subtle accent pair or the system highlight pair in forced colours. MoneyField joins the amount
and currency under one border with an inline-start divider on the currency. Shared rows align
labels, controls and hints. A hint sits one `--space-1` gap under its control or option group.
Canonical typing rules stay visible with controls that accept the canonical form. Input errors
remain associated with the relevant controls. Money pairs show whether both inputs can be omitted.
The Filters and export buttons wrap together. On phones, the search stays in the toolbar and
Filters opens a bottom sheet.
From 640px through 1023px, the sidebar uses icons and keeps the account name in the account
button’s accessible name. From 1024px, the sidebar also displays the full account name.

## Data tables

Core supplies chip tones, table prominence, column joins, recommendations, consequences and empty
wording. DataTables use wide rows from a 64rem container, medium rows from 50rem and cards at
smaller widths. The root reserves space for classic scrollbars, so short and long lists keep the
same width and opening a work dialog keeps the page behind it still. The
[layout styles](../web/src/ui/layout.css) set default table column measures of 10rem for identifiers,
14rem for text, 12rem for people, 9rem for money and 18rem for chips. In tables at least 50rem wide, text and claimant
columns are capped at 14% of the table width. Wide and medium cells have at least 12px
between contents and align on the first text line. Medium rows stack columns that Core marks
secondary under the first primary cell. Cases keeps those values stacked until its table is
74rem wide. The Cases table reserves space for money. Every data table keeps case references on
one line in medium and wide layouts; cards keep the identifier measure, so a reference wraps only at
its hyphens. All desktop routes share a 15rem sidebar and the same
content gutter. Breadcrumbs share the same top inset and content edge across routes. The case
header card follows the page's card edges and uses equal padding on each edge. Medium dates remain selectable in
linked rows and keep their ISO value in DATA. Card values flow in reading order.
A wrapped value and the value after it start their own lines. A card chip label wraps only when
its full width exceeds the line. In cards, monetary values start
at the inline edge, and rows with a menu reserve room for it at the inline end of the first line.
A recommendation sits below the values and the stack.

A joined value marked absent is hidden, and the anchor's own absent value remains visible. A state,
toned code or list of codes joins a chip anchor as one list. The web can condense this list to its
first two chips and a count of the remainder, with the full list in its accessible name. The CLI
uses the locale's list separator and keeps the list in the anchor cell. Compact tables allow
the list to wrap within that cell. Other present joined values follow the anchor in the declared
order. In the web Cases list, the next reminder action and date form a group below the case state.
They share one line when they fit. A longer action wraps beside the selectable date, aligned with
its first line. If the action has too little space to wrap at word boundaries beside the date,
the date follows within the group.

When a grouped table stacks its columns, the first column's label appears beneath each group
heading. The table keeps its column headers available to assistive technology.

Text and Cases table references use the workspace font. Other identifiers use the mono font at
the surrounding size. Identifiers wrap first at separators when they wrap. Amounts stay on one line when there is room. At smaller sizes they wrap between digit groups and keep the currency with the final group. A word can split when it
exceeds the width available to it. The browser matrix exercises maximum accepted values in the
[limits fixture](../web/e2e/design-matrix-fixtures.ts) at each layout boundary. Row controls stay
inside the list at every supported width. Text stays complete on screen. The phone app bar's
repeated title is the sole exception and uses a one-line ellipsis. The case breadcrumb shows
the full reference.

Subject facts use paired label and value tracks shared by each visual column. The grid has three
columns from 56rem, two from 35rem and one below. Each stage shows a dot, a decorative connector,
its label and any details. The paid stage retains its informative money meter.

A row recommendation uses a short core label on a secondary button. Each page and dialog allows
one solid primary action. Selected choices use the subtle accent and keep the radio indicator.
Language option hints appear below the language name in the current interface language. The theme
option that follows the device shows the active theme below its name and exposes it as the
radio’s accessible description.

The cascade runs through reset, tokens, base, layout, components and views. The theme generator reads
[tokens.json](../web/src/theme/tokens.json). Keep authored styles in the declared layer and use logical
properties for inline and block spacing. Check keyboard focus, Arabic, both colour schemes, reduced
motion and forced colours.

The [design lint](../web/scripts/design-lint.mjs) confines form controls to the UI components and
restricts `overflow-wrap: anywhere` to identifier values. The browser matrix checks
control geometry, word integrity, primary emphasis, page offsets, minimum type size, disclosure
placement, page titles, first-row position and feedback focus. See [Verification](contributing.md#verification).
Work dialogs center within the usable viewport with a shared 48rem cap and stable top edge. The entire work dialog scrolls at every height, with the header and actions in document flow.
Anchored completion popovers keep their separate body scroll behavior. The [design matrix](../web/e2e/design-matrix.spec.ts) exercises balanced
gutters, focus outlines, wheel and keyboard access, and transitions through selection and review.
Review enters at the heading and the active scroll surface returns to the start. **Return to editing**
restores the draft and moves focus to its review action. A discard confirmation starts at **Keep
editing**. Exact confirmation associates the displayed value and mismatch feedback with its input.
Session termination moves focus to the dialog heading as the confirmation button becomes disabled.
Escape can dismiss the dialog after an unconfirmed reply has appeared.
After sign-in returns to the workspace root, the browser restores the requested workspace route.
If the browser has already opened an explicit workspace address, that address takes precedence.

Web keeps route headings in place when workspace feedback appears. If a recheck replaces the heading for the same account, keyboard focus follows it until the user moves focus.

Payment selection shows the transfer date, amount, direction, reference and ID before the choice.
Each payment choice pairs the action and payment ID in its accessible name. The accessible
description adds the transfer facts. The review displays the former entry, the entry to record, and any net
balance changes.
The [deployment qualification](../web/e2e/deployment-qualification.mjs) checks the framed mark in
Web and Keycloak using the served SVG and rendered pixels.

## Pages of a list

A long list shows one page at a time: cases, reminders, people, roles, access requests, both
histories, the access and export log, payments, notes and the choices of a form field. A page has at
most 50 rows, or 20 payments, so a refresh costs the same on every page. The
[page hook](../web/src/hooks/useEndpointPage.ts) and its [buttons](../web/src/ui/PageMoves.tsx) are
the same everywhere.

- **Previous page** and **Next page** keep their place and are disabled where there is no page.
  The page number counts from the first page. The server gives no number of pages.
- A new page begins at the top of the list. Focus goes to the start of the list, and the page number
  is announced.
- A refresh or a mask keeps the person on their page, which shows what now follows its place in the
  list. If the server says that the list changed, the list says so and offers the first page.
  Screen readers announce this once, not at every refresh.
- If the server no longer accepts the place, the list shows its first page and says so.
- A new filter, order or search starts at the first page. The place is not part of the address.
- A chosen access request counts as gone only when its own page was read again without it.

Printing and the browser's own search cover the page on screen. The CSV download of cases, reminders,
a timeline, the account history or the case report has the whole selection. Whoever leaves a list, also
to open a case, comes back to its first page, even if access was being checked when they left. All
payments or notes of a case stay unfolded while access is checked. Recording a note or changing the
payments folds them, and they start at the first page when they are unfolded again.

The further changes in a comparison after a conflict work the same way. Their first page came with the
refused command. The case report differs: it moves forwards only and restarts when the facts behind its
totals change.

## Approvals

A change that needs an [approval](operating.md#approvals) is reviewed first. Confirming it opens the
identity provider in a second window, and the page with the reviewed form stays open. The person signs in
there with the account they use in ClaimGrind. The window closes by itself, and the page sends exactly
the reviewed request. If the browser opens no window, or the person closes it, the page's link opens
another one. **Cancel**, or five minutes without an approval, returns to the form with its entries, and
nothing is sent. If the account changed meanwhile, the change is refused and can be reviewed against the
latest state.

If the answer to an approved change is lost, **Send again** first sends the same request without asking. A
change that was recorded shows its receipt, and one that can no longer be sent says so. Only if the server
answers that it still needs an approval does the page ask for one, and then it sends the same request once more.
Because the browser may open no window by then, the link opens it.

**Access and export log** asks in the same way before it shows anything. **Approve and show** opens the
window; then the pages of that choice of filters stay readable for 30 minutes from the sign-in. At the end the
entries leave the page and the button returns, and a new approval goes on at the same page. Other
filters, and a reload, need an approval of their own.

## Lifetime of private views

Private endpoint views start masked when the document is hidden or the browser reports it is
offline. Focus, visibility changes, restored history and renewed connectivity trigger fresh
authorization. A document suspended for history restoration stays masked until it receives a
page-show event.
When the browser goes offline, the workspace masks private facts and shows an offline status.
Draft text stays in the tab. Settings remains available for local preferences until the connection returns.
When the session ends, the text goes too, as [described below](#when-a-session-ends). An operation with an
uncertain result keeps its existing recovery identity.

Private facts stay on screen for at most 15 seconds after the request that authorized them was
sent. This is their display lease. While the page is in front, the app asks again 12 seconds after
the oldest answer on screen was sent, first for the requester and then for the other views, at most
three at a time. It starts no such round within a second of the last one, whatever came of that.
New answers replace the old ones without masking. If one view has no fresh answer
in time, the whole page is masked at the old deadline, because editors combine facts from several
views. A refusal masks the page at once. An earlier reply cannot restore a masked view.
While someone presses a button of the page, new answers wait for the release and the click, so that a list that
renews itself does not move the button away. They wait for at most 1.5 seconds, and their time goes on meanwhile.
A refusal, an erasure, changed access, a hidden page and the deadline still take facts away at once.
If a refresh that the person asked for fails, the list says so and keeps its rows until their deadline.
Views that refresh the same data share one request. The 15 seconds count from when that request was sent,
for a view that joined later too.

The reason a command was refused can name facts of the case, such as the state it must have. It is
shown as long as the case is. A mask hides it, renewed access to the case brings it back, and a
refused read, an erasure or another requester removes it.

An open editor stays open while the page is masked: its draft, step, focus and caret stay as they
are. The form shows only what the person entered. A prefilled field that nobody touched is empty and
read-only until access is confirmed. The form keeps its height and scroll position. Once someone has
typed in a prefilled field, its text is their draft. **It stays on screen during a mask with
whatever private fact it began with**, also if it is typed back to its original value. Nothing
starts from a masked form, and hidden values reach neither a request, a message nor the stored
draft. A request already under way goes on. While the name of a chosen person is hidden, the picker
shows "Account" instead.

An open account, the details of an entry and the dialog that ends sessions stay open in the same way, without
their facts. The details of an entry close once the page has all its answers, or their failures, and nothing on it
shows that entry any more. Only one source on a page fills the dialog. Technical details that were open
inside a dialog are open again when its facts return, until the dialog closes.

While masked, the page keeps the facts of an open editor in memory. They leave it when access is refused,
to a view or to a request of the form itself, when the case is erased, and when the session ends or another requester signs in, also in a hidden page. What the
person entered stays, and so does the text of a command that they already sent.

When access is granted again, the form starts from the case as it is now, with what the person entered. The draft
keeps the revision it was opened at. If the case has changed since, the server refuses to save it until the person
has compared their draft with the latest case.

The form of an account works the same way: it goes on with the control in the page's next answer about that account.
A reminder, payment, note or attachment is read on its own for this. If the case, the entry or the account no longer offers the
action, the form closes, what was typed in it is lost, and the page says why. If the account has changed since,
the server refuses the review and the person chooses to go on from the latest account. The form of a new account goes
on with what the requester may do now, or stays read-only until the person discards it. What was typed is lost in a
form opened from an access request, which closes after any refusal, and in an account's form when the list of accounts
itself is refused.

When the requester's own roles change, everything that was read before leaves the page at once, also on pages that
were left, and is asked for again. An open form follows the same rules as after a refusal: it goes on with what the
person entered if the action is still offered, or closes and says why. A review made before the change does not
return; the person asks for it again. Another person, or a new session, starts with an empty workspace.

The mask covers the page. It covers neither the address nor the browser's history. An address names its page by
the identifier of the case, person or reminder, and may hold search text and filters.

An open review, a comparison after a conflict, a receipt and the results of unresolved changes are asked
for again with the rest of the page. A review that comes back unchanged except for the time of the
reading changes nothing on screen, so a typed confirmation and the focus stay. If anything else in it
changed, the form returns with a notice and the confirmation is gone. **Confirm** therefore always sends
the review on screen. For an attachment, this sends the name, length and digest, not the file. A comparison goes on
with the latest state of the case; the changes that came with the refusal stay as they were.

A review, a comparison and the result of an unresolved change without a fresh answer leave the page
alone at their own deadline, and so does everything under a mask. They are asked for again once access is
confirmed. That a change was recorded stays on the page all the time, with its operation ID.

A download, an export or an upload that the person started goes on while the page is masked, because
the server authorized it when it began. It ends when the person cancels it or leaves its page, when access is refused, when
the case is erased, and when the session ends or another person signs in. The app saves a file only if the
reply names the account that started the transfer. If a transfer ended without a file, the page says so when it
returns. An export also ends after 20 seconds without a reply.

An open attachment preview stays as long as the renewed list of attachments still offers it with the same content.
Its bytes are not asked for again. They leave memory when the preview closes, when the list no longer offers it, when the page is
left and when access is refused.

A masked page is short, so it moves to its top, where it says what it waits for. Once it has all its answers, or
their failures, it returns to where the person had scrolled. It stays where it is if they scrolled, pressed a key or
moved the focus meanwhile, after a refusal, for another person, on another page, or if it became too short.

A read that was refused before and is refused again masks nothing. After a new refusal, each view is
asked once more, and those still granted return.

Search suggestions are not asked for again. They leave the page at their own deadline and the rest
stays. Screenshots, copied text and files already saved are outside this control.

The lease ends when either the monotonic clock or the wall clock says that 15 seconds have passed,
so time asleep counts and a wall clock set back does not extend it. Animation frames check it before
paint, even if a timer is late. After a sleep, the facts are masked before the first paint that the
browser makes. What the operating system shows before that from its own picture of the window is
outside the app's control.

A browser may draw no frames in a covered window that it still reports as visible. A timer checks
the lease there every second, so overdue facts stay for about one second more (1,008 ms was the
longest in measurements with Chromium, Firefox and WebKit), or longer if the browser delays its timers. A browser that suspends the page altogether can leave its last picture on
screen. In each case the check runs before the next frame is drawn.

Component state must not hold documents, screens, rows or controls. Lint type-checks the sources
against [state hooks that refuse them](../web/private-facts/react.d.ts), and
[holders.mjs](../web/private-facts/holders.mjs) names the exceptions with their reasons.
To act on a chosen row later, keep its key and
look it up in the current answer. To show the reply to a component's own request, ask with
`useAskPrivately` and keep it with `useKeptAnswer`. Lint refuses direct requests elsewhere, except in
the files that [private-facts-lint.config.ts](../web/private-facts-lint.config.ts) names. Neither
check sees a private fact copied out as text or a number, kept in a module variable or a closure, or
hidden by a type assertion. Reviewers check those.

The [read timing probe](../tests/ClaimGrind.IntegrationTests/Storage/ReadTimingProbe.fs) measures
the requester context, work counts and a case page with their audit writes over repeated
foreground refreshes. The display deadline leaves room for those reads to complete while
bounding how long an idle visible view keeps its current authorization.

## When a session ends

A session ends at the [idle limit or the 8-hour limit](operating.md#access-review-and-sessions), when
someone ends it, or when the identity provider reports a sign-out.

Two minutes before either limit, or a third of a shorter idle limit, a notice at the top of the page says
when the session will end. It speaks once more 30 seconds before, or halfway through a shorter notice.
Before the idle limit it has the button **Stay signed in**, and any other input keeps the session as well.
Before the 8-hour limit it has no button, because only a new sign-in helps. The notice is announced to
assistive technology, takes no focus and stays in reach over an open dialog.

After any end, the page removes everything private, **what the person typed included**, because nobody may
be at the screen. The text stays in the memory of the tab, and the page says only that it is kept. A lost
connection alone does not end anything, but if the last limit that the page heard of passes while it is
offline, it removes the text then.

**Sign in** opens a new tab. Back in the original one, the page checks who signed in. The same account in
the same installation finds its text in the form again or, if that form did not open, above the page with
a button to discard it. Any other account or installation never sees the text, and the page forgets it.
Reloading or closing the tab, **Sign out** in it, and ending your own browser sessions in it lose the text
as well.

A tab works in the session it was opened in. If someone signs in again from another tab, the older tab's next
request is refused. It then asks the server which session the browser holds, puts its text away as after any
other end, and goes on in the new session.

A refusal alone ends nothing. If the same session goes on, the page takes the new security token from the
answer, asks for its views once more and keeps what was typed. If that token is refused as well, the page
takes another one only after 15 seconds. If the question gets no answer, the page stays as it is.
