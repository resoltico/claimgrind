module ClaimGrind.IntegrationTests.ProjectionRebuildTests

open System
open System.Threading
open Expecto
open ClaimGrind.RecordFormat
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private rows (database: PostgresFixture.Database) table =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        return!
            DatabaseSession.rows
                connection
                ("SELECT row_to_json(t)::text FROM claimgrind." + table + " t ORDER BY 1")
                [||]
                token
    }

let private seeded database =
    task {
        let! actor = populated database

        let! work =
            ApprovedService.executeSubmission
                actor
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    (id database.Fixture 100)
                    (ClaimGrind.Application.Contracts.OperationBinding.Work(
                        (caseTarget database.Fixture "synthetic-a"),
                        (0L)
                    ))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Responsible =
                                WorkValue.Set(
                                    ActorId.format (CaseFixtures.actorId (id database.Fixture 1))
                                )
                            Summary = WorkValue.Set "Await the report"
                        }
                    )))
                token

        accepted work |> ignore

        let reminderRequest =
            (ClaimGrind.TestSupport.Submissions.createRaw)
                "reminder.create"
                (id database.Fixture 101)
                (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                    (caseTarget database.Fixture "synthetic-a"),
                    None
                ))
                (ClaimGrind.TestSupport.Submissions.reminderPlan
                    ("Request the report")
                    ("2027-12-31"))

        let! reminder = ApprovedService.executeSubmission actor reminderRequest token

        accepted reminder |> ignore

        let! checkpoint = checkpoint database
        return actor, checkpoint
    }

let private repairs database =
    task {
        let! _, checkpoint = seeded database
        do! enterMaintenance database
        let! ledger = rows database "ledger"
        do! sql database "UPDATE claimgrind.cases SET status='CLOSED'" [||]
        do! sql database "UPDATE claimgrind.actors SET enabled=false" [||]
        do! sql database "DELETE FROM claimgrind.grants" [||]

        let! result =
            ProjectionRebuild.rebuild
                database.AdminSource
                database.MasterKey
                checkpoint
                (MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get)
                token

        match result with
        | Error error -> failtestf "Expected reconstruction: %A" error
        | Ok report ->
            Expect.equal report.Position checkpoint.Position "Rebuild does not append"

            Expect.isSome
                report.PreviousDivergence
                "Pre-rebuild divergence is retained in the report"

        let! current = verified database
        Expect.equal current checkpoint.Position "All projections agree after reconstruction"

        let! returned =
            Service.get
                (core database.Fixture database.Fixture.Owner)
                {
                    Target = caseTarget database.Fixture "synthetic-a"
                }
                token

        match returned with
        | Outcome.Succeeded current ->
            Expect.equal
                current.Work.Responsible
                (Some
                    {
                        ActorId = CaseFixtures.actorId (id database.Fixture 1)
                        DisplayName =
                            DisplayName.Named(
                                PartyName.parse DomainInputs.ownerProfile.DisplayName
                                |> Result.defaultWith (string >> failtest)
                            )
                        PrincipalKind = PrincipalKind.Human
                        Availability = ActorAvailability.Available
                    })
                "Actor rows and people are restored before referenced case work"

            Expect.equal
                current.Work.NextReminderDate
                (Some(DomainInputs.date "2027-12-31"))
                "Planned date survives replacement"
        | _ -> failtest "Rebuilt work must remain readable"

        let! unchanged = rows database "ledger"
        Expect.equal unchanged ledger "Every ledger byte remains unchanged"
    }

let private checkpointRefusal database =
    task {
        let! _, checkpoint = seeded database
        do! enterMaintenance database
        do! sql database "UPDATE claimgrind.cases SET status='CLOSED'" [||]
        let! before = rows database "cases"

        let wrong =
            InstallationCheckpoint.create
                checkpoint.InstallationId
                { checkpoint.Position with
                    EntryHash = EntryHash.zero
                }
                checkpoint.ExpiredBefore
            |> Option.get

        let! refused =
            ProjectionRebuild.rebuild
                database.AdminSource
                database.MasterKey
                wrong
                (MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get)
                token

        Expect.equal
            (refused |> Result.map ignore)
            (Error
                {
                    Sequence = Some checkpoint.Position.Sequence
                    Finding = VerificationFinding.ExpectedPosition
                    Attachment = None
                })
            "An untrusted checkpoint cannot authorize replacement"

        let! after = rows database "cases"
        Expect.equal after before "Refusal leaves even the damaged projection unchanged"
    }

let private readerSnapshot database =
    task {
        let! _, checkpoint = seeded database
        do! enterMaintenance database
        use! reader = database.OwnerSource.OpenConnectionAsync()

        use! transaction =
            reader.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead)

        let! _ =
            DatabaseSession.rows reader "SELECT sequence FROM claimgrind.ledger_head" [||] token
        // The snapshot exists but has never accessed the projection table.
        do! sql database "UPDATE claimgrind.cases SET status='CLOSED'" [||]

        let! rebuilt =
            ProjectionRebuild.rebuild
                database.AdminSource
                database.MasterKey
                checkpoint
                (MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get)
                token

        Expect.isOk rebuilt "Rebuild repairs the later projection damage"

        let! oldRows =
            DatabaseSession.rows reader "SELECT status FROM claimgrind.cases" [||] token

        Expect.equal oldRows.Length 1 "An older reader must not see a TRUNCATE-induced empty table"

        Expect.equal
            (DatabaseSession.value<string> 0 oldRows.Head)
            "OPENED"
            "The original committed reader snapshot is coherent"

        do! transaction.RollbackAsync token
    }

let private erasedIdentity database =
    task {
        let! actor, _ = seeded database

        let! permission =
            grant
                actor
                (id database.Fixture 102)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        match permission.Outcome with
        | ExecuteResult.Accepted _ -> acceptedPeople permission
        | _ -> failtestf "Erasure grant refused: %A" permission

        let! erased =
            ApprovedService.executeSubmission
                actor
                (((request (database.Fixture) (103) ("synthetic-a") (1L) "case.erase" (Map.empty))))
                token

        let erased = accepted erased |> caseReceipt
        do! enterMaintenance database
        let! checkpoint = checkpoint database

        do!
            DatabaseScenarios.exec
                database
                [|
                    "pg_dump"
                    "-U"
                    "postgres"
                    "-d"
                    "postgres"
                    "--exclude-schema=claimgrind_restore_provider"
                    "-f"
                    "/tmp/foundation-erased.sql"
                |]

        do! sql database "DROP SCHEMA claimgrind CASCADE" [||]
        do! sql database "DROP EXTENSION pg_trgm" [||]

        let! absentModule =
            DatabaseSession.read database.OwnerSource token (fun connection ->
                DatabaseSession.rows
                    connection
                    "SELECT EXISTS(SELECT FROM pg_extension WHERE extname='pg_trgm')"
                    [||]
                    token)

        Expect.isFalse
            (DatabaseSession.value<bool> 0 absentModule.Head)
            "Restore cannot reuse an installed extension"

        do!
            DatabaseScenarios.exec
                database
                [|
                    "psql"
                    "-U"
                    "postgres"
                    "-d"
                    "postgres"
                    "-v"
                    "ON_ERROR_STOP=1"
                    "-f"
                    "/tmp/foundation-erased.sql"
                |]

        let! restoredModule =
            DatabaseSession.read database.OwnerSource token (fun connection ->
                DatabaseSession.rows
                    connection
                    "SELECT extversion FROM pg_extension WHERE extname='pg_trgm'"
                    [||]
                    token)

        Expect.equal
            (restoredModule |> List.map (DatabaseSession.value<string> 0))
            [ "1.6" ]
            "Full dump restores the required module before its dependent indexes"

        let! restored =
            Verification.verify
                database.AdminSource
                database.MasterKey
                (Some checkpoint)
                None
                System.DateTimeOffset.UtcNow
                token

        Expect.equal
            restored
            (VerificationResult.Verified(checkpoint.Position, []))
            "A real full restore preserves accepted writes, erasure and controls"

        do! sql database "DELETE FROM claimgrind.grants WHERE case_id IS NOT NULL" [||]
        do! sql database "DELETE FROM claimgrind.reminders" [||]
        do! sql database "DELETE FROM claimgrind.case_work" [||]
        do! sql database "DELETE FROM claimgrind.cases" [||]

        let! result =
            ProjectionRebuild.rebuild
                database.AdminSource
                database.MasterKey
                checkpoint
                (MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get)
                token

        Expect.isOk result "Retained OPEN identity reconstructs erased cases"

        let! returned =
            Service.get
                actor
                {
                    Target = CaseSelector.Reference(CaseReference.format erased.Reference)
                }
                token

        match returned with
        | Outcome.Succeeded view ->
            Expect.equal
                view.Snapshot.CaseId
                (CaseFixtures.caseId (id database.Fixture 10))
                "The original creation identity survives"

            Expect.equal
                (CaseReference.format view.Snapshot.Reference)
                (CaseReference.format erased.Reference)
                "The original reference spelling survives"

            Expect.equal
                view.Snapshot.State
                CaseState.Erased
                "Rebuild recreates no erased business content"
        | _ -> failtest "Erased identity read control"

        let! _ = verified database
        return ()
    }

let private databaseCommands database =
    task {
        let! _, checkpoint = seeded database
        let directory = PrivateTestPaths.newPrivateDirectory "claimgrind-replay-command-"

        let mutable completed = false

        try
            let connection =
                AdministrationProcess.privateText
                    directory
                    "connection"
                    (PostgresFixture.adminConnectionString database)

            let configuration =
                typeof<ClaimGrind.Server.Administration.DatabaseSuccess>
                    .Assembly.GetCustomAttributes(
                        typeof<System.Reflection.AssemblyConfigurationAttribute>,
                        false
                    )
                |> Array.exactlyOne
                |> unbox<System.Reflection.AssemblyConfigurationAttribute>
                |> _.Configuration

            let! binary =
                AdministrationProcess.publishConfiguration
                    configuration
                    (System.IO.Path.Combine(directory, "published"))

            let expected =
                AdministrationProcess.privateText
                    directory
                    "trusted-checkpoint.json"
                    (Text.Encoding.UTF8.GetString(CheckpointRecord.encode checkpoint))

            let! before =
                AdministrationProcess.invoke
                    binary
                    connection
                    database.DataKeyFile
                    [ "verify"; "--checkpoint"; expected ]
                    0

            Expect.equal
                (before.GetProperty("kind").GetString())
                "VERIFIED"
                "The database command verifies the replayed state"

            do! enterMaintenance database
            do! sql database "UPDATE claimgrind.cases SET status='CLOSED'" [||]

            let! rebuilt =
                AdministrationProcess.invoke
                    binary
                    connection
                    database.DataKeyFile
                    [
                        "rebuild"
                        "--checkpoint"
                        expected
                        "--pause-generation"
                        "1"
                        "--pause-id"
                        "10000000-0000-4000-8000-000000000099"
                    ]
                    0

            Expect.equal
                (rebuilt.GetProperty("kind").GetString())
                "REBUILT"
                "The database command repairs projections through replay"

            let! after =
                AdministrationProcess.invoke
                    binary
                    connection
                    database.DataKeyFile
                    [ "verify"; "--checkpoint"; expected ]
                    0

            Expect.equal
                (after.GetProperty("kind").GetString())
                "VERIFIED"
                "Command readback agrees with the same checkpoint"

            completed <- true
        finally
            System.IO.File.Delete(System.IO.Path.Combine(directory, "connection"))

            if completed then
                System.IO.Directory.Delete(directory, true)
            else
                Console.Error.WriteLine("Private command failure evidence retained: " + directory)
    }

let private grantSource database =
    task {
        let! _, checkpoint = seeded database
        let! original = rows database "grants"

        // Storage admits only a citation of the change that records the grant, so the damage is
        // planted with its checks off: each grant moves to a later change of the same person.
        let! _ =
            PostgresFixture.forced
                database
                "UPDATE claimgrind.grants g SET granted_sequence=e.operation_sequence,granted_effect_index=e.effect_index FROM (SELECT DISTINCT ON (part_id) part_id,operation_sequence,effect_index FROM claimgrind.ledger_effects WHERE part_kind='PERSON' ORDER BY part_id,revision DESC) e WHERE e.part_id=g.actor_id AND (g.granted_sequence,g.granted_effect_index)<>(e.operation_sequence,e.effect_index)"
                [||]

        let! damaged =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        match damaged with
        | VerificationResult.Diverged finding ->
            Expect.equal
                finding.Finding
                VerificationFinding.PeopleProjection
                "A valid foreign key to the wrong event cannot pass"
        | _ -> failtest "Grant-source corruption must diverge"

        do! enterMaintenance database

        let! rebuilt =
            ProjectionRebuild.rebuild
                database.AdminSource
                database.MasterKey
                checkpoint
                (MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get)
                token

        Expect.isOk rebuilt "Shared replay reconstructs grant sources"
        let! restored = rows database "grants"
        Expect.equal restored original "Every immutable granting position is restored"
        let! actual = verified database
        Expect.equal actual checkpoint.Position "Grant attribution repair never appends history"
    }

[<Tests>]
let tests =
    testList
        "projection reconstruction"
        [
            testCaseAsync "detects and reconstructs the immutable granting event" (run grantSource)
            testCaseAsync
                "database verify and rebuild commands share replay and preserve the checkpoint"
                (run databaseCommands)
            testCaseAsync
                "repairs case actor and grant projections without rewriting history"
                (run repairs)
            testCaseAsync "refuses a mismatched checkpoint without writes" (run checkpointRefusal)
            testCaseAsync
                "preserves a reader snapshot established before projection access"
                (run readerSnapshot)
            testCaseAsync
                "reconstructs erased identity from retained creation facts"
                (run erasedIdentity)
        ]
