/// Write authority comes from accepted person history. Tampered `actors` and `grants` rows must not
/// grant, keep or restore authority, and must not satisfy the last-Owner rule.
module ClaimGrind.IntegrationTests.AuthorityProjectionTamperTests

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private principal =
    PrincipalKey.human "https://issuer.example/" "projection-target"
    |> Result.defaultWith (string >> invalidOp)

let private sql (database: PostgresFixture.Database) statement parameters =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! changed = DatabaseSession.execute connection statement parameters token
        Expect.equal changed 1 "The tamper changes exactly one projection row"
    }

let private scalar<'value> (database: PostgresFixture.Database) statement parameters =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! rows = DatabaseSession.rows connection statement parameters token
        return DatabaseSession.value<'value> 0 (List.exactlyOne rows)
    }

[<NoEquality; NoComparison>]
type private Setup =
    {
        Owner: ServiceContext
        Person: ServiceContext
        PersonId: Guid
        CaseA: CaseId
        CaseB: CaseId
    }

/// The person holds CASE_HANDLER on case A only. Later person changes carry no grant delta, so the
/// case A grant is older than the latest accepted person change.
let private setup (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture

        let opened number name =
            task {
                let! outcome =
                    ApprovedService.executeSubmission
                        owner
                        (request
                            fixture
                            number
                            name
                            0L
                            "case.open"
                            (Submissions.fields (RegistrationInput.values registration)))
                        token

                return (caseReceipt (accepted outcome)).CaseId
            }

        let! caseA = opened 10 "synthetic-a"
        let! caseB = opened 11 "synthetic-b"

        let! submission =
            personSubmission
                fixture.Store
                (id fixture 20)
                principal
                None
                "people.register"
                (Submissions.profile DomainInputs.actorProfile)

        let! registered = ApprovedService.executeSubmission owner submission token
        acceptedPeople registered

        let! granted =
            grant
                owner
                (id fixture 21)
                principal
                {
                    Role = Role.CaseHandler
                    Scope = GrantTarget.caseId caseA
                }
                true

        acceptedPeople granted

        for number, taskName in [ 22, "people.disable"; 23, "people.enable" ] do
            let! submission =
                personSubmission fixture.Store (id fixture number) principal None taskName Map.empty

            let! changed = ApprovedService.executeSubmission owner submission token
            acceptedPeople changed

        let! personId =
            scalar<Guid>
                database
                "SELECT actor_id FROM claimgrind.actors WHERE principal_key=$1"
                [| box (PrincipalKey.naturalKey principal) |]

        let! _ = verified database

        return
            {
                Owner = owner
                Person = core fixture principal
                PersonId = personId
                CaseA = caseA
                CaseB = caseB
            }
    }

let private addNote (database: PostgresFixture.Database) actor number caseId =
    ApprovedService.executeSubmission
        actor
        (Submissions.createRaw
            "note.add"
            (id database.Fixture number)
            (OperationBinding.Note(CaseSelector.Id caseId, None))
            (Map.ofList
                [
                    TaskInputId.Target InputTarget.NoteText, SubmissionValue.Text "Synthetic note"
                ]))
        token

let private refusedAsIntegrity (reply: ExecuteReply) message =
    match reply.Outcome with
    | ExecuteResult.Failed CoreFault.StoreIntegrityError -> ()
    | other -> failtestf "%s: expected an integrity failure, got %A" message other

/// The tampered row points at the person's own genuine grant effect, so effect references and
/// position ranges alone cannot tell it apart.
let private injectGrant database setup role (caseId: CaseId option) =
    task {
        let! changed =
            PostgresFixture.forced
                database
                "INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT actor_id,$2,$3,granted_sequence,granted_effect_index FROM claimgrind.grants WHERE actor_id=$1 AND role='CASE_HANDLER'"
                [|
                    box setup.PersonId
                    box (Role.token role)
                    DatabaseSession.parameter (caseId |> Option.map CaseId.value)
                |]

        Expect.equal changed 1 "The tamper adds exactly one projection row"
    }

let private injectedInstallationGrant database =
    task {
        let! setup = setup database
        do! injectGrant database setup Role.Owner None

        // The fixture's own review read would already refuse the tampered target, so the
        // submission names the projected revision directly.
        let! revision =
            scalar<int64>
                database
                "SELECT revision FROM claimgrind.actors WHERE actor_id=$1"
                [| box setup.PersonId |]

        let! reply =
            ApprovedService.executeSubmission
                setup.Person
                (Submissions.create
                    "people.grant"
                    (id database.Fixture 30)
                    (Binding.People(
                        ActorId.create setup.PersonId |> Option.get,
                        Revision.create revision |> Option.get
                    ))
                    (Submissions.grant
                        {
                            Role = Role.Auditor
                            Scope = GrantTarget.Installation
                        }))
                token

        refusedAsIntegrity reply "An injected installation Owner grant cannot authorize a write"
    }

let private injectedCaseGrant database =
    task {
        let! setup = setup database
        do! injectGrant database setup Role.CaseHandler (Some setup.CaseB)
        let! reply = addNote database setup.Person 30 setup.CaseB

        refusedAsIntegrity
            reply
            "An injected case grant beside a genuine one cannot authorize a write"
    }

let private deletedGrant database =
    task {
        let! setup = setup database

        do!
            sql
                database
                "DELETE FROM claimgrind.grants WHERE actor_id=$1 AND role='CASE_HANDLER' AND case_id=$2"
                [| box setup.PersonId; box (CaseId.value setup.CaseA) |]

        let! reply = addNote database setup.Person 30 setup.CaseA
        refusedAsIntegrity reply "A deleted grant row is a projection fault, not a refusal"
    }

/// Re-enabling moves the credential cutoff forward; restoring the registration cutoff would
/// re-admit credentials issued before the person was disabled.
let private alteredCredentialCutoff database =
    task {
        let! setup = setup database

        do!
            sql
                database
                "UPDATE claimgrind.actors SET credential_cutoff=(SELECT recorded_at FROM claimgrind.ledger WHERE operation_id=$2) WHERE actor_id=$1"
                [| box setup.PersonId; box (id database.Fixture 20) |]

        let! reply = addNote database setup.Person 30 setup.CaseA
        refusedAsIntegrity reply "An altered credential cutoff cannot be used for a write"
    }

/// A tampered person is reported once, naming only the person, however often their requests fail.
let private divergedPersonReportedOnce (database: PostgresFixture.Database) =
    task {
        let! setup = setup database
        let reported = Collections.Concurrent.ConcurrentQueue<SecurityObservation>()

        use _subscription =
            SecurityEvents.subscribe (fun observation ->
                // Other tests tamper with their own people in this process at the same time.
                if
                    observation.Event = SecurityEvent.PersonDiverged
                    && List.contains
                        (SecurityEventDetail.Person setup.PersonId)
                        observation.Details
                then
                    reported.Enqueue observation)

        do!
            sql
                database
                "UPDATE claimgrind.actors SET credential_cutoff=(SELECT recorded_at FROM claimgrind.ledger WHERE operation_id=$2) WHERE actor_id=$1"
                [| box setup.PersonId; box (id database.Fixture 20) |]

        let! first = addNote database setup.Person 30 setup.CaseA
        refusedAsIntegrity first "The tampered person's first request is refused"
        let! second = addNote database setup.Person 31 setup.CaseA
        refusedAsIntegrity second "The tampered person's next request is refused"

        Expect.equal
            (reported.ToArray() |> Array.map _.Details)
            [| [ SecurityEventDetail.Person setup.PersonId ] |]
            "The divergence is reported once and names only the person"
    }

/// The genuine Owner is the only enabled human Owner in accepted history. An injected Owner row
/// for another person must not let the genuine Owner remove their own Owner grant.
let private injectedOwnerDoesNotCount database =
    task {
        let! setup = setup database
        do! injectGrant database setup Role.Owner None

        let! reply =
            grant
                setup.Owner
                (id database.Fixture 30)
                database.Fixture.Owner
                {
                    Role = Role.Owner
                    Scope = GrantTarget.Installation
                }
                false

        match reply.Outcome with
        | ExecuteResult.Rejected(Refusal.People PeopleRefusal.LastOwner)
        | ExecuteResult.Failed CoreFault.StoreIntegrityError -> ()
        | other -> failtestf "The last genuine Owner must remain: %A" other
    }

/// Storage refuses a grant row that cites anything but an accepted change of its own person.
let private foreignEffectRefused (database: PostgresFixture.Database) =
    task {
        let! setup = setup database

        let attempt statement =
            task {
                use! connection = database.OwnerSource.OpenConnectionAsync()

                try
                    let! _ =
                        DatabaseSession.execute connection statement [| box setup.PersonId |] token

                    return None
                with :? Npgsql.PostgresException as error ->
                    return Some(error.SqlState, error.ConstraintName)
            }

        let refused = Some("CC004", "grant_cites_own_person")

        let! ownerEffect =
            attempt
                "INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT $1,'OWNER',NULL,g.granted_sequence,g.granted_effect_index FROM claimgrind.grants g WHERE g.actor_id<>$1 AND g.role='OWNER'"

        Expect.equal ownerEffect refused "Another person's grant effect cannot be cited"

        let! caseEffect =
            attempt
                "INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT $1,'OWNER',NULL,e.operation_sequence,e.effect_index FROM claimgrind.ledger_effects e WHERE e.part_kind<>'PERSON' LIMIT 1"

        Expect.equal caseEffect refused "A case effect cannot be cited"

        let! moved =
            attempt
                "UPDATE claimgrind.grants g SET granted_sequence=o.granted_sequence,granted_effect_index=o.granted_effect_index FROM claimgrind.grants o WHERE g.actor_id=$1 AND o.actor_id<>$1 AND o.role='OWNER'"

        Expect.equal moved refused "A grant cannot be moved to another person's effect"

        let! otherRole =
            attempt
                "INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT $1,'OWNER',NULL,granted_sequence,granted_effect_index FROM claimgrind.grants WHERE actor_id=$1"

        Expect.equal otherRole refused "The cited change grants another role"

        let! otherCase =
            attempt
                $"INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT $1,role,'{CaseId.value setup.CaseB}',granted_sequence,granted_effect_index FROM claimgrind.grants WHERE actor_id=$1"

        Expect.equal otherCase refused "The cited change grants the role on another case"

        let! noGrant =
            attempt
                "UPDATE claimgrind.grants g SET granted_sequence=e.operation_sequence,granted_effect_index=e.effect_index FROM claimgrind.ledger_effects e WHERE g.actor_id=$1 AND e.part_kind='PERSON' AND e.part_id=$1 AND e.revision=(SELECT max(revision) FROM claimgrind.ledger_effects WHERE part_kind='PERSON' AND part_id=$1)"

        Expect.equal noGrant refused "The cited change of the person grants nothing"

        let! same = attempt "UPDATE claimgrind.grants SET role=role WHERE actor_id=$1"

        Expect.isNone same "A row equal to a grant its change records is stored"

        let! revoked =
            grant
                setup.Owner
                (id database.Fixture 30)
                principal
                {
                    Role = Role.CaseHandler
                    Scope = GrantTarget.caseId setup.CaseA
                }
                false

        acceptedPeople revoked

        let! revoking =
            attempt
                $"INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT $1,'CASE_HANDLER','{CaseId.value setup.CaseA}',e.operation_sequence,e.effect_index FROM claimgrind.ledger_effects e JOIN claimgrind.ledger l ON l.sequence=e.operation_sequence WHERE l.operation_id='{id database.Fixture 30}' AND e.part_kind='PERSON'"

        Expect.equal revoking refused "A change that revokes the role does not grant it"
    }

let private failedAsIntegrity outcome message =
    match outcome with
    | Outcome.Failed CoreFault.StoreIntegrityError -> ()
    | other -> failtestf "%s: expected an integrity failure, got %A" message other

/// Reads first warm the fold cache, so detection after the tamper cannot come from a cold refold.
let private injectedCaseGrantRead database =
    task {
        let! setup = setup database
        let! before = Service.get setup.Person { Target = CaseSelector.Id setup.CaseA } token

        match before with
        | Outcome.Succeeded _ -> ()
        | other -> failtestf "The genuine grant reads case A: %A" other

        let! hidden = Service.get setup.Person { Target = CaseSelector.Id setup.CaseB } token

        Expect.equal
            hidden
            (Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable))
            "Case B is not readable before the tamper"

        do! injectGrant database setup Role.CaseHandler (Some setup.CaseB)
        let! read = Service.get setup.Person { Target = CaseSelector.Id setup.CaseB } token
        failedAsIntegrity read "An injected case grant cannot authorize a read"

        let! listed =
            Service.list setup.Person (Inputs.caseListPage { AfterCursor = None; Limit = 50 }) token

        failedAsIntegrity listed "An injected case grant cannot widen a case list"
    }

let private injectedInstallationGrantContext database =
    task {
        let! setup = setup database
        let! before = Service.context setup.Person () token

        match before with
        | Outcome.Succeeded _ -> ()
        | other -> failtestf "The genuine person has a context: %A" other

        do! injectGrant database setup Role.Owner None
        let! context = Service.context setup.Person () token

        failedAsIntegrity
            context
            "An injected installation grant cannot shape the requester context"
    }

let private assignees setup caseId =
    Service.assignees
        setup.Owner
        {
            Target = CaseSelector.Id caseId
            AfterCursor = None
            Limit = 50
        }
        token

let private offered setup caseId =
    task {
        match! assignees setup caseId with
        | Outcome.Succeeded page -> return page.Items |> List.map _.ActorId
        | other -> return failtestf "Assignee candidates: %A" other
    }

/// An injected grant must not make a person an offered assignee for another case.
let private injectedAssigneeCandidate database =
    task {
        let! setup = setup database
        let person = ActorId.create setup.PersonId |> Option.get
        let! forA = offered setup setup.CaseA
        let! forB = offered setup setup.CaseB
        Expect.contains forA person "The genuine grant offers the person for case A"
        Expect.isFalse (List.contains person forB) "The person is not offered for case B"

        do! injectGrant database setup Role.CaseHandler (Some setup.CaseB)
        let! tampered = assignees setup setup.CaseB
        failedAsIntegrity tampered "An injected grant cannot offer an assignee"
    }

/// Genuine later changes extend the cached fold instead of being mistaken for tampering.
let private genuineChangesAfterCachedFold database =
    task {
        let! setup = setup database
        let! _ = Service.get setup.Person { Target = CaseSelector.Id setup.CaseA } token

        let! revoked =
            grant
                setup.Owner
                (id database.Fixture 30)
                principal
                {
                    Role = Role.CaseHandler
                    Scope = GrantTarget.caseId setup.CaseA
                }
                false

        acceptedPeople revoked
        let! read = Service.get setup.Person { Target = CaseSelector.Id setup.CaseA } token

        match read with
        | Outcome.Rejected _ -> ()
        | other -> failtestf "A genuine revocation removes the read: %A" other

        let! _ = verified database
        ()
    }

/// Whether anyone was ever registered comes from accepted history: emptying the people projection
/// must not reopen the provisioning of a first Owner.
let private emptiedPeopleProjection (database: PostgresFixture.Database) =
    task {
        let! _ = setup database

        let! _ =
            PostgresFixture.forced
                database
                "DELETE FROM claimgrind.grants; DELETE FROM claimgrind.actors"
                [||]

        let intruder =
            PrincipalKey.human "https://issuer.example/" "second-first-owner"
            |> Result.defaultWith (string >> invalidOp)

        let! outcome =
            Service.provisionOwner
                (operatorCore database.Fixture intruder)
                (id database.Fixture 40)
                DomainInputs.ownerProfile
                []
                token

        match outcome with
        | Ok(Verdict.Proceed _) -> failtest "A second first Owner was provisioned"
        | _ -> ()
    }

[<Tests>]
let tests =
    testList
        "PostgreSQL authority against tampered access projections"
        [
            testCaseAsync
                "an injected installation grant is refused"
                (run injectedInstallationGrant)
            testCaseAsync
                "an injected case grant beside a genuine one is refused"
                (run injectedCaseGrant)
            testCaseAsync "a deleted grant row is refused" (run deletedGrant)
            testCaseAsync "an altered credential cutoff is refused" (run alteredCredentialCutoff)
            testCaseAsync
                "a tampered person is reported once, by person only"
                (run divergedPersonReportedOnce)
            testCaseAsync
                "an injected Owner does not satisfy the last-Owner rule"
                (run injectedOwnerDoesNotCount)
            testCaseAsync
                "an injected case grant cannot authorize a read"
                (run injectedCaseGrantRead)
            testCaseAsync
                "an injected installation grant cannot shape the requester context"
                (run injectedInstallationGrantContext)
            testCaseAsync
                "an injected grant cannot offer an assignee"
                (run injectedAssigneeCandidate)
            testCaseAsync
                "storage refuses a grant its cited change does not record"
                (run foreignEffectRefused)
            testCaseAsync "genuine changes extend a cached fold" (run genuineChangesAfterCachedFold)
            testCaseAsync
                "an emptied people projection does not reopen provisioning"
                (run emptiedPeopleProjection)
        ]
