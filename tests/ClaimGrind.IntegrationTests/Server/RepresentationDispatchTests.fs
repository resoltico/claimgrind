module ClaimGrind.IntegrationTests.RepresentationDispatchTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Server
open ClaimGrind.Application
open ClaimGrind.Json
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None
let private sync (pending: Task<'a>) = pending.GetAwaiter().GetResult()

let private memberValue name value =
    JsonValue.tryMember name value |> Option.defaultValue JsonValue.Null

let private outcome wire =
    wire |> memberValue "outcome" |> memberValue "kind"

let private dispatch () =
    let database = PostgresFixture.create () |> sync

    try
        let fixture = database.Fixture
        let owner = caseWorker fixture |> sync

        let opened =
            ApprovedService.executeSubmission
                owner
                (((request
                    (fixture)
                    (20)
                    ("REP-READ")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                token
            |> sync
            |> accepted

        let mutable reads = 0
        let mutable writes = 0

        let observed =
            { new IStore with
                member _.RecordDisclosure(event, token) =
                    fixture.Store.RecordDisclosure(event, token)

                member _.KeyAttachment attachment = fixture.Store.KeyAttachment attachment
                member _.Context query = fixture.Store.Context query

                member _.Read query =
                    Interlocked.Increment(&reads) |> ignore
                    fixture.Store.Read query

                member _.Write query =
                    Interlocked.Increment(&writes) |> ignore
                    fixture.Store.Write query
            }

        let service = { owner with Store = observed }
        let read = ApiRoutes.route (ActorEndpoint.Query QueryTaskId.CaseGet)

        let prepared =
            read.Prepare(
                Api.caseGet.Input.Write
                    {
                        Target = caseTarget fixture "REP-READ"
                    }
            )
            |> Result.defaultWith (fun error -> failtestf "%A" error)

        let mutable completed = 0

        for representation in [ Representation.Human; Representation.Data ] do
            let before = reads

            let reply =
                prepared.Invoke
                    representation
                    (ClaimGrind.Server.RouteRequester.Proven service)
                    token
                    (fun () -> completed <- completed + 1)
                |> sync

            Expect.equal reads (before + 1) "One authorized read transaction per representation"
            Expect.equal writes 0 "Read presentation never writes"

            Expect.equal
                (memberValue "representation" reply.Wire)
                (JsonValue.String(Representation.token representation))
                "Requested channel retained"

            Expect.equal
                (outcome reply.Wire)
                (JsonValue.String "SUCCEEDED")
                "Both channels share the successful use case"

            Expect.isOk
                (read.Description.ValidateOutput reply.Wire)
                "Actual exported read envelope is admitted"

        Expect.equal completed 2 "One completion callback per use case"
        let identity = Guid.CreateVersion7()

        let input =
            (ClaimGrind.TestSupport.Submissions.createRaw
                "case.open"
                (identity)
                (ClaimGrind.Application.Contracts.OperationBinding.CaseNew(0L))
                (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (registration))))

        let preview = ApiRoutes.route (ActorEndpoint.Operation OperationEndpoint.Preview)

        let preparedPreview =
            preview.Prepare(Api.operationPreview.Input.Write((input)))
            |> Result.defaultWith (fun error -> failtestf "%A" error)

        let beforeWrites = writes

        for representation in [ Representation.Human; Representation.Data ] do
            let before = reads

            let reply =
                preparedPreview.Invoke
                    representation
                    (ClaimGrind.Server.RouteRequester.Proven service)
                    token
                    ignore
                |> sync

            Expect.equal reads (before + 1) "Preview selects representation after one current read"
            Expect.equal writes beforeWrites "Preview appends nothing"

            Expect.equal
                (outcome reply.Wire)
                (JsonValue.String "REVIEWED")
                "Same operation can be reviewed through either channel"

        let execute = ApiRoutes.route (ActorEndpoint.Operation OperationEndpoint.Execute)

        let prepared =
            execute.Prepare(Api.operationExecute.Input.Write((input)))
            |> Result.defaultWith (fun error -> failtestf "%A" error)

        let head () =
            LedgerAdministration.head database.AdminSource database.MasterKey token |> sync

        let before = head ()

        let human =
            prepared.Invoke
                Representation.Human
                (ClaimGrind.Server.RouteRequester.Proven service)
                token
                ignore
            |> sync

        Expect.equal writes (beforeWrites + 1) "Exactly one write dispatch for HUMAN"
        Expect.equal (outcome human.Wire) (JsonValue.String "ACCEPTED") "First dispatch accepts"
        let acceptedHead = head ()

        Expect.equal
            acceptedHead.Position.Sequence
            (Sequence.successor before.Position.Sequence)
            "Acceptance advances one operation root"

        let data =
            prepared.Invoke
                Representation.Data
                (ClaimGrind.Server.RouteRequester.Proven service)
                token
                ignore
            |> sync

        Expect.equal writes (beforeWrites + 2) "DATA exact retry is one replay dispatch"

        Expect.equal
            (outcome data.Wire)
            (JsonValue.String "ALREADY_ACCEPTED")
            "Representation is excluded from business identity"

        Expect.equal (head ()).Position acceptedHead.Position "Replay creates no second root"

        let changed =
            (ClaimGrind.TestSupport.Submissions.createRaw
                "case.open"
                (identity)
                (ClaimGrind.Application.Contracts.OperationBinding.CaseNew(0L))
                (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values registration)
                 |> Map.add
                     (Submissions.field BusinessField.PolicyNumber)
                     (SubmissionValue.Text "REP-CHANGED")))

        let changed =
            execute.Prepare(Api.operationExecute.Input.Write((changed)))
            |> Result.defaultWith (fun error -> failtestf "%A" error)

        let conflict =
            changed.Invoke
                Representation.Data
                (ClaimGrind.Server.RouteRequester.Proven service)
                token
                ignore
            |> sync

        Expect.equal
            (outcome conflict.Wire)
            (JsonValue.String "REJECTED")
            "Changed content conflicts under same ID"

        Expect.equal
            (conflict.Wire
             |> memberValue "outcome"
             |> memberValue "rejection"
             |> memberValue "code")
            (JsonValue.String "IDEMPOTENCY_CONFLICT")
            "Conflict is semantic, not duplicate append refusal"

        Expect.equal (head ()).Position acceptedHead.Position "Conflict appends nothing"

        let unproven =
            prepared.Invoke
                Representation.Human
                ClaimGrind.Server.RouteRequester.Unproven
                token
                ignore
            |> sync

        Expect.equal
            (memberValue "representation" unproven.Wire)
            (JsonValue.String "HUMAN")
            "An unproven sign-in keeps the channel"

        Expect.equal
            (outcome unproven.Wire)
            (JsonValue.String "REJECTED")
            "An unproven sign-in learns nothing of the accepted change"

        let lookup = ApiRoutes.route (ActorEndpoint.Query QueryTaskId.OperationGet)

        let lookup =
            lookup.Prepare(
                Api.operationGet.Input.Write
                    {
                        OperationId = OperationId.value opened.OperationId
                    }
            )
            |> Result.defaultWith (fun error -> failtestf "%A" error)

        for representation in [ Representation.Human; Representation.Data ] do
            let reply =
                lookup.Invoke
                    representation
                    (ClaimGrind.Server.RouteRequester.Proven service)
                    token
                    ignore
                |> sync

            Expect.equal
                (outcome reply.Wire)
                (JsonValue.String "ACCEPTED")
                "Accepted lookup works in both representations"

            Expect.isOk
                ((Api.forActor (ActorEndpoint.Query QueryTaskId.OperationGet)).ValidateOutput
                    reply.Wire)
                "Lookup contract is admitted"
        // Exercise current person controls through the actual authorized query snapshot.
        let reader =
            PrincipalKey.service "https://issuer.example/" "representation-auditor"
            |> Result.defaultWith (string >> failtest)

        let registered =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 40001))
                        (reader)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            {
                                DisplayName = "Auditor input"
                                DigestEmail = None
                                Contact = None
                            }
                        ))

                return! ApprovedService.executeSubmission (owner) submission (token)
            })
            |> sync
            |> accepted

        let readerId =
            match registered.Subject with
            | ReceiptSubject.People value -> PeopleTargetDisclosure.actorId value.TargetActor
            | _ -> failtest "People receipt required"

        grant
            owner
            (id fixture 40002)
            reader
            {
                Role = Role.Auditor
                Scope = GrantTarget.Installation
            }
            true
        |> sync
        |> acceptedPeople

        let person services =
            match
                Service.grants
                    services
                    {
                        ActorId = ActorId.value readerId
                        AfterCursor = None
                        Limit = 50
                    }
                    token
                |> sync
            with
            | Outcome.Succeeded page -> page
            | other -> failtestf "Person query refused: %A" other

        let editable = person owner

        Expect.contains
            editable.Offers
            (TaskId.ofLiteral "people.setProfile")
            "Owner receives permitted person task"

        Expect.equal
            editable.ProfileSeed
            (Some
                {
                    DisplayName = "Auditor input"
                    DigestEmail = None
                    Contact = None
                })
            "Core editable profile"

        let readOnly = person (core fixture reader)
        Expect.isEmpty readOnly.Offers "Auditor has no input controls"
        Expect.isNone readOnly.ProfileSeed "Auditor receives saved display, not an editable seed"

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        administration.Maintenance(
            (MaintenanceChange.Acquire(0L, System.Guid.Parse "10000000-0000-4000-8000-000000000099")),
            token
        )
        |> sync
        |> ignore

        let maintained = person owner
        Expect.isEmpty maintained.Offers "Maintenance suppresses person tasks at the query snapshot"
        Expect.isNone maintained.ProfileSeed "Maintenance removes editable profile input"
    finally
        database.Fixture.Dispose()

[<Tests>]
let tests =
    testCase
        "real PostgreSQL representation dispatch shares use cases and operation identity"
        dispatch
