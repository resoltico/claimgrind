module ClaimGrind.TestSupport.PeopleDirectoryContract

open System
open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None

let private required result =
    result
    |> Result.defaultWith (fun error -> failtestf "Directory store fault: %A" error)

let private successful =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Directory outcome: %A" other

let private principal subject =
    PrincipalKey.human "https://issuer.example/" subject |> required

let private register fixture owner operation principal =
    (task {
        let! submission =
            ClaimGrind.TestSupport.StoreFixtures.personSubmission
                (fixture.Store)
                ((id fixture operation))
                (principal)
                (None)
                "people.register"
                (ClaimGrind.TestSupport.Submissions.profile (DomainInputs.actorProfile))

        return! ApprovedService.executeSubmission (owner) submission (token)
    })

let private directory owner principal =
    task {
        let! page =
            Service.actors
                owner
                {
                    Role = None
                    Text = None
                    AfterCursor = None
                    Limit = 50
                }
                token

        return (successful page).Items |> List.find (fun item -> item.Principal = principal)
    }

let private grantRole fixture owner operation principal role scope active =
    task {
        let! result =
            grant owner (id fixture operation) principal { Role = role; Scope = scope } active

        acceptedPeople result
    }

let internal summaries fixture =
    task {
        let! owner = caseWorker fixture

        let! a =
            ApprovedService.executeSubmission
                owner
                (((request
                    (fixture)
                    (1001)
                    ("PEOPLE-A")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                token

        let a = accepted a |> caseReceipt

        let! b =
            ApprovedService.executeSubmission
                owner
                (((request
                    (fixture)
                    (1002)
                    ("PEOPLE-B")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                token

        let b = accepted b |> caseReceipt
        let person = principal "directory-person"
        let! created = register fixture owner 1010 person

        let personId =
            (accepted created).Subject
            |> function
                | ReceiptSubject.People value -> PeopleTargetDisclosure.actorId value.TargetActor
                | _ -> failtest "Expected actor"

        let! noRoles = directory owner person

        Expect.equal
            noRoles.State
            AccountState.NoRoles
            "Registered enabled account has no assignments"

        Expect.isEmpty noRoles.Roles "Zero assignments have no fabricated role chip"

        Expect.equal
            noRoles.Actor.Availability
            ActorAvailability.Available
            "Assignment eligibility is a distinct actor-reference concern"

        do! grantRole fixture owner 1011 person Role.CaseReader GrantTarget.Installation true
        do! grantRole fixture owner 1012 person Role.CaseReader (GrantTarget.caseId a.CaseId) true
        do! grantRole fixture owner 1013 person Role.CaseReader (GrantTarget.caseId b.CaseId) true
        do! grantRole fixture owner 1014 person Role.Auditor (GrantTarget.caseId b.CaseId) true
        let! assigned = directory owner person

        Expect.equal
            assigned.State
            AccountState.Active
            "Enabled with assigned roles is explicit core state"

        Expect.equal
            assigned.Roles
            [
                {
                    Role = Role.CaseReader
                    Installation = true
                    CaseCount = 2L
                }
                {
                    Role = Role.Auditor
                    Installation = false
                    CaseCount = 1L
                }
            ]
            "One bounded summary combines installation and scoped assignments per role"

        let! selected =
            Service.grants
                owner
                {
                    ActorId = ActorId.value personId
                    AfterCursor = None
                    Limit = 1
                }
                token

        let selected = successful selected

        Expect.equal
            selected.Actor
            assigned
            "Selected-person identity/state/summaries use the same core directory model"

        Expect.equal selected.Items.Length 1 "Full grants remain independently paged"

        Expect.isSome
            selected.NextCursor
            "Scope detail is not flattened into an unbounded actor row"

        let! disabled =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 1015))
                        (person)
                        (None)
                        "people.disable"
                        (Map.empty)

                return! ApprovedService.executeSubmission (owner) submission (token)
            })

        acceptedPeople disabled
        let! blocked = directory owner person

        Expect.equal
            blocked.State
            AccountState.Disabled
            "Disabled state wins while assignments remain visible"

        Expect.equal
            blocked.Roles
            assigned.Roles
            "Disabling never hides assigned role facts from people review"

        let! preview =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 1016))
                        (person)
                        (None)
                        "people.enable"
                        (Map.empty)

                return! Service.previewSubmission (owner) submission (token)
            })

        match preview.Outcome with
        | Outcome.Succeeded(Previewed.Reviewed review) ->
            Expect.equal
                review.Target
                (ReviewTarget.Person(
                    Some
                        { assigned.Actor with
                            Availability = ActorAvailability.Disabled
                        }
                ))
                "Current target identity"

            match review.Changes.Head.Description with
            | ClaimGrind.Domain.Changes.PartDescription.Person description ->
                Expect.equal
                    description.Enabled
                    (Some
                        {
                            Before = Some false
                            After = Some true
                        })
                    "Review explicitly enables the disabled target"

                Expect.isEmpty description.Grants "Enabling preserves all directory assignments"
            | _ -> failtest "Person part description required"

        | other -> failtestf "Disabled target remains reviewable: %A" other

        do! grantRole fixture owner 1017 person Role.CaseReader (GrantTarget.caseId a.CaseId) false
        let! changed = directory owner person

        Expect.equal
            (changed.Roles |> List.find (fun value -> value.Role = Role.CaseReader)).CaseCount
            1L
            "Fresh directory snapshots recompute scoped counts"
    }

let internal contradictedServiceGrant fixture =
    task {
        let! owner = caseWorker fixture

        let! opened =
            ApprovedService.executeSubmission
                owner
                (((request
                    (fixture)
                    (1030)
                    ("PEOPLE-CORRUPT")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                token

        let case = accepted opened |> caseReceipt

        let service =
            PrincipalKey.service "https://issuer.example/" "directory-service" |> required

        let! registered = register fixture owner 1031 service

        let actorId =
            (accepted registered).Subject
            |> function
                | ReceiptSubject.People value -> PeopleTargetDisclosure.actorId value.TargetActor
                | _ -> failtest "Expected actor"

        let core = core fixture service
        let! before = Service.context core () token

        match successful before with
        | { Requester = RequesterState.NoRoles _ } -> ()
        | other -> failtestf "Expected roleless service: %A" other

        let! injected =
            fixture.Store.Write
                {
                    WriteOperation.RequiresEncryption = false
                    Requester = ignore
                    CancellationToken = token
                    Work =
                        fun tx ->
                            task {
                                let! actor = PeopleReads.findActor tx actorId
                                let! state = PersonAcquisition.principal tx actor.Value.Principal

                                let rows =
                                    state
                                    |> Option.get
                                    |> ProjectionRows.person
                                    |> Result.defaultWith (fun error -> failtestf "%A" error)

                                let grant =
                                    {
                                        ActorGrant.Role = Role.DataSteward
                                        Scope = Scope.Case case.CaseId
                                    }

                                let! origin =
                                    LedgerReads.findOperation
                                        tx
                                        (CaseFixtures.operationId (ActorId.value actorId))

                                let acceptingPosition =
                                    origin |> Option.get |> _.Changes.Head.Stamp.Position

                                do!
                                    tx.ProjectPerson
                                        { rows with
                                            Grants = Map.add grant acceptingPosition rows.Grants
                                        }

                                return Verdict.Proceed()
                            }
                }

        // Storage refuses the row: the change it cites grants no such role.
        Expect.equal
            injected
            (Error StoreFailure.Integrity)
            "Storage refuses a grant row its cited change does not record"

        // The row is planted with storage's own checks off, as an owner-level attacker could.
        let! planted =
            fixture.Forced
                "INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT $1,'DATA_STEWARD',$2,operation_sequence,effect_index FROM claimgrind.ledger_effects WHERE part_kind='PERSON' AND part_id=$1 AND revision=1"
                [| (ActorId.value actorId :> obj); (CaseId.value case.CaseId :> obj) |]

        Expect.equal planted 1 "The negative control plants one contradicting grant row"

        // The service's own rows now contradict its accepted history, so every read it makes
        // fails as an integrity fault instead of showing or vetoing the injected role.
        let integrity outcome message =
            match outcome with
            | Outcome.Failed CoreFault.StoreIntegrityError -> ()
            | other -> failtestf "%s: %A" message other

        let! after = Service.context core () token
        integrity after "The requester context refuses rows that contradict accepted history"

        let! denied = Service.get core { Target = CaseSelector.Id case.CaseId } token
        integrity denied "A case read refuses rows that contradict accepted history"

        let! hidden =
            Service.list core (Inputs.caseListPage { AfterCursor = None; Limit = 50 }) token

        integrity hidden "A case list refuses rows that contradict accepted history"

        let! person = directory owner service

        Expect.equal person.State AccountState.Active "The Owner's directory still lists the person"

        Expect.equal
            person.Roles
            [
                {
                    Role = Role.DataSteward
                    Installation = false
                    CaseCount = 1L
                }
            ]
            "Recognized invalid assignments remain reviewable rather than silently filtered"

        let! filtered =
            Service.actors
                owner
                {
                    ActorListRequest.Text = None
                    Role = Some Role.DataSteward
                    AfterCursor = None
                    Limit = 50
                }
                token

        Expect.equal
            ((successful filtered).Items |> List.map _.Principal)
            [ service ]
            "Typed role filter retains recognized raw assignments without granting protected rights"

        let! grants =
            Service.grants
                owner
                {
                    ActorId = ActorId.value actorId
                    AfterCursor = None
                    Limit = 50
                }
                token

        integrity grants "Grant review offers no controls for rows that contradict accepted history"

        // Submitted directly: the fixture's own review read would already fail closed.
        let! rejected =
            ApprovedService.executeSubmission
                owner
                (ClaimGrind.TestSupport.Submissions.create
                    "people.revoke"
                    (id fixture 1032)
                    (Binding.People(actorId, Revision.create 1L |> Option.get))
                    (ClaimGrind.TestSupport.Submissions.grant
                        {
                            Role = Role.DataSteward
                            Scope = GrantTarget.caseId case.CaseId
                        }))
                token

        Expect.equal
            rejected.Outcome
            (ExecuteResult.Failed CoreFault.StoreIntegrityError)
            "A corrupt projection must not append a revocation that cannot replay"

        let! unchanged = directory owner service
        Expect.equal unchanged person "A failed write leaves projection evidence intact"
    }

let internal maximumRoles fixture =
    task {
        let! owner = bootstrap fixture
        let target = principal "seven-directory-roles"
        let! registered = register fixture owner 1050 target
        acceptedPeople registered

        let roles =
            [
                Role.Owner
                Role.CaseReader
                Role.CaseRegistrar
                Role.CaseHandler
                Role.PaymentRecorder
                Role.DataSteward
                Role.Auditor
            ]

        for index, role in List.indexed roles do
            do! grantRole fixture owner (1051 + index) target role GrantTarget.Installation true

        let! person = directory owner target
        let! own = Service.context (core fixture target) () token

        match successful own with
        | {
              Requester = RequesterState.Active context
          } ->
            Expect.equal
                context.Roles
                person.Roles
                "Own context and authorized directory use the same complete ordered role summary semantics"
        | other -> failtestf "Assigned target needs active own context: %A" other

        Expect.equal person.Roles.Length 7 "The complete vocabulary has at most7 per-role summaries"

        Expect.equal
            (person.Roles |> List.map _.Role)
            roles
            "Core vocabulary order is deterministic across storage adapters"

        Expect.isTrue
            (person.Roles
             |> List.forall (fun value -> value.Installation && value.CaseCount = 0L))
            "Installation flags are not confused with case counts"

        Expect.equal
            person.State
            AccountState.Active
            "Role assignment state is computed once in the core"
    }
