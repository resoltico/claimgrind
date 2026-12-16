module ClaimGrind.Tests.WorklistGrammarTests

open ClaimGrind.CommandLine

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Cli
open ClaimGrind.Json

let private prepared arguments =
    Grammar.prepare (fun () -> "10000000-0000-4000-8000-000000000001") (arguments @ [ "--dry-run" ])
    |> CaseBuilders.accepted
    |> fun prepared -> Frames.admit prepared.Bytes |> CaseBuilders.accepted

[<Tests>]
let tests =
    testList
        "catalog worklist flags"
        [
            testCase
                "view flags have one public spelling and preserve omitted reminder filters"
                (fun () ->
                    let frame = prepared [ "case"; "list"; "--view"; "needs-attention" ]

                    let case =
                        Api.caseList.Input.Read "$" (Frames.input frame) |> CaseBuilders.accepted

                    Expect.equal case.Filter.View (Some CaseView.NeedsAttention) "CASE uses --view"

                    for arguments in
                        [
                            [ "case"; "list"; "--view"; "pending" ]
                            [ "reminder"; "list"; "--view"; "voided" ]
                        ] do
                        Expect.isError
                            (Grammar.prepare
                                (fun () -> "10000000-0000-4000-8000-000000000001")
                                arguments)
                            "Case and reminder views have separate closed vocabularies"

                    let frame = prepared [ "reminder"; "list"; "--view"; "completed" ]

                    let reminder =
                        Api.reminders.Input.Read "$" (Frames.input frame) |> CaseBuilders.accepted

                    Expect.equal
                        reminder.View
                        (Some ReminderView.Completed)
                        "Reminder views retain their distinct vocabulary"

                    Expect.isNone
                        reminder.State
                        "Omitted state does not become an explicit pending filter"

                    Expect.isNone
                        reminder.IncludeInactive
                        "Omitted parent filter remains distinguishable from false"

                    let raw =
                        System.Text.Encoding.UTF8.GetBytes
                            "{\"view\":\"COMPLETED\",\"includeInactive\":false,\"limit\":5}"

                    let explicit =
                        Codec.decode Limits.MaximumRequestBytes Api.reminders.Input raw
                        |> CaseBuilders.accepted

                    Expect.equal
                        explicit.IncludeInactive
                        (Some false)
                        "Explicit false survives the boundary codec"

                    Expect.equal
                        (Codec.decode
                            Limits.MaximumRequestBytes
                            Api.reminders.Input
                            (Codec.encode Api.reminders.Input explicit))
                        (Ok explicit)
                        "Encoding preserves explicit false")
            testCase "repeatable facets and recent order cross the real case-list codec" (fun () ->
                let frame =
                    prepared
                        [
                            "case"
                            "list"
                            "--lifecycle"
                            "active"
                            "--lifecycle"
                            "VOIDED"
                            "--status"
                            "opened"
                            "--progress"
                            "undecided"
                            "--progress"
                            "DECIDED"
                            "--text"
                            "Rīga%_\\"
                            "--order"
                            "recent"
                        ]

                let request =
                    Api.caseList.Input.Read "$" (Frames.input frame) |> CaseBuilders.accepted

                Expect.equal
                    request.Filter.Lifecycles
                    [ Lifecycle.Active; Lifecycle.Voided ]
                    "CLI aliases become exact wire vocabulary"

                Expect.equal request.Filter.Statuses [ CaseStatus.Opened ] "Status facet"

                Expect.equal
                    request.Filter.Progress
                    [ CaseProgress.Undecided; CaseProgress.Decided ]
                    "Progress facet"

                Expect.equal
                    request.Filter.Text
                    (Some "Rīga%_\\")
                    "Authored search is retained for Domain admission"

                Expect.equal request.Filter.Order (Some CaseListOrder.Recent) "Recent order")
            testCase
                "repeated selections form a set and scalar flags still reject repeats"
                (fun () ->
                    let frame =
                        prepared
                            [
                                "case"
                                "list"
                                "--lifecycle"
                                "active"
                                "--lifecycle"
                                "ACTIVE"
                                "--lifecycle"
                                "active"
                                "--lifecycle"
                                "ACTIVE"
                            ]

                    let request =
                        Api.caseList.Input.Read "$" (Frames.input frame) |> CaseBuilders.accepted

                    Expect.equal
                        request.Filter.Lifecycles
                        [ Lifecycle.Active ]
                        "Repeating one set member does not exceed the finite array bound"

                    match
                        Grammar.prepare
                            (fun () -> "unused")
                            [ "case"; "list"; "--limit"; "1"; "--limit"; "2" ]
                    with
                    | Error issues ->
                        Expect.contains
                            issues
                            (UsageError.DuplicateOption "--limit")
                            "Scalar options remain single-valued"
                    | Ok _ -> failtest "A repeated scalar flag cannot dispatch")
            testCase "an assigned option preserves text beginning with a flag prefix" (fun () ->
                let frame =
                    prepared
                        [
                            "case"
                            "list"
                            "--text=--literal"
                            "--progress=decided"
                            "--progress=paid"
                        ]

                let request =
                    Api.caseList.Input.Read "$" (Frames.input frame) |> CaseBuilders.accepted

                Expect.equal
                    request.Filter.Text
                    (Some "--literal")
                    "The option value is authored text"

                Expect.equal
                    request.Filter.Progress
                    [ CaseProgress.Decided; CaseProgress.Paid ]
                    "Assigned repeatable flags use the same finite choices"

                Expect.isError
                    (Grammar.prepare (fun () -> "unused") [ "case"; "list"; "--dry-run=true" ])
                    "Switches retain their valueless spelling")
            testCase "unselected filters retain the original minimal request" (fun () ->
                let frame = prepared [ "case"; "list" ]

                Expect.equal
                    (Frames.input frame)
                    (JsonValue.Object [ "limit", JsonValue.Integer 50L ])
                    "Default order and empty filters stay implicit")
            testCase "an unknown facet member is rejected by the finite catalog choices" (fun () ->
                match
                    Grammar.prepare
                        (fun () -> "unused")
                        [ "case"; "list"; "--progress"; "unadvertised" ]
                with
                | Error [ UsageError.InvalidChoice("--progress", "unadvertised", choices) ] ->
                    Expect.contains choices "undecided" "Actual finite choices are presented"
                    Expect.contains choices "paid" "Payment choice remains available"
                | _ -> failtest "An unknown progress cannot become a wire request")
        ]
