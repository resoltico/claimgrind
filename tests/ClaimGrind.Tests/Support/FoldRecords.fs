module internal ClaimGrind.Tests.FoldRecords

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Tasks
open ClaimGrind.RecordFormat
open ClaimGrind.Application.Execution

let required =
    function
    | Ok value -> value
    | Error error -> failtestf "The accepted record fixture failed: %A" error

let installation = Guid.Parse "90000000-0000-4000-8000-000000000001"

let operation number =
    Guid.Parse(sprintf "019aa6a0-0000-7000-8000-%012d" number)
    |> OperationId.create
    |> Option.get

let principal = PrincipalKey.human "https://issuer.example/" "owner" |> required

let input target value =
    TaskInputId.Target target, InputValue.Text value

let inputs values =
    InputMap.create (Map.ofList values) Map.empty |> Option.get

let fields values =
    values
    |> List.map (fun (field, value) -> input (InputTarget.Field field) value)
    |> inputs

let profile name =
    inputs [ input InputTarget.ProfileDisplayName name ]

let registration name =
    inputs
        [
            input InputTarget.PrincipalKind "HUMAN"
            input InputTarget.PrincipalIssuer "https://issuer.example/"
            input InputTarget.PrincipalSubject name
            input InputTarget.ProfileDisplayName name
        ]

let ownerInputs =
    let values = (registration "owner").Values
    let roles = [ "CASE_HANDLER"; "PAYMENT_RECORDER"; "DATA_STEWARD" ]

    let rows =
        roles
        |> List.map (fun role ->
            Map.ofList
                [
                    input InputTarget.Role role
                    TaskInputId.Scope, InputValue.GrantScope GrantTarget.Installation
                ])

    InputMap.create values (Map.ofList [ TaskCollectionId.PeopleGrants, rows ])
    |> Option.get

let opening _ =
    fields
        [
            BusinessField.IncidentDate, "2026-01-01"
            BusinessField.ReceivedDate, "2026-01-02"
            BusinessField.IncidentCountry, "LV"
            BusinessField.PolicyNumber, "Claimant"
            BusinessField.InsurerClaimReference, "Insurer"
            BusinessField.ClaimedAmount, "1000"
            BusinessField.ClaimedCurrency, "EUR"
        ]

let private decide state (context: TaskContext) selected binding inputs =
    match selected with
    | Task.Opening opening ->
        let id = CaseId.ofOperationId context.Stamp.OperationId
        let before = Map.tryFind id state.Families |> Option.map DecisionFacts.fromReplay

        let environment =
            Fold.familyEnvironment
                state
                context.Decision.Principal
                context.Decision.Maintenance
                (Some id)

        opening.Admit context environment before binding inputs
        |> Result.bind (fun facts ->
            let candidate =
                context.Stamp.OperationId
                |> OperationId.format
                |> ClaimGrind.TestSupport.DomainInputs.reference

            Case.Open.accept candidate (environment.ReferenceOwner candidate) facts)
    | _ ->
        (Fold.snapshot
            state
            context.Decision.Principal
            context.Decision.Maintenance
            selected
            binding
            (Some inputs))
            .Decide
            context
            binding
            inputs

/// The fixture's compartment nonce: the entry number's byte repeated, so it repeats every 256 entries.
let private repeatedNonce (number: int) = Array.create 32 (byte number)

/// A nonce unique to the entry number, for fixtures longer than 256 entries.
let uniqueNonce (number: int) =
    let nonce = Array.create 32 0xA5uy
    BitConverter.TryWriteBytes(Span(nonce, 0, 4), number) |> ignore
    nonce

/// The record an entry would carry, with its changes passed through `mutate`, not yet folded.
let recordWithNonce nonce mutate (state: FoldState) number requester token binding values =
    let id = operation number

    let selected =
        Registry.find (TaskId.ofLiteral token)
        |> Option.defaultWith (fun () -> failtestf "Unknown fixture task token: %s" token)

    let declaration = Task.declaration selected
    let sequence = Sequence.successor state.Head.Sequence

    let authority =
        if declaration.Exposure = TaskExposure.Operator then
            Authority.Operator
        else
            state.People
            |> Map.values
            |> Seq.tryFind (fun person -> person.Actor.Principal = requester)
            |> Option.map _.Id
            |> Option.defaultValue (ActorId.ofOperationId id)
            |> Authority.Actor

    let observed = (OperationId.issuedAt id).AddSeconds 1.

    let date =
        if declaration.Aggregate = AggregateKind.Family then
            Some(DateOnly(2026, 11, 16))
        else
            None

    let context =
        {
            TaskContext.Decision =
                {
                    BusinessDate = date
                    ObservedAt = observed
                    Principal = requester
                    Access = Fold.requester state requester
                    Maintenance = false
                    Lifetime = DecisionLifetime.Recorded
                }
            Stamp =
                {
                    OperationId = id
                    Authority = authority
                    RecordedAt = observed
                    Position = EffectPosition.create sequence 0 |> Option.get
                }
        }

    let changes = decide state context selected binding values |> required |> mutate

    let header =
        {
            OperationHeader.InstallationId = installation
            Sequence = sequence
            PreviousHash = state.Head.EntryHash
            OperationId = id
            Authority = authority
            RecordedAt = observed
            BusinessDate = date
        }

    let record =
        RetainedOperation.create header declaration.Id binding values changes (fun () ->
            nonce number)
        |> required

    record, changes

let buildWithNonce nonce mutate (state: FoldState) number requester token binding values =
    let record, changes =
        recordWithNonce nonce mutate state number requester token binding values

    let next = Fold.apply state changes |> required

    record,
    { next with
        Head = record.Root.Position
    }

let buildWith mutate state number requester token binding values =
    buildWithNonce repeatedNonce mutate state number requester token binding values

let build state number requester token binding values =
    buildWith id state number requester token binding values

let owner () =
    build
        Fold.initial
        1
        principal
        "people.provisionOwner"
        (Binding.PeopleNew Revision.zero)
        ownerInputs

let private restoreCompartments transform (record: RetainedOperation) =
    let root = record.Root

    OperationRoot.restore
        root.Header
        (TaskId.token root.Structure.Task)
        (OperationRoot.structureBytes root)
        (OperationRoot.effectBytes root)
        (root.Structure.Compartments |> List.map transform)
        root.Hash
    |> required
    |> RetainedOperation.restore
    |> required

let restore record = restoreCompartments id record

let clear record =
    restoreCompartments Compartment.withoutContent record

let scan records =
    records
    |> List.fold
        (fun state record ->
            state |> Result.bind (fun state -> Fold.append installation state record))
        (Ok Fold.initial)
