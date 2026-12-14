module ClaimGrind.Tests.AssigneeDocumentTests

open System
open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Json
open ClaimGrind.Wire
open ClaimGrind.TestSupport

let private actor number =
    ActorId.create (Guid.Parse(sprintf "00000000-0000-4000-8000-%012d" number))
    |> Option.get

let private parent =
    CaseId.create (Guid.Parse "10000000-0000-4000-8000-000000000001") |> Option.get

let private document () =
    AssigneesScreen.document
        {
            CaseId = parent
            WorkRevision = Revision.first
            Basis = DomainInputs.workBasis
            Items = [ DomainInputs.actorReference (actor 1); DomainInputs.actorReference (actor 2) ]
            NextCursor = Some "choice-next"
        }

let private rows document =
    document.Screen.Regions
    |> List.collect (fun region ->
        match region.Content with
        | RegionContent.Table table -> table.Rows
        | _ -> [])

[<Tests>]
let tests =
    testList
        "core lookup and selection declarations"
        [
            testCase "core declares both lookups and every payee uses the party lookup" (fun () ->
                let payee = TaskInputId.Target InputTarget.PaymentPayee
                let responsible = TaskAffordances.field BusinessField.ResponsibleActor

                Expect.equal
                    TaskInputDeclaration.lookups
                    (Map.ofList [ responsible, "case.assignees"; payee, "case.parties" ])
                    "The input owns its declared query"

                let payeeInputs =
                    ClaimGrind.Domain.Tasks.Registry.declarations
                    |> List.collect (fun task ->
                        task.Inputs
                        |> List.filter (fun input -> input.Input = payee)
                        |> List.map (fun input -> TaskId.token task.Id, input.ChoicesFrom))
                    |> Map.ofList

                Expect.equal
                    payeeInputs
                    (Map.ofList
                        [
                            "case.recordPayment", Some "case.parties"
                            "case.correctPayment", Some "case.parties"
                        ])
                    "Record and correction both use the same lookup")
            testCase
                "selection prompts belong to exactly the case tasks with a binding identity"
                (fun () ->
                    for task in ClaimGrind.Domain.Tasks.Registry.declarations do
                        let binding = SubmissionDeclarations.binding task

                        Expect.equal
                            task.Selection.IsSome
                            (binding.Subject = ActSubject.Case && binding.Identity.IsSome)
                            (TaskId.token task.Id)

                        for selection in Option.toList task.Selection do
                            let query =
                                EndpointDeclarations.queries
                                |> List.find (fun query -> query.Id = selection.From)

                            Expect.isSome query.Page "Selection sources return paged lists"

                            Expect.isTrue
                                (query.Inputs
                                 |> List.exists (fun input ->
                                     input.Input =
                                         TaskAffordances.field BusinessField.CaseReference
                                     && input.Mode = TaskInputMode.Required))
                                "A selection source requires a case")
            testCase
                "each choice carries its exact value and work binding independently of captions"
                (fun () ->
                    let original = document ()

                    Expect.equal
                        (rows original
                         |> List.map (fun row -> row.Choice |> Option.map _.ChoiceValue))
                        [ Some(ActorId.format (actor 1)); Some(ActorId.format (actor 2)) ]
                        "Choice values are explicit in the results document"

                    for row, id in List.zip (rows original) [ actor 1; actor 2 ] do
                        Expect.equal
                            (row.Choice |> Option.map _.ChoiceLabel)
                            (Some
                                {
                                    MessageId = "label.personChoice"
                                    Arguments =
                                        Map.ofList
                                            [
                                                "person",
                                                PresentedValue.Actor(
                                                    DomainInputs.actorReference id
                                                )
                                            ]
                                })
                            "The choice label has one person argument"

                    let selections =
                        rows original |> List.map (fun row -> row.Actions |> List.exactlyOne)

                    Expect.equal
                        (selections
                         |> List.map (fun action ->
                             Map.find
                                 (TaskAffordances.field BusinessField.ResponsibleActor)
                                 action.Seeds))
                        [
                            InputValue.Text(ActorId.format (actor 1))
                            InputValue.Text(ActorId.format (actor 2))
                        ]
                        "No row-key join supplies the choice identity"

                    for action in selections do
                        Expect.equal
                            action.Binding
                            (Some(Binding.Work(CaseSelector.Id parent, Revision.first)))
                            "The actual read's version binds the selection"

                    Expect.equal
                        original.NextCursor
                        (Some "choice-next")
                        "Paging is document metadata"

                    let opaque =
                        { original with
                            Screen =
                                original.Screen.Regions
                                |> List.map (fun region ->
                                    match region.Content with
                                    | RegionContent.Table table ->
                                        { region with
                                            Content =
                                                RegionContent.Table
                                                    { table with
                                                        Rows =
                                                            table.Rows
                                                            |> List.map (fun row ->
                                                                { row with
                                                                    Values =
                                                                        PresentedValue.Text(
                                                                            "opaque:" + row.Key
                                                                        )
                                                                        :: List.tail row.Values
                                                                })
                                                    }
                                        }
                                    | _ -> region)
                                |> fun regions -> Screen.withRegions regions original.Screen
                        }

                    let encoded = Codec.encode HumanDocumentCodecs.document opaque

                    Expect.isOk
                        (Codec.decode 65536 HumanDocumentCodecs.document encoded)
                        "Captions are authoritative presentation"

                    Expect.stringContains
                        (Encoding.UTF8.GetString encoded)
                        "opaque:"
                        "Opaque wording survives"

                    Expect.equal
                        (rows opaque |> List.map _.Actions)
                        (rows original |> List.map _.Actions)
                        "Changing captions cannot change selection")
            testCase
                "party choice labels carry the role and distinguish an unrecorded name"
                (fun () ->
                    let party number name =
                        {
                            PartyId =
                                PartyId.create (
                                    Guid.Parse(sprintf "10000000-0000-4000-8000-%012d" number)
                                )
                                |> Option.get
                            Name = name
                            Role = PartyRole.Claimant
                        }

                    let named = party 1 (PartyName.parse "Synthetic claimant" |> Result.toOption)
                    let unnamed = party 2 None

                    let choices =
                        PartiesScreen.document
                            {
                                Basis = DomainInputs.workBasis
                                Items = [ named; unnamed ]
                                NextCursor = None
                            }
                        |> rows
                        |> List.map (fun row -> Option.get row.Choice)

                    let role = PresentedValue.Code("partyRole", "CLAIMANT")

                    Expect.equal
                        choices
                        [
                            {
                                ChoiceValue = PartyId.format named.PartyId
                                ChoiceLabel =
                                    {
                                        MessageId = "label.partyChoice"
                                        Arguments =
                                            Map.ofList
                                                [
                                                    "name",
                                                    PresentedValue.Party(Option.get named.Name)
                                                    "role", role
                                                ]
                                    }
                            }
                            {
                                ChoiceValue = PartyId.format unnamed.PartyId
                                ChoiceLabel =
                                    {
                                        MessageId = "label.partyChoiceUnnamed"
                                        Arguments = Map.ofList [ "role", role ]
                                    }
                            }
                        ]
                        "Each row carries the authored vocabulary arguments with its exact value")
            testCase "an obsolete parallel handle member is rejected" (fun () ->
                let encoded =
                    Codec.encode HumanDocumentCodecs.document (document ())
                    |> Encoding.UTF8.GetString

                let altered =
                    encoded.Insert(1, "\"context\":{\"kind\":\"ASSIGNEES\",\"actorIds\":[]},")
                    |> Encoding.UTF8.GetBytes

                Expect.isError
                    (Codec.decode 65536 HumanDocumentCodecs.document altered)
                    "Retired controls cannot become a second source of identity")
        ]
