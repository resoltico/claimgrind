module ClaimGrind.IntegrationTests.LedgerFindingScenarios

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport
open ClaimGrind.IntegrationTests.VerificationScenarioInputs

let private corruption expected statement database =
    task {
        let! _ = populated database
        do! guardedSql database statement [||]
        do! finding expected database
    }

let internal link database =
    corruption
        VerificationFinding.Link
        "UPDATE claimgrind.ledger SET previous_hash=set_byte(previous_hash,0,(get_byte(previous_hash,0)+1)%256) WHERE sequence=4"
        database

let internal operationEffectGroup database =
    corruption
        VerificationFinding.PayloadFormat
        "DELETE FROM claimgrind.ledger_effects WHERE operation_sequence=1 AND effect_index=0"
        database

let internal entryHash database =
    corruption
        VerificationFinding.PayloadFormat
        "UPDATE claimgrind.ledger SET entry_hash=set_byte(entry_hash,0,(get_byte(entry_hash,0)+1)%256) WHERE sequence=4"
        database

let internal commitment database =
    corruption
        VerificationFinding.PayloadFormat
        "UPDATE claimgrind.ledger_compartments SET nonce=set_byte(nonce,0,(get_byte(nonce,0)+1)%256) WHERE operation_sequence=4"
        database

let internal format (database: PostgresFixture.Database) =
    task {
        let! _ = populated database

        do!
            rewrite database (CaseFixtures.sequence 4L) (fun value ->
                let content = value.Root.Structure.Compartments |> List.exactlyOne
                let nonce = Compartment.content content |> Option.get |> fst

                let changed =
                    Compartment.seal content.Descriptor nonce [| 0x7Fuy |]
                    |> Result.defaultWith (string >> failtest)

                OperationRoot.append
                    value.Root.Header
                    value.Root.Structure.Task
                    value.Root.Structure.Binding
                    value.Root.Structure.Retained
                    value.Root.Structure.Effects
                    [ changed ]
                |> Result.defaultWith (string >> failtest))

        do! finding VerificationFinding.PayloadFormat database
    }

let private close (database: PostgresFixture.Database) actor =
    task {
        let! reply =
            ApprovedService.executeSubmission
                actor
                (((request
                    (database.Fixture)
                    (11)
                    ("synthetic-a")
                    (1L)
                    "case.close"
                    (CaseTransitionInputs.closed))))
                token

        return accepted reply
    }

let internal revision (database: PostgresFixture.Database) =
    task {
        let! actor = populated database
        let! receipt = close database actor

        do!
            rewrite database receipt.Position.Sequence (fun value ->
                let request, snapshot = livePayload (CaseFixtures.reference "synthetic-a") value

                updateCase
                    (Submissions.createRaw
                        (TaskId.token request.Task)
                        request.OperationId
                        (OperationBinding.Case(caseTarget database.Fixture "synthetic-a", 2L, None))
                        request.Envelope.Inputs)
                    { snapshot with
                        Revision = CaseFixtures.revision 3L
                    }
                    value)

        do! finding VerificationFinding.RevisionSequence database
    }

let internal start (database: PostgresFixture.Database) =
    task {
        let! _ = populated database

        do!
            rewrite database (CaseFixtures.sequence 4L) (fun value ->
                let root = value.Root

                // Retain the first case effect and rebuild the commitment with a different opening identity.
                rehashed
                    { root.Header with
                        OperationId = CaseFixtures.operationId (id database.Fixture 12)
                    }
                    root.Structure.Task
                    root.Structure.Binding
                    root.Structure.Retained
                    root.Structure.Effects
                    root.Structure.Compartments)

        do! finding VerificationFinding.HistoryStart database
    }

let internal stateSequence (database: PostgresFixture.Database) =
    task {
        let! actor = populated database

        let! granted =
            grant
                actor
                (id database.Fixture 30)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted
        let! receipt = close database actor

        do!
            rewrite database receipt.Position.Sequence (fun value ->
                let request, snapshot = livePayload (CaseFixtures.reference "synthetic-a") value

                updateCase
                    (Submissions.createRaw
                        "case.reinstate"
                        request.OperationId
                        request.Envelope.Binding
                        (Map.ofList
                            [
                                Submissions.input InputTarget.Reason,
                                SubmissionValue.Text "Confirmed"
                            ]))
                    snapshot
                    value)

        do! finding VerificationFinding.StateSequence database
    }

let internal erasure (database: PostgresFixture.Database) =
    task {
        let! actor = populated database
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! original =
            DatabaseSession.rows
                connection
                "SELECT payload,nonce,nonce_fingerprint FROM claimgrind.ledger_compartments WHERE operation_sequence=4"
                [||]
                token

        let protectedBytes = List.exactlyOne original

        let! granted =
            grant
                actor
                (id database.Fixture 30)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted

        let! erased =
            ApprovedService.executeSubmission
                actor
                (((request (database.Fixture) (31) ("synthetic-a") (1L) "case.erase" (Map.empty))))
                token

        accepted erased |> ignore
        let! _ = verified database

        do!
            guardedSql
                database
                "UPDATE claimgrind.ledger_compartments SET payload=$1,nonce=$2,nonce_fingerprint=$3 WHERE operation_sequence=4"
                protectedBytes

        do! finding VerificationFinding.ErasureIncomplete database
    }

let internal missingPayload (database: PostgresFixture.Database) =
    task {
        let! _ = populated database

        do!
            guardedSql
                database
                "UPDATE claimgrind.ledger_compartments SET payload=NULL,nonce=NULL,nonce_fingerprint=NULL WHERE operation_sequence=4"
                [||]

        do! finding VerificationFinding.PayloadWithoutErasure database
    }

let internal people (database: PostgresFixture.Database) =
    task {
        let! actor = populated database

        let! reply =
            grant
                actor
                (id database.Fixture 20)
                database.Fixture.Owner
                {
                    Role = Role.CaseReader
                    Scope = GrantTarget.Installation
                }
                true

        let receipt = accepted reply

        do!
            rewrite
                database
                receipt.Position.Sequence
                (updatePeople "people.disable" Map.empty (fun person ->
                    { person with Enabled = false }))

        do! finding VerificationFinding.StateSequence database
    }

let internal executor (database: PostgresFixture.Database) =
    task {
        let! _ = populated database

        do!
            rewrite
                database
                (CaseFixtures.sequence 4L)
                (executor (CaseFixtures.actorId (id database.Fixture 99)))

        do! finding VerificationFinding.ActorNotEnabled database
    }

let internal human (database: PostgresFixture.Database) =
    task {
        let! actor = populated database

        let service =
            PrincipalKey.service "https://issuer.example/" "service"
            |> Result.defaultWith (string >> failtest)

        do! register database.Fixture actor 30 service

        let! grant =
            grant
                actor
                (id database.Fixture 31)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople grant

        let! voided =
            ApprovedService.executeSubmission
                actor
                (((request
                    (database.Fixture)
                    (32)
                    ("synthetic-a")
                    (1L)
                    "case.void"
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.Reason,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text(
                                "Entered in error"
                            )
                        ]))))
                token

        do!
            rewrite
                database
                (accepted voided).Position.Sequence
                (VerificationScenarioInputs.executor (CaseFixtures.actorId (id database.Fixture 30)))

        do! finding VerificationFinding.HumanRequired database
    }

let internal owner (database: PostgresFixture.Database) =
    task {
        let! actor = populated database
        let reader = target "reader"
        do! register database.Fixture actor 30 reader

        let! changed =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (database.Fixture.Store)
                        ((id database.Fixture 31))
                        (reader)
                        (None)
                        "people.disable"
                        (Map.empty)

                return! ApprovedService.executeSubmission (actor) submission (token)
            })

        do!
            rewrite
                database
                (accepted changed).Position.Sequence
                (VerificationScenarioInputs.executor (CaseFixtures.actorId (id database.Fixture 30)))

        do! finding VerificationFinding.OwnerRequired database
    }

let internal caseProjection (database: PostgresFixture.Database) =
    task {
        let! _ = populated database

        do!
            sql
                database
                "UPDATE claimgrind.cases SET snapshot=set_byte(snapshot,0,0) WHERE snapshot IS NOT NULL"
                [||]

        do! finding VerificationFinding.CaseProjection database
    }

let internal peopleProjection (database: PostgresFixture.Database) =
    task {
        let! _ = populated database
        do! sql database "DELETE FROM claimgrind.grants WHERE role='CASE_HANDLER'" [||]
        do! finding VerificationFinding.PeopleProjection database
    }

let internal head (database: PostgresFixture.Database) =
    task {
        let! _ = populated database

        do!
            sql
                database
                "UPDATE claimgrind.ledger_head SET entry_hash=set_byte(entry_hash,0,(get_byte(entry_hash,0)+1)%256)"
                [||]

        do! finding VerificationFinding.Head database
    }

let internal expected (database: PostgresFixture.Database) =
    task {
        let! _ = populated database
        let! position = verified database

        let! current =
            LedgerAdministration.head database.AdminSource database.MasterKey token

        let checkpoint =
            InstallationCheckpoint.create
                current.InstallationId
                { position with
                    EntryHash = EntryHash.zero
                }
                current.ExpiredBefore
            |> Option.get

        let! result =
            Verification.verify
                database.AdminSource
                database.MasterKey
                (Some checkpoint)
                None
                System.DateTimeOffset.UtcNow
                token

        Expect.equal
            result
            (VerificationResult.Diverged
                {
                    Sequence = Some position.Sequence
                    Finding = VerificationFinding.ExpectedPosition
                    Attachment = None
                })
            "External checkpoint differs"
    }

let private indexFinding expected statement database =
    task {
        let! _ = populated database
        do! sql database statement [||]
        do! finding expected database
    }

let private payableIndexFinding expected statement database =
    task {
        let! actor = populated database

        let! decided =
            ApprovedService.executeSubmission
                actor
                (((request
                    (database.Fixture)
                    (11)
                    ("synthetic-a")
                    (1L)
                    "case.decide"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        DecisionInput.values (DomainInputs.decision)
                    )))))
                token

        accepted decided |> ignore
        let! _ = verified database
        do! sql database statement [||]
        do! finding expected database
    }

let internal profileProjection (database: PostgresFixture.Database) =
    task {
        let! _ = populated database

        do!
            sql
                database
                "UPDATE claimgrind.actors SET display_name='Wrong projection' WHERE actor_id=$1"
                [| box (id database.Fixture 1) |]

        do! finding VerificationFinding.PeopleProfileProjection database
    }

let internal findingCases =
    [
        VerificationFinding.Link, link
        VerificationFinding.PayloadFormat, operationEffectGroup
        VerificationFinding.PayloadFormat, entryHash
        VerificationFinding.PayloadFormat, commitment
        VerificationFinding.PayloadFormat, format
        VerificationFinding.RevisionSequence, revision
        VerificationFinding.HistoryStart, start
        VerificationFinding.StateSequence, stateSequence
        VerificationFinding.ErasureIncomplete, erasure
        VerificationFinding.PayloadWithoutErasure, missingPayload
        VerificationFinding.PeopleProfileProjection, profileProjection
        VerificationFinding.StateSequence, people
        VerificationFinding.ActorNotEnabled, executor
        VerificationFinding.HumanRequired, human
        VerificationFinding.OwnerRequired, owner
        VerificationFinding.CaseProjection, caseProjection
        VerificationFinding.CaseStatusProjection,
        indexFinding
            VerificationFinding.CaseStatusProjection
            "UPDATE claimgrind.cases SET status='CLOSED'"
        VerificationFinding.CaseProgressProjection,
        indexFinding
            VerificationFinding.CaseProgressProjection
            "UPDATE claimgrind.cases SET progress='PAID'"
        VerificationFinding.CaseChangedAtProjection,
        indexFinding
            VerificationFinding.CaseChangedAtProjection
            "UPDATE claimgrind.cases SET changed_at=changed_at+interval '1 second'"
        VerificationFinding.CaseSearchProjection,
        indexFinding
            VerificationFinding.CaseSearchProjection
            "UPDATE claimgrind.cases SET search_text='tampered'"
        VerificationFinding.CaseWorkProjection,
        indexFinding
            VerificationFinding.CaseWorkProjection
            "UPDATE claimgrind.cases SET follow_up=DATE '2027-12-31'"
        VerificationFinding.CaseReceivedOnProjection,
        indexFinding
            VerificationFinding.CaseReceivedOnProjection
            "UPDATE claimgrind.cases SET received_on=DATE '2026-08-04'"
        VerificationFinding.CaseClaimedAmountProjection,
        indexFinding
            VerificationFinding.CaseClaimedAmountProjection
            "UPDATE claimgrind.cases SET claimed_amount=1"
        VerificationFinding.CaseClaimedCurrencyProjection,
        indexFinding
            VerificationFinding.CaseClaimedCurrencyProjection
            "UPDATE claimgrind.cases SET claimed_currency='USD'"
        VerificationFinding.CasePayableAmountProjection,
        payableIndexFinding
            VerificationFinding.CasePayableAmountProjection
            "UPDATE claimgrind.cases SET payable_amount=1"
        VerificationFinding.CasePayableCurrencyProjection,
        payableIndexFinding
            VerificationFinding.CasePayableCurrencyProjection
            "UPDATE claimgrind.cases SET payable_currency='USD'"

        VerificationFinding.PeopleProjection, peopleProjection
        VerificationFinding.Head, head
        VerificationFinding.ExpectedPosition, expected
    ]
