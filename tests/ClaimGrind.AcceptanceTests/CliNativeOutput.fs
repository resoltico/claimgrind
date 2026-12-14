module internal ClaimGrind.AcceptanceTests.CliNativeOutput

open ClaimGrind.Cli

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json
open ClaimGrind.TestSupport
open CliCalls

let private run
    (fixture: PublishedFixture.Fixture)
    (environment: IReadOnlyDictionary<string, string>)
    command
    destination
    source
    : ProcessRunner.Result =
    let directory = Path.Combine(fixture.Directory, "native-output-" + id ())
    Directory.CreateDirectory directory |> ignore

    let result =
        ClaimGrind.TestSupport.OutputControls.run
            directory
            fixture.Cli
            command
            {
                Destination = destination
                Environment = environment
            }
            source

    {
        ExitCode = result.ExitCode
        StandardOutput = result.StandardOutput
        StandardError = result.StandardError
    }

let private authored (fixture: PublishedFixture.Fixture) =
    let request =
        JsonNode.Parse(File.ReadAllBytes(Path.Combine(fixture.Root, "examples/01-open.json")))
        |> nonNull

    let input = request["input"] |> nonNull
    let operation = id ()
    input["operationId"] <- JsonValue.Create operation

    let values = input["inputs"] |> nonNull
    values["field:policyNumber"] <- JsonValue.Create "Rīga مطالبة 😀"
    Encoding.UTF8.GetBytes(request.ToJsonString()), operation

/// Whether `text` shows `value` whole, with each non-empty continuation line starting at
/// the column of the value's first line. The fixture's labels are ASCII.
let private containsHanging (text: string) (value: string) =
    let lines = value.Split '\n'

    let rec from start =
        match text.IndexOf(lines[0], start, StringComparison.Ordinal) with
        | -1 -> false
        | found ->
            let indent = String(' ', found - (text.LastIndexOf('\n', max 0 (found - 1)) + 1))

            let expected =
                lines
                |> Array.mapi (fun index line ->
                    if index = 0 || line = "" then line else indent + line)
                |> String.concat "\n"

            String.CompareOrdinal(text, found, expected, 0, expected.Length) = 0
            || from (found + 1)

    from 0

let private head (fixture: PublishedFixture.Fixture) =
    let result = fixture.Administration [ "head" ]
    Expect.equal result.ExitCode 0 "Authoritative head is available"
    use document = JsonDocument.Parse result.StandardOutput
    document.RootElement.GetProperty("operationSequence").GetInt64()

let private accepted fixture caseId =
    let current =
        automation
            fixture
            "case.get"
            {|
                target = {| kind = "ID"; caseId = caseId |}
            |}
            0
        |> require "SUCCEEDED"

    Expect.equal (current.GetProperty("revision").GetInt64()) 1L "One accepted case revision"

    let history =
        automation
            fixture
            "case.timeline"
            {|
                target = {| kind = "ID"; caseId = caseId |}
                filter = "FACTS"
                limit = 50
            |}
            0
        |> require "SUCCEEDED"

    Expect.equal (history.GetProperty("items").GetArrayLength()) 1 "Exactly one accepted operation"

let private mutations fixture =
    let destinations =
        [ "broken"; "both" ] @ (if OperatingSystem.IsLinux() then [ "full" ] else [])

    for command in [ "call"; "batch" ] do
        for destination in destinations do
            let source, operation = authored fixture
            let later, laterId = authored fixture

            let input =
                if command = "batch" then
                    Array.concat [ source; [| 10uy |]; later; [| 10uy |] ]
                else
                    source

            let before = head fixture
            let result = run fixture fixture.Environment command destination input

            Expect.equal result.ExitCode 3 "Failed output after a confirmed reply is definite"

            if destination = "both" then
                Expect.isEmpty result.StandardError "No writable confirmation channel"
            else
                Expect.equal
                    (Encoding.UTF8.GetString result.StandardError)
                    $"Change recorded ({operation}).\n"
                    "The replacement notice carries the recorded ID without retry instructions"

            Expect.equal
                (head fixture)
                (before + 1L)
                "Output failure cannot dispatch a later session frame"

            accepted fixture operation

            if command = "batch" then
                automation
                    fixture
                    "case.get"
                    {|
                        target = {| kind = "ID"; caseId = laterId |}
                    |}
                    2
                |> require "REJECTED"
                |> ignore

    Expect.equal
        (fixture.Administration [ "verify" ]).ExitCode
        0
        "Ledger and projections independently reconstruct"

let private noMutation fixture =
    let before = head fixture

    for destination in [ "broken"; "both" ] do
        let result =
            run fixture fixture.Environment "call" destination (frame "context" {| |})

        Expect.equal result.ExitCode 3 "Closed stdout fails a published structured read"
        Expect.isEmpty result.StandardError "No misleading failure diagnostic"

    let missing = Dictionary<string, string>()
    let result = run fixture missing "call" "broken" (frame "context" {| |})

    Expect.equal
        result.ExitCode
        3
        "A closed stdout read fails without implying mutation uncertainty"

    for command in [ "help"; "version" ] do
        let result = run fixture missing command "broken" [||]
        Expect.equal result.ExitCode 3 "Closed output fails at the root command catcher"
        Expect.isEmpty result.StandardError "No before-dispatch diagnostic"

    Expect.isTrue
        ((run fixture missing "unsupported.synthetic" "stderr-broken" [||]).ExitCode <> 0)
        "Stderr failures remain observable"

    Expect.equal (head fixture) before "Read and discovery controls append nothing"

let private unicodeFrames fixture =
    let source, caseId = authored fixture
    CliCalls.run fixture fixture.Environment source 0 |> ignore

    let request =
        frame
            "case.get"
            {|
                target = {| kind = "ID"; caseId = caseId |}
            |}

    let result =
        CliCalls.invoke
            fixture
            fixture.Environment
            [ "batch" ]
            (Array.concat [ request; [| 10uy |]; request; [| 10uy |] ])
            0

    Expect.equal result.ExitCode 0 "Normal multiframe session succeeds"

    let rows =
        Encoding.UTF8
            .GetString(result.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)

    Expect.equal rows.Length 2 "One complete newline-delimited frame per read"

    let stableRead (text: string) =
        let frame = JsonNode.Parse(text) |> nonNull

        let basis =
            [ "result"; "outcome"; "data"; "work"; "basis" ]
            |> List.fold (fun (current: JsonNode) key -> current[key] |> nonNull) frame

        Expect.isTrue
            (basis.AsObject().Remove "observedAt")
            "Each read declares its own database observation"

        frame.ToJsonString()

    Expect.equal
        (stableRead rows[0])
        (stableRead rows[1])
        "Repeated frames preserve all Unicode facts across separate read observations"

    Expect.equal
        result.StandardOutput[result.StandardOutput.Length - 1]
        10uy
        "Final newline is retained"

    for row in rows do
        Expect.isOk
            (Frames.decode (Encoding.UTF8.GetBytes row))
            "Unicode machine bytes remain admitted"

let private humanActorData (fixture: PublishedFixture.Fixture) =
    let terminalText =
        "synthetic-\u001B[31m\r\n\t\b\u0085\u202Eالعربية\u200C\u200D-literal\\u{001B}"

    let operation = id ()
    let owner = interactiveEnvironment fixture "synthetic-owner" "valid"

    let subject = "synthetic-cli-safety-" + operation

    let registered =
        CliCalls.verb
            fixture
            owner
            [
                "people"
                "register"
                "--operation-id"
                operation
                "--principal-kind"
                "human"
                "--issuer"
                fixture.Issuer
                "--subject"
                subject
                "--name"
                "Safety"
            ]
            0
        |> require "ACCEPTED"

    let target = registered.GetProperty("subject").GetProperty "targetActor"

    Expect.equal
        (target.GetProperty("kind").GetString())
        "DISCLOSED"
        "Current owner receives the authorized target reference"

    let targetActor = target.GetProperty "actor"
    let actorId = targetActor.GetProperty("actorId").GetString() |> nonNull

    Expect.equal
        actorId
        operation
        "Registration keeps its deterministic operation-derived account identity"

    Expect.equal
        (targetActor.GetProperty("displayName").GetProperty("value").GetString())
        "Safety"
        "Authored profile owns the readable account name"

    let machine =
        CliCalls.verb fixture owner [ "people"; "grants"; actorId; "--limit"; "50" ] 0
        |> require "SUCCEEDED"

    let found = machine.GetProperty "actor"

    Expect.equal
        (found.GetProperty("actor").GetProperty("actorId").GetString())
        actorId
        "Technical disclosure is for the already-known registered identity"

    Expect.isTrue
        (found.GetProperty("principal").GetProperty("subject").GetString() = subject)
        "The real service and JSON CLI preserve the exact principal identity"

    let listEnvironment = Dictionary<string, string>(owner)

    let list width =
        listEnvironment["COLUMNS"] <- width

        invoke
            fixture
            listEnvironment
            [
                "people"
                "list"
                "--limit"
                "50"
                "--format"
                "text"
                "--language"
                "en"
                "--display-locale"
                "en-GB"
            ]
            Array.empty
            0
        |> _.StandardOutput
        |> Encoding.UTF8.GetString

    let table = list "4096"
    let rows = table.Split '\n'

    let nameFirst =
        rows
        |> Array.exists (fun line -> line.StartsWith("Safety  ", StringComparison.Ordinal))

    let identityFirst =
        rows
        |> Array.exists (fun line ->
            line.StartsWith("synthetic-", StringComparison.Ordinal)
            || line.StartsWith(actorId, StringComparison.Ordinal))

    if not nameFirst || identityFirst then
        FixtureFiles.write
            fixture.Directory
            "account-primary-name.stdout"
            (Encoding.UTF8.GetBytes table)
        |> ignore

    Expect.isTrue nameFirst "A wide table identifies the account by the exact authored name"
    Expect.isFalse identityFirst "Technical principal and account IDs stay out of the table"

    let recordText = list "40"
    let records = recordText.Split '\n'

    Expect.isTrue
        (records |> Array.pairwise |> Array.exists ((=) ("Name", "  Safety")))
        "A narrow record gives the exact authored name under its label"

    // Generic rendering consumes the supplied HUMAN screen, not principal facts from DATA.
    fixture.TransformNextReply(
        "/api/people.grants",
        fun bytes ->
            let root = JsonNode.Parse(bytes: byte array) |> nonNull

            ((root["outcome"] |> nonNull)["document"] |> nonNull)["screen"] <-
                JsonSerializer.SerializeToNode
                    {|
                        regions =
                            [|
                                {|
                                    role = "DETAILS"
                                    titleId = "label.technicalDetails"
                                    content =
                                        {|
                                            kind = "ENTRIES"
                                            entries =
                                                [|
                                                    {|
                                                        key = "technical-subject"
                                                        labelId = "field.principal.subject.label"
                                                        prominence = "DETAIL"
                                                        value =
                                                            {|
                                                                kind = "IDENTIFIER"
                                                                value = terminalText
                                                            |}
                                                    |}
                                                |]
                                        |}
                                |}
                            |]
                    |}

            Encoding.UTF8.GetBytes(root.ToJsonString())
    )

    let rendered =
        CliCalls.invoke
            fixture
            owner
            [
                "people"
                "grants"
                actorId
                "--limit"
                "50"
                "--format"
                "text"
                "--details"
            ]
            Array.empty
            0

    Expect.equal rendered.ExitCode 0 "The current HUMAN document is admitted and rendered"
    let text = Encoding.UTF8.GetString rendered.StandardOutput

    let row =
        text.Split('\n')
        |> Array.find (fun line -> line.Contains("synthetic-", StringComparison.Ordinal))

    for control in [ '\u001B'; '\r'; '\t'; '\b'; '\u0085'; '\u202E' ] do
        Expect.isFalse
            (table.Contains control || recordText.Contains control || text.Contains control)
            "Neither human table nor technical card emits untrusted terminal instructions"

    Expect.isTrue
        (row.Contains(
            "\\u{001B}[31m\\u{000D}\\u{000A}\\u{0009}\\u{0008}\\u{0085}\\u{202E}",
            StringComparison.Ordinal
        ))
        "Independent visible terminal escape profile"

    Expect.isTrue
        (row.Contains("العربية\u200C\u200D", StringComparison.Ordinal))
        "Arabic and joining characters remain readable"

    Expect.isTrue
        (row.Contains("literal\\\\u{001B}", StringComparison.Ordinal))
        "Literal escape-like strings remain distinguishable"

let private tableLayout (fixture: PublishedFixture.Fixture) =
    let policy = "TextPolicy-" + (id ()).Substring(24)
    let insurer = "TextInsurer-4685"
    let reminder = "Call claimant"
    let environment = interactiveEnvironment fixture "synthetic-owner" "valid"

    let execute input =
        CliCalls.run fixture environment (frame "operation.execute" input) 0
        |> require "ACCEPTED"

    let opened =
        execute
            {|
                operationId = id ()
                task = "case.open"
                binding =
                    {|
                        kind = "CASE"
                        expectedRevision = 0
                    |}
                inputs =
                    dict
                        [
                            "field:policyNumber", policy
                            "field:insurerClaimReference", insurer
                            "field:claimedAmount", "1234.56"
                            "field:claimedCurrency", "EUR"
                        ]
            |}

    let reference =
        opened.GetProperty("subject").GetProperty("caseReference").GetString()

    execute
        {|
            operationId = id ()
            task = "reminder.create"
            binding =
                {|
                    kind = "REMINDER"
                    target =
                        {|
                            kind = "REFERENCE"
                            caseReference = reference
                        |}
                |}
            inputs =
                dict [ "input:reminderAction", reminder; "input:reminderDueDate", "2026-03-19" ]
        |}
    |> ignore

    environment["NO_COLOR"] <- "1"

    let output command =
        invoke
            fixture
            environment
            [
                "case"
                command
                "--text"
                policy
                "--format"
                "text"
                "--language"
                "en"
                "--display-locale"
                "en-GB"
            ]
            Array.empty
            0
        |> _.StandardOutput
        |> Encoding.UTF8.GetString

    let absent (text: string) (value: string) =
        not (text.Contains(value, StringComparison.Ordinal))

    let reportLabels =
        [
            "Currency"
            "Claimed amount"
            "Cases with a claimed amount"
            "Payable amount"
            "Cases with a payable amount"
            "Net paid"
            "Cases with payments"
        ]

    let caseLabels =
        [
            "Case reference"
            "Overview"
            "Claimants"
            "Policy number and insurer claim reference"
            "Claimed amount"
            "Responsible person"
            "Next reminder"
        ]

    // In this English ASCII fixture the first header line identifies where each column
    // starts. A column extends to the next column's start, because a later header line
    // can be wider than the first. Reconstruct the ordered labels independently of the
    // table planner.
    let displayedLabels (expected: string list) (firstRow: string) (text: string) =
        let lines = text.Split '\n' |> Array.map _.TrimEnd()

        match
            lines
            |> Array.tryFindIndex (fun line ->
                line.StartsWith(expected.Head, StringComparison.Ordinal))
        with
        | None -> false, []
        | Some index when lines[index] = expected.Head ->
            false, (lines |> Array.filter (fun line -> List.contains line expected) |> Array.toList)
        | Some index ->
            let header = lines[index]
            let compact = header.Contains '|'

            let boundaries =
                Regex.Matches(header, if compact then @"\|" else @" {2,}(?=\S)") |> Seq.toList

            let starts = 0 :: List.map (fun (gap: Match) -> gap.Index + gap.Length) boundaries

            let ends =
                (boundaries
                 |> List.map (fun gap -> if compact then gap.Index else gap.Index + gap.Length))
                @ [ Int32.MaxValue ]

            let headingLines =
                lines[index..]
                |> Array.takeWhile (fun line ->
                    not (line.StartsWith(firstRow, StringComparison.Ordinal)))

            let columns =
                List.map2
                    (fun left right ->
                        headingLines
                        |> Array.choose (fun line ->
                            if left >= line.Length then
                                None
                            else
                                let part = line[left .. min line.Length right - 1].Trim()
                                if part = "" then None else Some part)
                        |> Array.toList)
                    starts
                    ends

            true, List.map (String.concat " ") columns

    let reminderIn text =
        if absent text reminder then
            // The compact grid can wrap the action across continuation lines of its column.
            text.Split '\n'
            |> Array.skipWhile (fun line ->
                not (line.StartsWith(nonNull reference, StringComparison.Ordinal)))
            |> Array.takeWhile (fun line -> line.Contains '|')
            |> Array.map (fun line -> line.Split '|' |> Array.last |> _.Trim())
            |> String.concat " "
            |> fun cell -> not (absent cell reminder)
        else
            true

    let issues =
        [
            for width in [ "20"; "60"; "100"; "220"; "redirected" ] do
                if width = "redirected" then
                    environment.Remove "COLUMNS" |> ignore
                else
                    environment["COLUMNS"] <- width

                let report = output "summary"
                let cases = output "list"

                let reportTable, labels = displayedLabels reportLabels "EUR" report

                if (width = "20" && reportTable) || (width = "220" && not reportTable) then
                    $"Summary at {width} uses the wrong layout."

                if labels <> reportLabels then
                    $"Summary at {width} displays {labels} instead of the full set of labels."

                let caseTable, labels = displayedLabels caseLabels (nonNull reference) cases

                if (width = "20" && caseTable) || (width = "220" && not caseTable) then
                    $"Cases at {width} uses the wrong layout."

                if labels <> caseLabels then
                    $"Cases at {width} displays {labels} instead of the full set of labels."

                if report.Contains '…' || cases.Contains '…' then
                    $"Output at {width} contains a clipping ellipsis."

                if not (reminderIn cases) then
                    $"Cases at {width} omits {reminder}."

                for value in [ policy; insurer; "19 Mar 2026" ] do
                    if absent cases value then
                        $"Cases at {width} omits {value}."

                let lines = cases.Split('\n') |> Array.map _.Trim()

                if
                    Array.contains "Insurer claim reference" lines
                    || Array.contains "Due date" lines
                    || Array.contains "Action" lines
                then
                    $"Cases at {width} labels joined values separately."

                if report.Contains(char 27) || cases.Contains(char 27) then
                    $"Redirected output at {width} contains ANSI styling."
        ]

    Expect.equal
        issues
        []
        "Every published text layout keeps secondary measures, complete labels and joined values"

let publishedTableLayout =
    testCaseAsync
        "published CLI summary and Cases retain all text columns"
        (async {
            do!
                task {
                    use fixture = new PublishedFixture.Fixture()
                    do! fixture.Start()
                    setup fixture
                    tableLayout fixture
                    fixture.Complete()
                }
                |> Async.AwaitTask
        })

let qualify fixture =
    let source, _ = authored fixture
    CliNarrativeOutput.qualify fixture source (fun () -> head fixture)
    humanActorData fixture
    mutations fixture
    noMutation fixture
    unicodeFrames fixture

let publishedOutput =
    let run () =
        task {
            use fixture = new PublishedFixture.Fixture()
            do! fixture.Start()
            setup fixture
            qualify fixture
            fixture.Complete()
        }

    testCaseAsync
        "published CLI output preserves supplied screens and terminal safety"
        (async { do! run () |> Async.AwaitTask })

let summaryCsv (fixture: PublishedFixture.Fixture) =
    let prefix = "CSVFIELD-" + (id ()).Substring(24)
    let reference index = prefix + "-" + string index
    let start = DateOnly(2018, 1, 1)

    let openReceived index received =
        automation
            fixture
            "operation.execute"
            {|
                operationId = id ()
                task = "case.open"
                binding =
                    {|
                        kind = "CASE"
                        expectedRevision = 0
                    |}
                inputs =
                    dict
                        [
                            "field:policyNumber", reference index
                            "field:receivedDate", received
                            "field:claimedAmount", "1"
                            "field:claimedCurrency", "EUR"
                        ]
            |}
            0
        |> require "ACCEPTED"

    let issued =
        [ 0..50 ]
        |> List.map (fun index ->
            let received =
                start
                    .AddMonths(index)
                    .ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture)

            let opened = openReceived index received

            opened.GetProperty("subject").GetProperty("caseReference").GetString()
            |> nonNull)

    let header =
        "group,casesInGroup,currency,claimed,claimedCases,payable,payableCases,netPaid,netPaidCases"

    let runSummary filter flags =
        let result =
            invoke
                fixture
                fixture.Environment
                ([ "case"; "summary"; "--format"; "csv"; "--text"; filter ] @ flags)
                Array.empty
                0

        Expect.equal result.ExitCode 0 "Published summary CSV succeeds"

        Expect.isFalse
            (Encoding.UTF8.GetString(result.StandardError).Contains("INTERNAL"))
            "No local dispatch failure"

        let rows =
            Encoding.UTF8
                .GetString(result.StandardOutput)
                .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)

        Expect.equal rows[0] header "One canonical CSV header"
        rows

    Expect.equal
        (runSummary (reference 50) [])
        [| header; "ALL_CASES,1,EUR,1,1,,,," |]
        "One healthy ungrouped row"

    Expect.equal
        (runSummary (reference 50) [ "--group-by"; "received-month" ])
        [| header; "2022-03,1,EUR,1,1,,,," |]
        "Grouped CSV matches the HTTP row independently"

    let page = runSummary prefix [ "--group-by"; "received-month" ]
    Expect.equal page.Length 52 "Bounded export includes the complete report"
    Expect.equal (Array.last page) "2022-03,1,EUR,1,1,,,," "The final report record"

    let all = runSummary prefix [ "--group-by"; "received-month"; "--all" ]
    Expect.equal all.Length 52 "The established paging option emits all 51 rows"
    Expect.equal all[1] "2018-01,1,EUR,1,1,,,," "The first HTTP-equivalent record"
    Expect.equal (Array.last all) "2022-03,1,EUR,1,1,,,," "The final HTTP-equivalent record"


    let environment = interactiveEnvironment fixture "synthetic-owner" "valid"

    for arguments, columnPrefix in
        [
            [ "case"; "list"; "--text"; List.last issued ],
            "caseId,caseReference,revision,workRevision,"
            [ "case"; "timeline"; List.last issued ],
            "caseReference,operationId,sequence,effectIndex,"
            [ "reminder"; "list"; "--case-reference"; List.last issued ],
            "caseId,caseReference,reminderId,revision,"
            [ "people"; "history" ], "operationId,sequence,effectIndex,operationHash,recordedAt,"
        ] do
        let result =
            invoke fixture environment (arguments @ [ "--format"; "csv" ]) Array.empty 0

        let selection = arguments |> List.take 2 |> String.concat " "
        Expect.equal result.ExitCode 0 (selection + " CSV exit status")
        let content = Encoding.UTF8.GetString result.StandardOutput

        Expect.isTrue
            (content.StartsWith(columnPrefix, StringComparison.Ordinal))
            (selection + " CSV uses its declared schema")

    let caseArgs =
        [ "case"; "list"; "--format"; "csv"; "--order"; "received"; "--text"; prefix ]

    let references (result: ProcessRunner.Result) =
        Encoding.UTF8
            .GetString(result.StandardOutput)
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
        |> Array.skip 1
        |> Array.map (fun row -> row.Split(',')[1])
        |> Array.toList

    let mutable inserted = ""

    fixture.TransformNextReply(
        ExportTransport.path,
        fun first ->
            let opened = openReceived -1 "2017-12-01"

            inserted <-
                opened.GetProperty("subject").GetProperty("caseReference").GetString()
                |> nonNull

            first
    )

    let incomplete = invoke fixture environment (caseArgs @ [ "--all" ]) Array.empty 2
    Expect.equal incomplete.ExitCode 2 "An insertion before the cursor refuses the final page"

    Expect.equal
        (references incomplete)
        (List.take 50 issued)
        "Only the authenticated first page is published"

    let errors = Encoding.UTF8.GetString incomplete.StandardError

    Expect.stringContains
        errors
        "The CSV export ended before all rows were delivered."
        "Incomplete diagnostic"

    Expect.stringContains
        errors
        "The results changed. Start again from the first page."
        "Restart diagnostic"

    let fresh = invoke fixture environment (caseArgs @ [ "--all" ]) Array.empty 0

    Expect.equal
        (references fresh)
        (inserted :: issued)
        "A fresh CLI traversal includes the insertion first"

    let data =
        automation fixture "case.list" {| text = inserted; limit = 10 |} 0
        |> require "SUCCEEDED"

    let selected = data.GetProperty("items").EnumerateArray() |> Seq.exactlyOne

    Expect.equal
        (selected.GetProperty("caseReference").GetString())
        inserted
        "CLI JSON agrees with CSV"

    let text =
        invoke
            fixture
            environment
            [ "case"; "list"; "--text"; inserted; "--format"; "text" ]
            Array.empty
            0

    Expect.stringContains
        (Encoding.UTF8.GetString text.StandardOutput)
        inserted
        "CLI text agrees with CSV"

    let invalid =
        invoke fixture environment (caseArgs @ [ "--consistent-snapshot"; "true" ]) Array.empty 64

    Expect.equal invalid.ExitCode 64 "CSV rejects the JSON snapshot option at admission"
    Expect.isEmpty invalid.StandardOutput "An inadmissible command publishes no CSV"

    let serviceActor =
        selectedActorId
            fixture
            {|
                kind = "SERVICE"
                issuer = fixture.Issuer
                subject = "service"
            |}

    let disable =
        frame
            "operation.execute"
            {|
                operationId = id ()
                task = "people.disable"
                binding =
                    {|
                        kind = "PEOPLE"
                        actorId = serviceActor
                        expectedRevision = reviewedActorRevision fixture serviceActor
                    |}
                inputs = dict []
            |}

    // Permit the first page to finish, then remove the reader's authority before continuation.
    fixture.TransformNextReply(
        ExportTransport.path,
        fun first ->
            CliCalls.run fixture environment disable 0 |> require "ACCEPTED" |> ignore
            first
    )

    let interrupted =
        invoke
            fixture
            fixture.Environment
            [
                "case"
                "summary"
                "--format"
                "csv"
                "--text"
                prefix
                "--group-by"
                "received-month"
                "--received-from"
                "2018-01-01"
                "--all"
            ]
            Array.empty
            2

    Expect.equal interrupted.ExitCode 2 "Authorization changed between the first and second pages"

    let delivered =
        Encoding.UTF8
            .GetString(interrupted.StandardOutput)
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)

    Expect.sequenceEqual
        delivered
        all[..50]
        "The first audited page remains complete with one header"

    Expect.stringContains
        (Encoding.UTF8.GetString interrupted.StandardError)
        "The CSV export ended before all rows were delivered."
        "Partial output is marked incomplete"

let publishedRelatedDirections =
    testCaseAsync
        "published CLI renders outgoing incoming and combined related directions"
        (async {
            let check () =
                task {
                    use fixture = new PublishedFixture.Fixture()
                    do! fixture.Start()
                    setup fixture
                    let prefix = "NATIVELINK-" + String.replicate 19 "R"

                    let openCase policy =
                        let operation = id ()

                        let receipt =
                            automation
                                fixture
                                "operation.execute"
                                {|
                                    operationId = operation
                                    task = "case.open"
                                    binding =
                                        {|
                                            kind = "CASE"
                                            expectedRevision = 0
                                        |}
                                    inputs = dict [ "field:policyNumber", policy ]
                                |}
                                0
                            |> require "ACCEPTED"

                        (receipt.GetProperty("subject").GetProperty("caseReference").GetString()
                         |> nonNull),
                        operation

                    let a, aId = openCase (prefix + "-A")
                    let b, bId = openCase (prefix + "-B")
                    let c, cId = openCase (prefix + "-C")
                    let hidden, hiddenId = openCase ("UNREADABLE-RELATED-" + (id ()).Substring(24))
                    let cases = [ a, aId; b, bId; c, cId; hidden, hiddenId ]

                    let owner = interactiveEnvironment fixture "synthetic-owner" "valid"

                    let link source target =
                        let request =
                            frame
                                "operation.execute"
                                {|
                                    operationId = id ()
                                    task = "link.add"
                                    binding =
                                        {|
                                            kind = "LINK"
                                            target =
                                                {|
                                                    kind = "REFERENCE"
                                                    caseReference = source
                                                |}
                                        |}
                                    inputs =
                                        dict
                                            [
                                                "input:relatedCase",
                                                {|
                                                    kind = "REFERENCE"
                                                    caseReference = target
                                                |}
                                            ]
                                |}

                        CliCalls.run fixture owner request 0 |> require "ACCEPTED" |> ignore


                    let read reference =
                        let result =
                            invoke
                                fixture
                                owner
                                [
                                    "case"
                                    "get"
                                    "--format"
                                    "text"
                                    "--language"
                                    "en"
                                    "--details"
                                    reference
                                ]
                                Array.empty
                                0

                        Expect.equal
                            result.ExitCode
                            0
                            "The published CLI admits this HUMAN response"

                        Encoding.UTF8.GetString result.StandardOutput

                    link a b
                    let outgoing = read a
                    Expect.stringContains outgoing "Links from this case" "Outgoing group heading"
                    Expect.stringContains outgoing b "Outgoing target is rendered"
                    let incoming = read b
                    Expect.stringContains incoming "Links to this case" "Incoming group heading"
                    Expect.stringContains incoming a "The incoming source is rendered"

                    Expect.isFalse
                        (incoming.Contains("Links from this case", StringComparison.Ordinal))
                        "Adding an available action does not invent an outgoing group"

                    link b c
                    let both = read b
                    Expect.stringContains both "Links from this case" "Outgoing heading remains"
                    Expect.stringContains both "Links to this case" "Incoming heading remains"
                    Expect.stringContains both c "New target is visible"
                    Expect.stringContains both a "Incoming source remains visible"

                    link b hidden
                    Expect.stringContains (read b) hidden "An owner can see the third related case"

                    let notes = [ "First Rīga\n原文 😀"; "Second العربية\n\nFinal exact line" ]

                    for note in notes do
                        frame
                            "operation.execute"
                            {|
                                operationId = id ()
                                task = "note.add"
                                binding =
                                    {|
                                        kind = "NOTE"
                                        target =
                                            {|
                                                kind = "REFERENCE"
                                                caseReference = b
                                            |}
                                    |}
                                inputs = dict [ "input:noteText", note ]
                            |}
                        |> fun command -> CliCalls.run fixture owner command 0
                        |> require "ACCEPTED"
                        |> ignore

                    let reader = principal fixture "HUMAN" IdentityRealm.readerSubject
                    let actorId = selectedActorId fixture reader
                    setGrant fixture reader "CASE_READER" false

                    for reference in [ a; b; c ] do
                        frame
                            "operation.execute"
                            {|
                                operationId = id ()
                                task = "people.grant"
                                binding =
                                    {|
                                        kind = "PEOPLE"
                                        actorId = actorId
                                        expectedRevision = reviewedActorRevision fixture actorId
                                    |}
                                inputs = caseGrantInputs "CASE_READER" reference
                            |}
                        |> fun command -> CliCalls.run fixture owner command 0
                        |> require "ACCEPTED"
                        |> ignore

                    let scoped = interactiveEnvironment fixture "synthetic-reader" "valid"

                    let readScoped args =
                        invoke fixture scoped args Array.empty 0

                    let data =
                        CliCalls.verb fixture scoped [ "case"; "notes"; b; "--all" ] 0
                        |> require "SUCCEEDED"

                    let canonical =
                        data.GetProperty("notes").GetProperty("items").EnumerateArray()
                        |> Seq.map (fun note -> note.GetProperty("text").GetString() |> nonNull)
                        |> Set.ofSeq

                    Expect.equal
                        canonical
                        (Set.ofList notes)
                        "DATA preserves both exact Unicode notes and line breaks"

                    let readCommand reference =
                        "claimgrind case get --case-id="
                        + (List.find (fst >> (=) reference) cases |> snd)

                    for width in [ "112"; "32" ] do
                        scoped["COLUMNS"] <- width

                        let rendered args =
                            (readScoped args).StandardOutput |> Encoding.UTF8.GetString

                        let detail = rendered [ "case"; "get"; b; "--format"; "text"; "--details" ]

                        let notePage =
                            rendered
                                [ "case"; "notes"; b; "--format"; "text"; "--all"; "--details" ]

                        for note in notes do
                            Expect.isTrue
                                (containsHanging detail note)
                                $"Case details contain the full note {note}:\n{detail}"

                            Expect.isTrue
                                (containsHanging notePage note)
                                $"Notes details contain the full note {note}:\n{notePage}"

                        let actionDetail =
                            rendered
                                [ "case"; "get"; b; "--format"; "text"; "--details"; "--actions" ]

                        let actionLines = actionDetail.Split('\n')

                        for reference in [ a; c ] do
                            let command = readCommand reference
                            let expected = command + " # " + reference

                            Expect.isFalse
                                (detail.Contains(command, StringComparison.Ordinal))
                                "The default text does not print extra commands"

                            Expect.equal
                                (actionLines |> Array.filter ((=) expected) |> Array.length)
                                1
                                "The exact read command names its related case once"

                        Expect.isFalse
                            (actionDetail.Contains(hidden, StringComparison.Ordinal))
                            "The unreadable reference is withheld"

                        Expect.isFalse
                            (actionDetail.Contains(readCommand hidden, StringComparison.Ordinal))
                            "The unreadable command is withheld"

                    fixture.Complete()
                }

            do! check () |> Async.AwaitTask
        })
