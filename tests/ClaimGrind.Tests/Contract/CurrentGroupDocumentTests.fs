module ClaimGrind.Tests.CurrentGroupDocumentTests

open System.Text
open System.Text.Json.Nodes
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Json
open ClaimGrind.TestSupport

let private caseRead () =
    let original = ResponseExamples.caseRead
    let fields = CaseState.fields original.Snapshot.State |> Option.get

    let finance =
        FinancialPosition.withDecision
            (Some(DomainInputs.admittedDecision DomainInputs.decision))
            fields.Finance

    let state = CaseState.Active { fields with Finance = finance }

    let blocked =
        CaseAdvice.taskIds
        |> List.filter ((<>) (TaskId.ofLiteral "case.correct"))
        |> List.map (fun act ->
            {
                CaseTaskRefusal.Act = act
                Reason = Refusal.Access(AccessRefusal.NotAuthorized Capability.Decide)
            })

    let advice =
        CaseAdvice.create [ (TaskId.ofLiteral "case.correct") ] HistoryAccess.None blocked
        |> Result.defaultWith failtest

    { original with
        Snapshot = { original.Snapshot with State = state }
        Advice =
            advice
            |> CaseAdvice.withOffers
                [
                    Inputs.offeredTask
                        "case.correct"
                        (Binding.Case(
                            CaseSelector.Id original.Snapshot.CaseId,
                            original.Snapshot.Revision
                        ))
                        Map.empty
                ]
    }

[<Tests>]
let tests =
    testList
        "core current correction groups"
        [
            testCase
                "offered correction groups carry saved core presentation and preserve opaque captions independently of seeds"
                (fun () ->
                    let original = HumanCaseDocument.ofCore (caseRead ())

                    Expect.equal
                        (original.Screen.CurrentGroups |> List.map _.Group)
                        [ RecordGroup.Registration; RecordGroup.Decision ]
                        "Semantic identity is independent of translated headings"

                    let registration = original.Screen.CurrentGroups.Head.Section

                    Expect.isTrue
                        (registration.Entries
                         |> List.exists (fun entry -> entry.Key = "policyNumber"))
                        "Full registration before presentation is supplied"

                    let decision = original.Screen.CurrentGroups[1].Section

                    Expect.isTrue
                        (decision.Entries |> List.exists (fun entry -> entry.Key = "payableAmount"))
                        "Decision includes atomic money presentation"

                    let opaque =
                        { original with
                            Screen =
                                original.Screen.CurrentGroups
                                |> List.map (fun group ->
                                    { group with
                                        Section =
                                            { group.Section with
                                                Entries =
                                                    [
                                                        ScreenEntries.value
                                                            "opaque-before"
                                                            "label.details"
                                                            Prominence.Primary
                                                            (PresentedValue.Text
                                                                "core-before-caption Ω")
                                                    ]
                                            }
                                    })
                                |> fun groups -> Screen.withCurrentGroups groups original.Screen
                        }

                    let bytes = Codec.encode HumanDocumentCodecs.document opaque

                    Expect.isOk
                        (Codec.decode 65536 HumanDocumentCodecs.document bytes)
                        "No raw-state reconstruction is required to admit the saved caption"

                    Expect.stringContains
                        (Encoding.UTF8.GetString bytes)
                        "core-before-caption"
                        "Opaque presentation is retained"

                    Expect.equal
                        opaque.Actions
                        original.Actions
                        "Presentation changes never become editable input seeds")
            testCase
                "erased and unoffered groups are absent and invalid cross-references refuse"
                (fun () ->
                    let original = caseRead ()

                    let hidden =
                        { original with
                            Advice = Inputs.caseAdvice original.Snapshot.State
                        }

                    Expect.isEmpty
                        (HumanCaseDocument.ofCore hidden).Screen.CurrentGroups
                        "No unoffered before-data expansion"

                    let erased =
                        { original with
                            Snapshot =
                                { original.Snapshot with
                                    State = CaseState.Erased
                                }
                            Advice = Inputs.caseAdvice CaseState.Erased
                        }

                    Expect.isEmpty
                        (HumanCaseDocument.ofCore erased).Screen.CurrentGroups
                        "Erasure removes current group presentation"

                    let bytes =
                        Codec.encode
                            HumanDocumentCodecs.document
                            (HumanCaseDocument.ofCore original)

                    let mutate change =
                        let node = JsonNode.Parse(Encoding.UTF8.GetString bytes) |> nonNull
                        change node
                        Encoding.UTF8.GetBytes(node.ToJsonString())

                    let groups node =
                        ((node: JsonNode)["screen"] |> nonNull)["currentGroups"]
                        |> nonNull
                        |> _.AsArray()

                    let invalid =
                        [
                            mutate (fun node ->
                                let values = groups node
                                let first = values[0] |> nonNull
                                values[1] <- first.DeepClone())
                            mutate (fun node ->
                                let actions = (node["actions"] |> nonNull).AsArray()

                                let correction =
                                    actions
                                    |> Seq.choose Option.ofObj
                                    |> Seq.find (fun action ->
                                        (action["task"] |> nonNull).GetValue<string>() =
                                            "case.correct")

                                let choices = correction["choices"] |> nonNull
                                choices["group:decision"] <- JsonNode.Parse("[\"UNKNOWN\"]"))
                            mutate (fun node ->
                                node["disclosure"] <-
                                    System.Text.Json.Nodes.JsonValue.Create "WITHHELD")
                        ]

                    for raw in invalid do
                        Expect.isError
                            (Codec.decode 65536 HumanDocumentCodecs.document raw)
                            "Groups stay unique, choices stay declared, and disclosure removes authoring controls")
        ]
