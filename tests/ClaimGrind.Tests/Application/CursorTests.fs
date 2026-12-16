module ClaimGrind.Tests.CursorTests

open ClaimGrind.RecordFormat
open ClaimGrind.Json

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.IO
open System.Text
open System.Text.Json
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport

let private text name (value: JsonElement) =
    value.GetProperty(name: string).GetString() |> nonNull

let private filter =
    { CaseListFilter.empty<CaseSearchText> with
        Order = Some CaseListOrder.Reference
    }

let private actor = Guid.Parse "a0000000-0000-4000-8000-000000000001"

let private token (json: string) =
    Convert
        .ToBase64String(Encoding.UTF8.GetBytes json)
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_')

let private actorNameCursorBudget () =
    let installation = Guid.Parse "90000000-0000-4000-8000-000000000001"
    let raw = String.replicate 200 "ﷺ"
    let query = DirectorySearchText.parse raw |> Result.defaultWith (string >> failtest)

    Expect.equal
        (DirectorySearchText.value query).Length
        3600
        "Legal compatibility expansion does not enlarge the public cursor"

    let actor = CaseFixtures.actorId (Guid.Parse "a0000000-0000-4000-8000-000000000050")
    let cursor = Cursors.encodeActors installation (Some query) None actor
    Expect.isLessThanOrEqual cursor.Length 512 "Existing cursor admission budget is unchanged"

    let padded =
        cursor.Replace('-', '+').Replace('_', '/')
        + String.replicate ((4 - cursor.Length % 4) % 4) "="

    use document = JsonDocument.Parse(Convert.FromBase64String padded)

    Expect.equal
        (document.RootElement.GetProperty("query").GetString())
        "7cf0aa204bd251be7ce11e791c411fdf37ff026b3dd3ed19cf641f3a98c8e261"
        "Independent query-only fingerprint pins normalized filter binding"

    Expect.equal
        (Cursors.decodeActors
            Paging.MaximumActorCursorCharacters
            installation
            (Some query)
            None
            cursor)
        (Ok actor)
        "Expanded query cursor remains usable"

    let different =
        DirectorySearchText.parse "other" |> Result.defaultWith (string >> failtest)

    Expect.equal
        (Cursors.decodeActors
            Paging.MaximumActorCursorCharacters
            installation
            (Some different)
            None
            cursor)
        (Error Refusal.InvalidCursor)
        "The same position cannot change its normalized filter"

    let bytes =
        Codec.encode
            Api.peopleList.Input
            {
                ActorListRequest.Role = None
                Text = Some raw
                AfterCursor = Some cursor
                Limit = 50
            }

    Expect.isLessThan
        bytes.Length
        65536
        "Worst legal expansion query plus bounded cursor fits the unchanged64KiB request gate"

[<Tests>]
let conflictRangeCursor =
    testCase
        "timeline conflict continuations retain entity range and fit the fixed cursor budget"
        (fun () ->
            let installation = Guid.Parse "90000000-0000-4000-8000-000000000001"
            let scope = String('a', 64)

            let range =
                {
                    Entity = ChangeEntity.Reminder(ReminderId.create actor |> Option.get)
                    ExpectedRevision = CaseFixtures.revision Revision.Maximum
                    ActualRevision = CaseFixtures.revision Revision.Maximum
                }

            let position =
                EffectPosition.create
                    (CaseFixtures.sequence 9007199254740991L)
                    (OperationStructure.MaximumEffects - 1)
                |> Option.get

            let encoded = Cursors.encodeTimeline installation scope (Some range) position

            Expect.isLessThanOrEqual
                encoded.Length
                Cursors.MaximumTokenCharacters
                "The longest entity range fits without increasing admission"

            Expect.equal
                (Cursors.decodeTimeline installation scope encoded)
                (Ok
                    {
                        BeforePosition = position
                        Range = Some range
                    })
                "The observed upper revision is retained exactly"

            Expect.equal
                (Cursors.decodeTimeline installation (String('b', 64)) encoded)
                (Error Refusal.InvalidCursor)
                "The continuation conveys no actor people"

            Expect.equal
                (Cursors.decodeTimeline (Guid.NewGuid()) scope encoded)
                (Error Refusal.InvalidCursor)
                "The installation binding remains strict")

let private examples action =
    use fixture =
        JsonDocument.Parse(
            File
                .ReadAllBytes(
                    Path.Combine(RepositoryRoot.find (), "tests/fixtures/cursor-examples.json")
                )
                .AsMemory()
        )

    action fixture.RootElement

let private accepted () =
    examples (fun fixture ->
        for sample in fixture.GetProperty("accepted").EnumerateArray() do
            let encoded = text "token" sample
            use json = JsonDocument.Parse(text "canonicalJson" sample)

            let position =
                json.RootElement.GetProperty(
                    if text "endpoint" sample = "case.timeline" then
                        "before"
                    else
                        "after"
                )

            let actual =
                match text "endpoint" sample with
                | "case.list" ->
                    let expected = CaseListPosition.Reference(text "reference" position)

                    Expect.equal
                        (Cursors.decodeCases
                            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                            filter
                            encoded)
                        (Ok expected)
                        "Independent case position"

                    Cursors.encodeCases
                        (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                        filter
                        expected
                | "case.timeline" ->
                    let expected =
                        {
                            BeforePosition =
                                EffectPosition.create
                                    (CaseFixtures.sequence (
                                        position.GetProperty("sequence").GetInt64()
                                    ))
                                    (position.GetProperty("effectIndex").GetInt32())
                                |> Option.get
                            Range = None
                        }

                    Expect.equal
                        (Cursors.decodeTimeline
                            (Guid.Parse "90000000-0000-4000-8000-000000000001")
                            (String('a', 64))
                            encoded)
                        (Ok expected)
                        "Independent timeline sequence and scope"

                    Cursors.encodeTimeline
                        (Guid.Parse "90000000-0000-4000-8000-000000000001")
                        (String('a', 64))
                        None
                        expected.BeforePosition
                | "people.list" ->
                    let expected = Guid.Parse(position.GetString() |> nonNull)

                    Expect.equal
                        (Cursors.decodeActors
                            Paging.MaximumActorCursorCharacters
                            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                            None
                            None
                            encoded)
                        (Ok(CaseFixtures.actorId (expected)))
                        "Independent actor position"

                    Cursors.encodeActors
                        (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                        None
                        None
                        (CaseFixtures.actorId (expected))
                | "people.grants" ->
                    let caseId = position.GetProperty "caseId"

                    let expected =
                        {
                            Role = Role.parse (text "role" position) |> Option.get
                            CaseId =
                                if caseId.ValueKind = JsonValueKind.Null then
                                    None
                                else
                                    Some(
                                        CaseFixtures.caseId (
                                            Guid.Parse(caseId.GetString() |> nonNull)
                                        )
                                    )
                        }

                    Expect.equal
                        (Cursors.decodeGrants
                            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                            (CaseFixtures.actorId (actor))
                            encoded)
                        (Ok expected)
                        "Independent grant position"

                    Cursors.encodeGrants
                        (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                        (CaseFixtures.actorId (actor))
                        expected
                | "people.history" ->
                    let target = json.RootElement.GetProperty "actor"

                    let actor =
                        if target.ValueKind = JsonValueKind.Null then
                            None
                        else
                            Some(CaseFixtures.actorId (Guid.Parse(target.GetString() |> nonNull)))

                    let expected =
                        EffectPosition.create
                            (CaseFixtures.sequence (position.GetProperty("sequence").GetInt64()))
                            (position.GetProperty("effectIndex").GetInt32())
                        |> Option.get

                    Expect.equal
                        (Cursors.decodePeopleHistory
                            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                            actor
                            encoded)
                        (Ok expected)
                        "Independent people-history position and target"

                    Cursors.encodePeopleHistory
                        (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                        actor
                        expected
                | _ -> failtest "Unknown fixture endpoint"

            Expect.equal actual encoded "Encoder reproduces committed owner bytes")

let private refused () =
    examples (fun fixture ->
        for sample in fixture.GetProperty("refused").EnumerateArray() do
            let name = text "name" sample
            let encoded = text "token" sample

            let decoded =
                if
                    name = "timeline cursor for another scope"
                    || name = "timeline sequence zero"
                    || name = "timeline scalar position"
                then
                    Cursors.decodeTimeline
                        (Guid.Parse "90000000-0000-4000-8000-000000000001")
                        (String(
                            (if name = "timeline cursor for another scope" then
                                 'b'
                             else
                                 'a'),
                            64
                        ))
                        encoded
                    |> Result.map string
                elif name = "people-history scalar position" then
                    Cursors.decodePeopleHistory
                        (Guid.Parse "90000000-0000-4000-8000-000000000001")
                        None
                        encoded
                    |> Result.map string
                else
                    Cursors.decodeCases
                        (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                        filter
                        encoded
                    |> Result.map CaseListPosition.reference

            Expect.equal decoded (Error Refusal.InvalidCursor) name)

let private boundaries () =
    for value in [ ""; "!"; "A"; String('A', Paging.MaximumCaseCursorCharacters + 1) ] do
        Expect.equal
            (Cursors.decodeCases
                (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                filter
                value)
            (Error Refusal.InvalidCursor)
            "Token bounds"

    let baseJson =
        examples (fun fixture ->
            fixture.GetProperty("accepted").EnumerateArray()
            |> Seq.find (fun row -> text "endpoint" row = "case.list")
            |> text "canonicalJson")

    for json in
        [
            baseJson.Replace("\"v\":1", "\"v\":1.0")
            baseJson.Replace("\"kind\":\"CASES\"", "\"kind\":\"CASES\",\"kind\":\"CASES\"")
            baseJson.Replace("CC-TGZB-ASN3-7WQW-9Y2R-10", "\\ud800")
        ] do
        Expect.notEqual json baseJson "Each rejection control actually changes the accepted token"

        Expect.equal
            (Cursors.decodeCases
                (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                filter
                (token json))
            (Error Refusal.InvalidCursor)
            "Strict canonical JSON"

    for role, caseId in
        [
            "UNKNOWN", "null"
            "OWNER", "\"00000000-0000-0000-0000-000000000000\""
            "CASE_READER", "\"A0000000-0000-4000-8000-000000000001\""
        ] do
        let raw =
            $"{{\"actor\":\"{actor:D}\",\"after\":{{\"caseId\":{caseId},\"role\":\"{role}\"}},\"installationId\":\"90000000-0000-4000-8000-000000000001\",\"kind\":\"GRANTS\",\"v\":1}}"

        Expect.equal
            (Cursors.decodeGrants
                (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                (CaseFixtures.actorId (actor))
                (token raw))
            (Error Refusal.InvalidCursor)
            "Admitted role and UUID only"

let private maximum () =
    let grant =
        Cursors.encodeGrants
            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
            (CaseFixtures.actorId (actor))
            { Role = Role.Owner; CaseId = None }

    Expect.equal
        (Cursors.decodeGrants
            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
            (CaseFixtures.actorId (Guid.NewGuid()))
            grant)
        (Error Refusal.InvalidCursor)
        "Actor binding"

let private worklistBinding () =
    let admitted input =
        CaseListFilter.admit input
        |> Result.defaultWith (fun _ -> failtest "Search fixture must admit")

    let selected =
        CaseListFilter.create [ Lifecycle.Active ] [] [ CaseProgress.Decided ] (Some "RĪGA") None
        |> admitted

    let position =
        CaseListPosition.Recent(
            DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero),
            "CC-6XBX-RTDQ-XE13-CG4W-91"
        )

    let encoded =
        Cursors.encodeCases
            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
            selected
            position

    Expect.equal
        (Cursors.decodeCases
            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
            selected
            encoded)
        (Ok position)
        "Recent timestamp and tie-break reference survive"

    for changed in
        [
            { selected with
                Lifecycles = [ Lifecycle.Voided ]
            }
            { selected with
                Statuses = [ CaseStatus.Closed ]
            }
            { selected with
                Progress = [ CaseProgress.Paid ]
            }
            { selected with Text = None }
            { selected with
                Assignment = Some CaseAssignment.AssignedToMe
            }
            { selected with
                View = Some CaseView.All
            }
            { selected with
                Order = Some CaseListOrder.Reference
            }
        ] do
        Expect.equal
            (Cursors.decodeCases
                (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                changed
                encoded)
            (Error Refusal.InvalidCursor)
            "Every filter and order binds the cursor"

    let compatibility =
        CaseListFilter.create [] [] [] (Some "¨") (Some CaseListOrder.Reference)
        |> admitted

    let cursor =
        Cursors.encodeCases
            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
            compatibility
            (CaseListPosition.Reference "CC-55KW-SSJ4-8HMS-G1BH-73")

    Expect.equal
        (Cursors.decodeCases
            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
            compatibility
            cursor)
        (Ok(CaseListPosition.Reference "CC-55KW-SSJ4-8HMS-G1BH-73"))
        "Normalized compatibility text is compared without re-admitting it as authored input"

let private recentPrecision () =
    let filter =
        { CaseListFilter.empty<CaseSearchText> with
            Order = Some CaseListOrder.Recent
        }

    let instant = DateTimeOffset(2026, 10, 28, 0, 0, 0, TimeSpan.Zero)
    let position = CaseListPosition.Recent(instant, "CC-55KW-SSJ4-8HMS-G1BH-73")

    Expect.equal
        (Cursors.decodeCases
            (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
            filter
            (Cursors.encodeCases
                (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                filter
                position))
        (Ok position)
        "Whole-microsecond instants remain valid"

    Expect.throwsT<ArgumentException>
        (fun () ->
            Cursors.encodeCases
                (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                filter
                (CaseListPosition.Recent(instant.AddTicks 1L, "CC-55KW-SSJ4-8HMS-G1BH-73"))
            |> ignore)
        "An encoder cannot produce an unsupported recorded instant"

    let raw =
        """{"after":{"changedAt":"2026-10-28T00:00:00.0000001+00:00","reference":"CC-55KW-SSJ4-8HMS-G1BH-73"},"filters":{"assignment":null,"lifecycle":[],"nextReminderTiming":null,"order":"RECENT","progress":[],"responsibleActor":null,"status":[],"text":null,"view":null},"installationId":"90000000-0000-4000-8000-000000000001","kind":"CASES","v":1}"""

    let decode raw =
        Cursors.decodeCases (Guid.Parse "90000000-0000-4000-8000-000000000001") filter (token raw)

    Expect.equal
        (decode (raw.Replace(".0000001+00:00", ".0000000+00:00")))
        (Ok position)
        "The same cursor with whole-microsecond precision is accepted"

    Expect.equal
        (decode raw)
        (Error Refusal.InvalidCursor)
        "A forged canonical cursor cannot introduce sub-microsecond keyset semantics"

let private accessRequestBinding () =
    let installation = Guid.Parse "90000000-0000-4000-8000-000000000001"
    let issuerPrefix = "https://issuer.example/"

    let issuer =
        issuerPrefix
        + String.replicate (PrincipalKey.MaximumIssuerCharacters - issuerPrefix.Length) "x"

    let principal =
        PrincipalKey.human issuer (String.replicate PrincipalKey.MaximumSignInIdCharacters "\"")
        |> Result.defaultWith (string >> failtest)

    let after =
        {
            AccessRequestPosition.LastSeen = DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero)
            PrincipalKey = PrincipalKey.naturalKey principal
        }

    let cursor = Cursors.encodeAccessRequests installation after

    Expect.isTrue (cursor.Length <= 512) "Even the longest principal uses a compact position"

    Expect.equal
        (Cursors.decodeAccessRequests
            Paging.MaximumAccessRequestCursorCharacters
            installation
            cursor)
        (Ok after)
        "The canonical principal key survives cursor encoding"

    Expect.equal
        (Cursors.decodeAccessRequests Paging.MaximumAccessRequestCursorCharacters Guid.Empty cursor)
        (Error Refusal.InvalidCursor)
        "Cursor cannot cross installations"

    Expect.equal
        (Cursors.decodeAccessRequests
            Paging.MaximumAccessRequestCursorCharacters
            installation
            (String.replicate (Paging.MaximumAccessRequestCursorCharacters + 1) "A"))
        (Error Refusal.InvalidCursor)
        "Oversized cursor is rejected before decoding"

    Expect.throwsT<ArgumentException>
        (fun () ->
            Cursors.encodeAccessRequests
                installation
                { after with
                    LastSeen = after.LastSeen.AddTicks 1L
                }
            |> ignore)
        "Encoder cannot manufacture unsupported sub-microsecond positions"

    let raw =
        $"""{{"installationId":"90000000-0000-4000-8000-000000000001","key":"{after.PrincipalKey}","kind":"ACCESS_REQUESTS","lastSeen":"2026-11-04T00:00:00.0000001+00:00","v":1}}"""

    Expect.equal
        (Cursors.decodeAccessRequests
            Paging.MaximumAccessRequestCursorCharacters
            installation
            (token raw))
        (Error Refusal.InvalidCursor)
        "Forged sub-microsecond positions are refused"

[<Tests>]
let tests =
    testList
        "plain canonical keysets"
        [
            testCase
                "name-search cursor fingerprints preserve existing admission budgets"
                actorNameCursorBudget
            testCase
                "access-request cursors preserve full bounded identity and database precision"
                accessRequestBinding
            testCase "worklist filters bind every cursor dimension" worklistBinding
            testCase "recent positions retain recorded-instant precision" recentPrecision
            testCase "owner accepted examples" accepted
            testCase "owner refused examples" refused
            testCase "strict token and value boundaries" boundaries
            testCase "maximum positions and target binding" maximum
        ]

[<Tests>]
let triageCursors =
    testCase "notification cursors retain null dates and people cursors reject zero" (fun () ->
        let selected =
            { CaseListFilter.empty<CaseSearchText> with
                Order = Some CaseListOrder.Received
                Assignment = Some CaseAssignment.AssignedToMe
            }

        for date in [ None; Some(CaseFixtures.date "2026-08-03") ] do
            let expected = CaseListPosition.Received(date, "CC-6XBX-RTDQ-XE13-CG4W-91")

            Expect.equal
                (Cursors.decodeCases
                    (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                    selected
                    (Cursors.encodeCases
                        (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                        selected
                        expected))
                (Ok expected)
                "Live and erased notification positions round trip"

        let zero =
            token
                """{"actor":null,"after":{"effectIndex":0,"sequence":0},"installationId":"90000000-0000-4000-8000-000000000001","kind":"PEOPLE_HISTORY"}"""

        Expect.equal
            (Cursors.decodePeopleHistory
                (System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                None
                zero)
            (Error Refusal.InvalidCursor)
            "An empty head is never a history continuation")

[<Tests>]
let installationBinding =
    testCase
        "every continuation refuses a different installation after a valid positive control"
        (fun () ->
            examples (fun fixture ->
                let foreign = Guid.Parse "90000000-0000-4000-8000-000000000099"

                for sample in fixture.GetProperty("accepted").EnumerateArray() do
                    let encoded = text "token" sample

                    let result =
                        match text "endpoint" sample with
                        | "case.list" ->
                            Cursors.decodeCases foreign filter encoded |> Result.map ignore
                        | "case.timeline" ->
                            Cursors.decodeTimeline foreign (String('a', 64)) encoded
                            |> Result.map ignore
                        | "people.list" ->
                            Cursors.decodeActors
                                Paging.MaximumActorCursorCharacters
                                foreign
                                None
                                None
                                encoded
                            |> Result.map ignore
                        | "people.grants" ->
                            Cursors.decodeGrants foreign (CaseFixtures.actorId actor) encoded
                            |> Result.map ignore
                        | "people.history" ->
                            use json = JsonDocument.Parse(text "canonicalJson" sample)
                            let target = json.RootElement.GetProperty("actor")

                            let id =
                                if target.ValueKind = JsonValueKind.Null then
                                    None
                                else
                                    Some(
                                        CaseFixtures.actorId (
                                            Guid.Parse(target.GetString() |> nonNull)
                                        )
                                    )

                            Cursors.decodePeopleHistory foreign id encoded |> Result.map ignore
                        | _ -> failtest "Unknown independent cursor fixture"

                    Expect.equal result (Error Refusal.InvalidCursor) "Installation-bound grammar"))

[<Tests>]
let durableCursor =
    testCase "reviewed durable cursor has exact bytes and reference meaning" (fun () ->
        use document =
            JsonDocument.Parse(
                File.ReadAllBytes(
                    Path.Combine(RepositoryRoot.find (), "tests/fixtures/durable-vectors.json")
                )
            )

        let vector = document.RootElement.GetProperty "cursor"
        let installation = Guid.Parse "90000000-0000-4000-8000-000000000001"
        let position = CaseListPosition.Reference "CC-TGZB-ASN3-7WQW-9Y2R-10"
        let expected = text "token" vector

        Expect.equal
            (Cursors.encodeCases installation filter position)
            expected
            "Reviewed canonical cursor bytes"

        Expect.equal
            (Cursors.decodeCases installation filter expected)
            (Ok position)
            "Reviewed reference position")

[<Tests>]
let reportCursor =
    testCase
        "report positions bind the requester installation grouping filter and business date"
        (fun () ->
            let installation = Guid.Parse "90000000-0000-4000-8000-000000000001"
            let requester = CaseFixtures.actorId actor

            let otherRequester =
                CaseFixtures.actorId (Guid.Parse "a0000000-0000-4000-8000-000000000002")

            let date = CalendarDate.ofDate (DateOnly(2026, 11, 19))
            let nextDay = CalendarDate.ofDate (DateOnly(2026, 11, 20))
            let grouping = Some CaseGrouping.ReceivedMonth

            let position =
                {
                    GroupOrder = "2022-02"
                    CurrencyOrder = "EUR"
                }

            let encoded =
                Cursors.encodeCaseReport installation requester date filter grouping position

            Expect.equal
                (Cursors.decodeCaseReport installation requester date filter grouping encoded)
                (Ok position)
                "The same scope admits the positional key"

            let mismatched =
                [
                    Cursors.decodeCaseReport installation otherRequester date filter grouping
                    Cursors.decodeCaseReport actor requester date filter grouping
                    Cursors.decodeCaseReport installation requester nextDay filter grouping
                    Cursors.decodeCaseReport
                        installation
                        requester
                        date
                        filter
                        (Some CaseGrouping.ClosedMonth)
                    Cursors.decodeCaseReport
                        installation
                        requester
                        date
                        { filter with
                            Assignment = Some CaseAssignment.AssignedToMe
                        }
                        grouping
                ]

            for decode in mismatched do
                Expect.equal
                    (decode encoded)
                    (Error Refusal.InvalidCursor)
                    "An altered scope must restart"

            let relative =
                { filter with
                    NextReminderTiming = Some NextReminderTiming.Overdue
                }

            let bands = Some CaseGrouping.DaysOpen

            let relativePosition =
                {
                    GroupOrder = "1"
                    CurrencyOrder = "EUR"
                }

            let relativeCursor =
                Cursors.encodeCaseReport
                    installation
                    requester
                    date
                    relative
                    bands
                    relativePosition

            Expect.equal
                (Cursors.decodeCaseReport
                    installation
                    requester
                    nextDay
                    relative
                    bands
                    relativeCursor)
                (Error Refusal.InvalidCursor)
                "Relative due filters and day bands restart when the business date rolls over"

            Expect.isFalse
                (CaseReportPosition.admits grouping { position with GroupOrder = "2022-13" })
                "The cursor validates its typed group"

            Expect.isFalse
                (CaseReportPosition.admits grouping { position with CurrencyOrder = "AAAA" })
                "The cursor validates its currency")
