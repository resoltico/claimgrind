module ClaimGrind.Tests.QueryArgumentTests

open System
open Expecto
open ClaimGrind.Cli
open ClaimGrind.Wire
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

let private prepare arguments =
    Grammar.prepare (fun () -> failtest "A read never allocates an operation identity") arguments

let private invocation arguments =
    prepare arguments
    |> Result.defaultWith (fun errors -> failtestf "%A" errors)
    |> _.Invocation

[<Tests>]
let tests =
    testList
        "typed query argv assembly"
        [
            testCase
                "read operands and paging produce their declared endpoints without allocating operation IDs"
                (fun () ->
                    for args, endpoint in
                        [
                            [ "case"; "get"; "CC-V07E-YNVJ-8QNQ-R3E5-96" ], Api.caseGet.Id
                            [ "case"; "notes"; "CC-V07E-YNVJ-8QNQ-R3E5-96" ], Api.caseNotes.Id
                            [ "case"; "payments"; "CC-V07E-YNVJ-8QNQ-R3E5-96" ],
                            Api.casePayments.Id
                            [ "case"; "timeline"; "CC-V07E-YNVJ-8QNQ-R3E5-96" ],
                            Api.caseTimeline.Id
                            [ "people"; "grants"; "00000000-0000-4000-8000-000000000001" ],
                            Api.peopleGrants.Id
                            [ "operation"; "get"; "019aa6a0-0000-7000-8000-000000000001" ],
                            Api.operationGet.Id
                            [ "context" ], Api.context.Id
                        ] do
                        Expect.equal
                            (Frames.endpoint (invocation args)).Id
                            endpoint
                            "Typed endpoint retained"

                    Expect.isError (prepare [ "operation"; "get" ]) "Lookup cannot invent an ID")
            testCase "note and payment defaults remain distinct from a directory page" (fun () ->
                let notes =
                    Frames.value
                        Api.caseNotes
                        (invocation [ "case"; "notes"; "CC-V07E-YNVJ-8QNQ-R3E5-96" ])
                    |> Option.get

                let payments =
                    Frames.value
                        Api.casePayments
                        (invocation [ "case"; "payments"; "CC-V07E-YNVJ-8QNQ-R3E5-96" ])
                    |> Option.get

                let actors =
                    Frames.value Api.peopleList (invocation [ "people"; "list" ]) |> Option.get

                Expect.equal notes.Limit 20 "Bounded note page"
                Expect.equal payments.Limit 20 "Payment navigation default"
                Expect.equal actors.Limit 50 "Directory default"

                Expect.isError
                    (prepare [ "case"; "notes"; "CC-V07E-YNVJ-8QNQ-R3E5-96"; "--limit"; "21" ])
                    "Note page maximum is enforced at acquisition"

                Expect.isError
                    (prepare [ "case"; "payments"; "CC-V07E-YNVJ-8QNQ-R3E5-96"; "--limit"; "51" ])
                    "Payment page maximum")
            testCase "read filters retain separate vocabularies and explicit false" (fun () ->
                let frame =
                    invocation
                        [
                            "reminder"
                            "list"
                            "--view"
                            "completed"
                            "--include-inactive"
                            "false"
                            "--case-reference"
                            "cc-0000-0000-0000-0000-98"
                        ]

                let value = Frames.value Api.reminders frame |> Option.get
                Expect.equal value.View (Some ReminderView.Completed) "Core reminder choice"
                Expect.equal value.IncludeInactive (Some false) "False is not omission"

                Expect.equal
                    value.Target
                    (Some(CaseSelector.Reference "cc-0000-0000-0000-0000-98"))
                    "An explicit generated selector preserves the entered case"

                Expect.isError
                    (prepare [ "reminder"; "list"; "--state"; "voided" ])
                    "Case lifecycle is not a reminder state")
            testCase
                "Access Requests continuation admits the maximum and refuses one over"
                (fun () ->
                    let prepareCursor length =
                        prepare [ "people"; "requests"; "--cursor"; String.replicate length "A" ]

                    Expect.isOk (prepareCursor 32768) "The CLI accepts the published outer limit"
                    Expect.isError (prepareCursor 32769) "The CLI refuses one character over")
            testCase
                "invalid cursor and numeric bounds are usage failures before transport encoding"
                (fun () ->
                    for args in
                        [
                            [ "case"; "list"; "--limit"; "0" ]
                            [ "case"; "list"; "--limit"; "9007199254740992" ]
                            [ "case"; "get"; "CC-0000-0000-0000-0000-01" ]
                            [ "case"; "notes"; "CC-V07E-YNVJ-8QNQ-R3E5-96"; "--cursor"; "" ]
                            [ "people"; "list"; "--cursor"; String.replicate 513 "x" ]
                        ] do
                        Expect.isError (prepare args) "No malformed typed query can reach delivery")
        ]
