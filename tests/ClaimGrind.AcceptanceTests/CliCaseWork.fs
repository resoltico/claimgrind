module internal ClaimGrind.AcceptanceTests.CliCaseWork

open System
open System.IO
open System.Globalization
open System.Text.RegularExpressions
open System.Text
open System.Text.Json
open Expecto
open CliCalls

let lifecycleEmptyView =
    testCaseTask "published CLI distinguishes empty lifecycle views from empty scope" (fun () ->
        task {
            use fixture = new PublishedFixture.Fixture()
            do! fixture.Start()
            do! ClaimGrind.TestSupport.IdentityRealm.waitForFreshProviderProof ()
            let environment = interactiveEnvironment fixture "synthetic-owner" "valid"

            let render arguments =
                invoke
                    fixture
                    environment
                    ([ "case"; "list"; "--view"; "all"; "--format"; "text"; "--language"; "en" ]
                     @ arguments)
                    Array.empty
                    0
                |> _.StandardOutput
                |> Encoding.UTF8.GetString

            let emptyScope = "There are no cases in your accessible scope."
            Expect.stringContains (render []) emptyScope "The fresh register has no readable cases"

            let report arguments =
                invoke
                    fixture
                    environment
                    ([ "case"; "summary"; "--format"; "text"; "--language"; "en" ] @ arguments)
                    Array.empty
                    0
                |> _.StandardOutput
                |> Encoding.UTF8.GetString

            Expect.stringContains
                (report [])
                emptyScope
                "The ungrouped report identifies an empty scope"

            let opening = id ()

            let opened =
                verb
                    fixture
                    environment
                    [
                        "case"
                        "open"
                        "--operation-id"
                        opening
                        "--party"
                        "{\"role\":\"claimant\",\"name\":\"Synthetic claimant\"}"
                        "--party"
                        "{\"role\":\"insurer\",\"name\":\"Synthetic insurer\"}"
                    ]
                    0
                |> require "ACCEPTED"

            let reference =
                opened.GetProperty("subject").GetProperty("caseReference").GetString()
                |> nonNull

            Expect.stringContains
                (render [ "--limit"; "1" ])
                reference
                "The active case is readable"

            for lifecycle in [ "erased"; "voided" ] do
                let filtered = render [ "--lifecycle"; lifecycle ]

                Expect.stringContains
                    filtered
                    "No cases match this view."
                    "The lifecycle excludes the active case"

                Expect.isFalse
                    (filtered.Contains(emptyScope, StringComparison.Ordinal))
                    "The readable case remains in scope"

            let payment =
                [
                    "--payment-date"
                    "2026-09-04"
                    "--paid-amount"
                    "10"
                    "--paid-currency"
                    "EUR"
                ]

            let write act revision operation flags =
                verb
                    fixture
                    environment
                    ([
                        "case"
                        act
                        reference
                        "--expected-revision"
                        string revision
                        "--operation-id"
                        operation
                     ]
                     @ flags)
                    0
                |> require "ACCEPTED"
                |> ignore

            let first, second, corrected = id (), id (), id ()
            write "record-payment" 1 first payment
            write "record-payment" 2 second payment

            write
                "correct-payment"
                3
                corrected
                [ "--payment-id"; first; "--paid-amount"; "11"; "--paid-currency"; "EUR" ]

            let activity =
                invoke
                    fixture
                    environment
                    [ "case"; "timeline"; reference; "--all"; "--limit"; "1"; "--language"; "en" ]
                    Array.empty
                    0
                |> _.StandardOutput
                |> Encoding.UTF8.GetString

            Expect.equal
                (Regex.Matches(activity, "(?m)^Case opened$").Count)
                1
                "Opening with parties has one Activity row across one-item pages"

            let detailed =
                invoke
                    fixture
                    environment
                    [
                        "case"
                        "timeline"
                        reference
                        "--all"
                        "--limit"
                        "1"
                        "--language"
                        "en"
                        "--details"
                    ]
                    Array.empty
                    0
                |> _.StandardOutput
                |> Encoding.UTF8.GetString

            Expect.equal
                (Regex.Matches(detailed, "(?m)^Case opened$").Count)
                1
                "Including details retains one opening row"

            for name in [ "Synthetic claimant"; "Synthetic insurer" ] do
                Expect.stringContains detailed name "The opening row displays each recorded party"

            Expect.equal
                (Regex.Matches(activity, "Payment recorded · 10[.]00 EUR · Paid").Count)
                2
                "One row per distinct accepted payment across pages"

            Expect.equal
                (Regex.Matches(activity, "Payment entry corrected · 11[.]00 EUR · Paid").Count)
                1
                "A correction has one activity and names the replacement"

            let effects =
                verb fixture environment [ "case"; "timeline"; reference; "--limit"; "20" ] 0
                |> require "SUCCEEDED"
                |> fun page -> page.GetProperty("items").EnumerateArray() |> Seq.toList

            let openingParts =
                effects
                |> List.filter (fun entry ->
                    entry.GetProperty("operationId").GetString() = opening)
                |> List.map (fun entry ->
                    entry.GetProperty("subject").GetProperty("partKind").GetString())
                |> List.sort

            Expect.equal
                openingParts
                [ "CASE"; "PARTY"; "PARTY" ]
                "DATA retains the case and both party effects"

            for operation, count in [ first, 2; second, 2; corrected, 3 ] do
                Expect.equal
                    (effects
                     |> List.filter (fun entry ->
                         entry.GetProperty("operationId").GetString() = operation)
                     |> List.length)
                    count
                    "DATA still exposes every correlated effect"

            let filtered = report [ "--lifecycle"; "voided" ]

            Expect.stringContains
                filtered
                "No case groups match this selection."
                "The report identifies a filtered empty result"

            Expect.isFalse
                (filtered.Contains(emptyScope, StringComparison.Ordinal))
                "The accessible scope still contains the active case."

            fixture.Complete()
        })

let qualify (fixture: PublishedFixture.Fixture) =
    let environment = interactiveEnvironment fixture "synthetic-owner" "valid"
    let mutable reference = ""

    let context =
        human fixture "synthetic-owner" "context" {| |} 0 |> require "SUCCEEDED"

    let requester = context.GetProperty "requester"

    Expect.equal
        (requester.GetProperty("kind").GetString())
        "ACTIVE"
        "Authorized owner has an active requester context"

    let actor =
        requester.GetProperty("self").GetProperty("actorId").GetString() |> nonNull

    let fact act revision flags =
        verb
            fixture
            environment
            ([
                "case"
                act
                reference
                "--operation-id"
                id ()
                "--expected-revision"
                string revision
             ]
             @ flags)
            0
        |> require "ACCEPTED"

    let work revision flags =
        verb
            fixture
            environment
            ([
                "work"
                "update"
                reference
                "--operation-id"
                id ()
                "--expected-work-revision"
                string revision
             ]
             @ flags)
            0
        |> require "ACCEPTED"

    let reminder act flags =
        verb fixture environment ([ "reminder"; act; reference; "--operation-id"; id () ] @ flags) 0
        |> require "ACCEPTED"

    let current () =
        verb fixture environment [ "case"; "get"; reference ] 0 |> require "SUCCEEDED"

    let expected reminder revision =
        [ "--reminder-id"; reminder; "--expected-reminder-revision"; string revision ]

    let reminderId (receipt: JsonElement) =
        receipt
            .GetProperty("subject")
            .GetProperty("effects")
            .GetProperty("reminder")
            .GetProperty("reminderId")
            .GetString()
        |> nonNull

    let source = "  Incident context\r\nالعربية 😀  \r\n"
    let path = Path.Combine(fixture.Directory, "incident-" + id () + ".txt")
    File.WriteAllText(path, source, UTF8Encoding(false))

    let opened =
        verb
            fixture
            environment
            [
                "case"
                "open"
                "--operation-id"
                id ()
                "--incident-date"
                "2026-09-01"
                "--received-date"
                "2026-09-02"
                "--incident-country"
                "LV"
                "--policy-number"
                "CLI work claimant"
                "--insurer-claim-reference"
                "CLI work insurer"
                "--claimed-amount"
                "100"
                "--claimed-currency"
                "EUR"
                "--incident-description-file"
                path
            ]
            0
        |> require "ACCEPTED"

    reference <-
        opened.GetProperty("subject").GetProperty("caseReference").GetString()
        |> nonNull

    Expect.equal
        (opened.GetProperty("subject").GetProperty("revision").GetInt64())
        1L
        "OPEN accepts one fact version"

    let noteOperation = id ()

    let noteArguments =
        [
            "note"
            "add"
            reference
            "--operation-id"
            noteOperation
            "--text"
            "Published CLI note العربية 😀"
        ]

    let addedNote = verb fixture environment noteArguments 0 |> require "ACCEPTED"

    for details in [ false; true ] do
        let flags =
            [ "--format"; "text"; "--language"; "en" ]
            @ (if details then [ "--details" ] else [])

        let receipt =
            invoke fixture environment (noteArguments @ flags) Array.empty 0
            |> _.StandardOutput
            |> Encoding.UTF8.GetString

        Expect.stringContains
            receipt
            "Published CLI note"
            "The receipt identifies the recorded note"

        Expect.equal
            (receipt.Contains("Case stages", StringComparison.Ordinal))
            details
            "Only detailed note receipts include the readable current case"

    let noteId =
        addedNote.GetProperty("subject").GetProperty("noteId").GetString() |> nonNull

    Expect.equal noteId noteOperation "The actual note identity is its accepting operation"

    let removedNote =
        verb
            fixture
            environment
            [ "note"; "remove"; reference; "--operation-id"; id (); "--note-id"; noteId ]
            0
        |> require "ACCEPTED"

    Expect.equal
        (removedNote.GetProperty("subject").GetProperty("noteId").GetString() |> nonNull)
        noteId
        "Published removal targets the added note on the same case"

    let refusedOperation = id ()

    let staleArguments =
        [ "case"; "close"; "--outcome"; "other"; reference; "--expected-revision"; "2" ]

    let minted = verb fixture environment staleArguments 2
    let mintedOperation = minted.GetProperty("operationId").GetString() |> nonNull

    Expect.equal
        ((require "REJECTED" minted).GetProperty("code").GetString())
        "REVISION_CONFLICT"
        "The CLI-minted attempt reaches the same concurrency guard"

    let refused =
        verb fixture environment (staleArguments @ [ "--operation-id"; refusedOperation ]) 2
        |> require "REJECTED"

    Expect.equal
        (refused.GetProperty("code").GetString() |> nonNull)
        "REVISION_CONFLICT"
        "The valid stale revision reaches the business concurrency guard"

    let listed =
        ProcessRunner.dotnet
            60_000
            fixture.Cli
            [ "recovery"; "list"; "--format"; "json" ]
            environment
            None

    Expect.equal listed.ExitCode 0 "Read recovery after a real stale-version refusal"
    use recovery = JsonDocument.Parse listed.StandardOutput

    let operations =
        recovery.RootElement.GetProperty("recovery").EnumerateArray()
        |> Seq.map (fun entry -> entry.GetProperty("operationId").GetString() |> nonNull)
        |> Seq.toList

    Expect.contains operations refusedOperation "The caller-supplied identity remains recoverable"

    Expect.isFalse
        (List.contains mintedOperation operations)
        "A refused CLI-minted attempt settles immediately"

    Expect.equal
        (recovery.RootElement.GetProperty("status").GetString())
        "NOT_CHECKED"
        "Listing local records does not check them against the service"

    let recoveryText =
        ProcessRunner.dotnet
            60_000
            fixture.Cli
            [ "recovery"; "list"; "--format"; "text" ]
            environment
            None

    Expect.equal recoveryText.ExitCode 0 "Human recovery list succeeds"

    Expect.stringContains
        (Encoding.UTF8.GetString recoveryText.StandardOutput)
        "Not checked."
        "The local listing identifies unchecked records"

    Expect.equal (File.ReadAllText path) source "The caller's CRLF file is preserved"
    let initial = current ()

    Expect.equal
        (initial.GetProperty("work").GetProperty("revision").GetInt64())
        0L
        "OPEN establishes the empty independent work root"

    Expect.isTrue
        (initial.GetProperty("work").GetProperty("needsNextReminder").GetBoolean())
        "Opening without a plan is accepted and needs attention"

    Expect.equal
        (initial
            .GetProperty("state")
            .GetProperty("fields")
            .GetProperty("registration")
            .GetProperty("incidentDescription")
            .GetString())
        (source.Replace("\r\n", "\n"))
        "The prepared LF narrative survives actual service and CLI serialization"

    work
        0
        [
            "--responsible-actor"
            actor
            "--handling-summary"
            "Current handling\nSecond paragraph"
        ]
    |> ignore

    let first =
        reminder "create" [ "--action"; "Contact insurer"; "--due"; "2027-12-31" ]
        |> reminderId

    let second =
        reminder "create" [ "--action"; "=2+3"; "--due"; "2027-12-30" ] |> reminderId

    let queue =
        verb
            fixture
            environment
            [ "reminder"; "list"; "--case-reference"; reference; "--limit"; "50" ]
            0
        |> require "SUCCEEDED"

    Expect.equal
        (queue.GetProperty("items").GetArrayLength())
        2
        "Both independently identified pending reminders are visible"

    Expect.isTrue
        (queue.GetProperty("items").EnumerateArray()
         |> Seq.exists (fun row ->
             row.GetProperty("reminder").GetProperty("action").GetString() = "=2+3"))
        "JSON preserves formula-looking action text exactly"

    let csv =
        invoke
            fixture
            environment
            [
                "reminder"
                "list"
                "--case-reference"
                reference
                "--limit"
                "50"
                "--format"
                "csv"
            ]
            Array.empty
            0

    Expect.equal csv.ExitCode 0 "Actual reminder CSV command succeeds"

    Expect.isTrue
        (Encoding.UTF8.GetString(csv.StandardOutput).Contains("'=2+3", StringComparison.Ordinal))
        "CSV neutralizes the formula without rewriting JSON or stored text"

    let compound =
        reminder
            "complete-and-plan-next"
            (expected first 1 @ [ "--action"; "Review response"; "--due"; "2027-12-31" ])

    let effects = compound.GetProperty("subject").GetProperty("effects")

    Expect.equal
        (effects.GetProperty("kind").GetString())
        "COMPLETED_AND_PLANNED"
        "Published CLI executes the one-operation bounded pair"

    let next =
        effects.GetProperty("next").GetProperty("reminderId").GetString() |> nonNull

    Expect.equal
        next
        (compound.GetProperty("operationId").GetString() |> nonNull)
        "Replacement identity equals the accepted operation identity"

    reminder "cancel" (expected second 1) |> ignore
    reminder "reopen" (expected second 2 @ [ "--due"; "2027-12-30" ]) |> ignore

    reminder
        "update"
        (expected second 3 @ [ "--action"; "Review settlement"; "--due"; "2027-12-29" ])
    |> ignore

    reminder "complete" (expected second 4) |> ignore

    let terminal =
        verb fixture environment [ "reminder"; "get"; reference; "--reminder-id"; second ] 0
        |> require "SUCCEEDED"

    Expect.equal
        (terminal.GetProperty("item").GetProperty("reminder").GetProperty("state").GetString())
        "COMPLETED"
        "ReadCase permits current terminal records without historical payload access"

    let completion =
        [
            "reminder"
            "complete"
            reference
            "--operation-id"
            id ()
            "--format"
            "text"
        ]
        @ expected next 1

    let last = invoke fixture environment completion Array.empty 0
    let receipt = Encoding.UTF8.GetString last.StandardOutput
    Expect.stringContains receipt "Reminder completed" "The receipt identifies the recorded change"

    Expect.isFalse
        (receipt.Contains("No pending reminders for this case.", StringComparison.Ordinal))
        "The default receipt omits the current case view"

    let details =
        invoke fixture environment (completion @ [ "--details" ]) Array.empty 0

    let refreshed = Encoding.UTF8.GetString details.StandardOutput

    let currentCoverage =
        Regex.IsMatch(refreshed, @"\bNo pending reminder\b")
        && refreshed.Contains("No pending reminders for this case.", StringComparison.Ordinal)

    if not currentCoverage then
        FixtureFiles.write fixture.Directory "last-completion-human.stdout" details.StandardOutput
        |> ignore

    Expect.isTrue
        currentCoverage
        "Detailed output refreshes core attention and the empty next-reminders section after completion"

    let afterWork = current ()

    Expect.equal
        (afterWork.GetProperty("revision").GetInt64())
        1L
        "All reminder edits preserve financial fact revision"

    Expect.equal
        (afterWork.GetProperty("work").GetProperty("revision").GetInt64())
        1L
        "Reminder edits preserve work revision"

    Expect.equal
        (afterWork.GetProperty("work").GetProperty("pendingReminders").GetInt64())
        0L
        "Terminal reminders do not provide coverage"

    Expect.isTrue
        (afterWork.GetProperty("work").GetProperty("needsNextReminder").GetBoolean())
        "Core still identifies the actionable case's missing plan"

    Expect.isTrue
        (afterWork.GetProperty("attention").EnumerateArray()
         |> Seq.exists (fun value -> value.GetString() = "NO_PENDING_REMINDER"))
        "The refreshed attention comes from the core current view"

    fact "amend-registration" 1 [ "--policy-number"; "CLI selected fact" ] |> ignore

    fact
        "decide"
        2
        [
            "--payment-decision-date"
            "2026-09-03"
            "--payable-amount"
            "20"
            "--payable-currency"
            "EUR"
        ]
    |> ignore

    fact
        "record-payment"
        3
        [
            "--payment-date"
            "2026-09-04"
            "--paid-amount"
            "20"
            "--paid-currency"
            "EUR"
        ]
    |> ignore

    fact
        "correct"
        4
        [

            "--payable-amount"
            "21"
            "--payable-currency"
            "EUR"
        ]
    |> ignore

    let paidDescription = "Paid context\nReconciled 😀"

    fact
        "correct"
        5
        [

            "--incident-description"
            paidDescription

        ]
    |> ignore

    let paid = current ()
    let fields = paid.GetProperty("state").GetProperty("fields")

    Expect.equal
        (paid.GetProperty("revision").GetInt64())
        6L
        "Only the five financial/narrative edits advance fact revision"

    Expect.equal
        (fields.GetProperty("registration").GetProperty("policyNumber").GetString())
        "CLI selected fact"
        "Selected fact changes"

    Expect.equal
        (fields.GetProperty("registration").GetProperty("insurerClaimReference").GetString())
        "CLI work insurer"
        "Omitted fact survives"

    Expect.equal
        (paid.GetProperty("latestPayments").EnumerateArray()
         |> Seq.exactlyOne
         |> fun entry -> entry.GetProperty("paymentDate").GetString())
        "2026-09-04"
        "Description-only correction preserves the payment entry"

    Expect.equal
        (fields
            .GetProperty("finance")
            .GetProperty("decision")
            .GetProperty("payableAmount")
            .GetString())
        "21"
        "Complete money assertion is preserved"

    Expect.equal
        (fields.GetProperty("registration").GetProperty("incidentDescription").GetString())
        paidDescription
        "Paid description correction preserves exact paragraphs"

    let get =
        frame
            "case.get"
            {|
                target =
                    {|
                        kind = "REFERENCE"
                        caseReference = reference
                    |}
            |}

    let ndjson =
        invoke fixture environment [ "batch" ] (Array.concat [ get; [| 10uy |]; get; [| 10uy |] ]) 0

    Expect.equal ndjson.ExitCode 0 "Actual NDJSON session succeeds"

    let rows =
        Encoding.UTF8
            .GetString(ndjson.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)

    Expect.hasLength rows 2 "Attention information never corrupts machine output"

    for row in rows do
        use document = JsonDocument.Parse row

        Expect.equal
            (document.RootElement
                .GetProperty("result")
                .GetProperty("outcome")
                .GetProperty("data")
                .GetProperty("state")
                .GetProperty("fields")
                .GetProperty("registration")
                .GetProperty("incidentDescription")
                .GetString())
            paidDescription
            "Each machine frame decodes the exact LF value"

    reminder "reopen" (expected first 2 @ [ "--due"; "2027-12-31" ]) |> ignore
    fact "close" 6 [ "--outcome"; "settled" ] |> ignore
    work 1 [ "--handling-summary"; "Closed handling context" ] |> ignore
    reminder "complete" (expected first 3) |> ignore
    fact "reopen" 7 [ "--reason"; "New synthetic evidence" ] |> ignore
    let final = current ()

    Expect.equal
        (final.GetProperty("work").GetProperty("revision").GetInt64())
        2L
        "Closed-case summary edit owns its work revision"

    Expect.equal
        (final.GetProperty("work").GetProperty("summary").GetString())
        "Closed handling context"
        "Financial lifecycle edits never overwrite work"

    Expect.isTrue
        (final.GetProperty("work").GetProperty("needsNextReminder").GetBoolean())
        "Reopening reevaluates missing-plan attention without a fake reminder"

    Expect.isTrue
        (final.GetProperty("mine").GetBoolean())
        "Responsibility remains factual and current"

    // Current timing is an observation of the installation date, not the CLI clock.
    let businessDate =
        queue.GetProperty("basis").GetProperty("businessDate").GetString()
        |> nonNull
        |> DateOnly.Parse

    let timed =
        [ "OVERDUE", "Overdue", -1; "TODAY", "Today", 0; "UPCOMING", "Upcoming", 1 ]
        |> List.map (fun (timing, label, offset) ->
            let due = businessDate.AddDays(offset).ToString("yyyy-MM-dd")

            let identity =
                reminder "create" [ "--action"; "Timing " + timing; "--due"; due ] |> reminderId

            identity, timing, label, due)

    let localizedText language arguments =
        let result =
            invoke
                fixture
                environment
                (arguments @ [ "--format"; "text"; "--language"; language; "--details" ])
                Array.empty
                0

        Expect.equal result.ExitCode 0 "Published human reminder read succeeds"
        Expect.equal result.StandardError.Length 0 "Human reminder reads leave stderr empty"
        Encoding.UTF8.GetString result.StandardOutput

    let text = localizedText "en"

    let getArguments identity =
        [ "reminder"; "get"; reference; "--reminder-id"; identity ]

    let listArguments =
        [ "reminder"; "list"; "--case-reference"; reference; "--limit"; "50" ]

    let assertCurrent active =
        let listed =
            verb fixture environment (listArguments @ [ "--include-inactive"; "true" ]) 0
            |> require "SUCCEEDED"

        let listText = text (listArguments @ [ "--include-inactive"; "true" ])

        for identity, timing, label, due in timed do
            let arguments = getArguments identity
            let read = verb fixture environment arguments 0 |> require "SUCCEEDED"
            let current = read.GetProperty("item")

            let row =
                listed.GetProperty("items").EnumerateArray()
                |> Seq.find (fun value ->
                    value.GetProperty("reminder").GetProperty("reminderId").GetString() = identity)

            for value in [ current; row ] do
                Expect.equal
                    (value.GetProperty("active").GetBoolean())
                    active
                    "Actual current parent activity"

                Expect.equal
                    (value.GetProperty("reminder").GetProperty("state").GetString())
                    "PENDING"
                    "Lifecycle never fabricates completion"

                Expect.equal
                    (value.GetProperty("reminder").GetProperty("dueDate").GetString())
                    due
                    "Retained due date survives parent lifecycle changes"

                if active then
                    Expect.equal
                        (value.GetProperty("timing").GetString())
                        timing
                        "Exact server timing survives published JSON output"
                else
                    Expect.equal
                        (value.GetProperty("timing").ValueKind)
                        JsonValueKind.Null
                        "Dormant dates are not actionable timing"

            for rendered in [ text arguments; listText ] do
                Expect.equal
                    (rendered.Contains("Inactive work", StringComparison.Ordinal))
                    (not active)
                    "Published single and page distinguish inactive work"

                if active then
                    Expect.stringContains
                        rendered
                        label
                        "Published human output shows server timing"
                else
                    for suppressed in [ "Overdue"; "Today"; "Upcoming" ] do
                        Expect.isFalse
                            (rendered.Contains(suppressed, StringComparison.Ordinal))
                            "Inactive work has no actionable timing label"

                let displayedDue =
                    DateOnly
                        .ParseExact(due, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                        .ToString("d MMM yyyy", CultureInfo.GetCultureInfo "en")

                Expect.stringContains
                    rendered
                    displayedDue
                    "Human output preserves the retained date in the declared human format"

                Expect.stringContains
                    rendered
                    (read.GetProperty("basis").GetProperty("timeZone").GetString() |> nonNull)
                    "Human output states installation date basis"

        for language, inactive, labels in
            [
                "lv", "Neaktīvs darbs", [ "Termiņš nokavēts"; "Šodien"; "Gaidāms" ]
                "ar", "عمل غير نشط", [ "متأخر"; "اليوم"; "قادم" ]
            ] do
            let firstIdentity, _, _, _ = List.head timed
            let single = localizedText language (getArguments firstIdentity)
            let page = localizedText language (listArguments @ [ "--include-inactive"; "true" ])

            for rendered in [ single; page ] do
                Expect.equal
                    (rendered.Contains inactive)
                    (not active)
                    "Published localized single and page distinguish inactive work"

                if not active then
                    for label in labels do
                        Expect.isFalse
                            (rendered.Contains label)
                            "Dormant localized output has no actionable timing"

            if active then
                Expect.stringContains single (List.head labels) "Published localized single timing"

                for label in labels do
                    Expect.stringContains page label "Published localized page timing"

        let terminal =
            verb fixture environment (getArguments second) 0 |> require "SUCCEEDED"

        Expect.equal
            (terminal.GetProperty("item").GetProperty("timing").ValueKind)
            JsonValueKind.Null
            "Terminal reminder has no current timing"

    let todaySelection =
        [
            "--view"
            "due-today"
            "--next-reminder-timing"
            "overdue"
            "--text"
            reference
        ]

    let caseList =
        verb fixture environment ([ "case"; "list" ] @ todaySelection) 0
        |> require "SUCCEEDED"

    let dueToday = caseList.GetProperty("items").EnumerateArray() |> Seq.exactlyOne

    Expect.equal
        (dueToday.GetProperty("caseReference").GetString())
        reference
        "Due today retains a case with older pending work"

    Expect.equal
        (dueToday.GetProperty("nextReminder").GetProperty("timing").GetString())
        "OVERDUE"
        "The same case has overdue next reminder timing"

    Expect.stringContains
        (text ([ "case"; "list" ] @ todaySelection))
        reference
        "Human case list uses the same selection"

    let caseCsv =
        invoke
            fixture
            environment
            ([ "case"; "list"; "--format"; "csv" ] @ todaySelection)
            Array.empty
            0

    let csv = Encoding.UTF8.GetString caseCsv.StandardOutput
    Expect.stringContains csv "nextReminder.timing" "The published CSV names the classification"
    Expect.stringContains csv reference "Published CLI CSV keeps the overlapping case"

    assertCurrent true
    fact "close" 8 [ "--outcome"; "other" ] |> ignore
    assertCurrent false

    let activeOnly = verb fixture environment listArguments 0 |> require "SUCCEEDED"

    Expect.equal
        (activeOnly.GetProperty("items").GetArrayLength())
        0
        "Inactive parents require explicit list inclusion"

    verb
        fixture
        (interactiveEnvironment fixture "synthetic-steward" "valid")
        [
            "case"
            "void"
            reference
            "--operation-id"
            id ()
            "--expected-revision"
            "9"
            "--reason"
            "Synthetic timing qualification"
        ]
        0
    |> require "ACCEPTED"
    |> ignore

    assertCurrent false

let partyConflict =
    testCaseTask "published CLI party conflict renders the selected winning revision" (fun () ->
        task {
            use fixture = new PublishedFixture.Fixture()
            do! fixture.Start()
            do! ClaimGrind.TestSupport.IdentityRealm.waitForFreshProviderProof ()
            let environment = interactiveEnvironment fixture "synthetic-owner" "valid"
            let opened = verb fixture environment [ "case"; "open" ] 0 |> require "ACCEPTED"

            let reference =
                opened.GetProperty("subject").GetProperty("caseReference").GetString()
                |> nonNull

            let added =
                verb
                    fixture
                    environment
                    [
                        "party"
                        "add"
                        reference
                        "--party-role"
                        "claimant"
                        "--party-name"
                        "Synthetic party at revision one"
                    ]
                    0
                |> require "ACCEPTED"

            let party =
                added.GetProperty("subject").GetProperty("partyId").GetString() |> nonNull

            let winner = id ()

            let updateArguments operation name =
                [
                    "party"
                    "update"
                    reference
                    "--party-id"
                    party
                    "--expected-party-revision"
                    "1"
                    "--operation-id"
                    operation
                    "--party-name"
                    name
                ]

            let winningName = "Synthetic winning party edit"

            verb fixture environment (updateArguments winner winningName) 0
            |> require "ACCEPTED"
            |> ignore

            let stale = id ()
            let arguments = updateArguments stale "Synthetic refused party edit"
            let refused = verb fixture environment arguments 2 |> require "REJECTED"

            Expect.equal
                (refused.GetProperty("actualRevision").GetInt64())
                2L
                "The selected party owns the actual revision"

            let changes = refused.GetProperty("changes")

            Expect.equal
                (changes.GetProperty("kind").GetString())
                "PAGE"
                "Authorized conflict history is readable"

            let entry =
                changes.GetProperty("page").GetProperty("entries").EnumerateArray()
                |> Seq.exactlyOne

            Expect.equal
                (entry.GetProperty("operationId").GetString())
                winner
                "The winning operation is in the range"

            let rendered =
                invoke
                    fixture
                    environment
                    (arguments @ [ "--format"; "text"; "--language"; "en"; "--details" ])
                    Array.empty
                    2

            let output =
                Encoding.UTF8.GetString rendered.StandardOutput
                + Encoding.UTF8.GetString rendered.StandardError

            Expect.stringContains
                output
                "Version: 2"
                "Native text presents the actual revision from the HUMAN reply"

            Expect.stringContains
                output
                winningName
                "Native text presents the authorized winning edit"

            Expect.isFalse
                (output.Contains("Synthetic refused party edit", StringComparison.Ordinal))
                "History does not contain the refused change"

            setup fixture

            let automationArguments =
                updateArguments (id ()) "Synthetic refused automation edit"

            let automationConflict =
                verb fixture fixture.Environment automationArguments 2 |> require "REJECTED"

            Expect.equal
                (automationConflict.GetProperty("actualRevision").GetInt64())
                2L
                "Automation JSON reports the same reviewed record revision"

            for details in [ []; [ "--details" ] ] do
                let reply =
                    invoke
                        fixture
                        fixture.Environment
                        (automationArguments @ [ "--format"; "text"; "--language"; "en" ] @ details)
                        Array.empty
                        2

                let text =
                    Encoding.UTF8.GetString reply.StandardOutput
                    + Encoding.UTF8.GetString reply.StandardError

                Expect.equal reply.ExitCode 2 "Automation conflict exits as a rejection"

                Expect.stringContains
                    text
                    "Version: 2"
                    "Automation text shows the current revision"

                if not details.IsEmpty then
                    Expect.stringContains
                        text
                        winningName
                        "Automation details show the winning edit"

            fixture.Complete()
        })
