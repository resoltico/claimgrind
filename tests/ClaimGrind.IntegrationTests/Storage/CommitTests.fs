module ClaimGrind.IntegrationTests.CommitTests

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open System
open System.Threading
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport.StoreFixtures

let private run action =
    async {
        let! database = PostgresFixture.create () |> Async.AwaitTask

        try
            do! action database |> Async.AwaitTask
        finally
            database.Fixture.Dispose()
    }

let private token = CancellationToken.None

let private replay
    (database: PostgresFixture.Database)
    (actor: ServiceContext)
    before
    operation
    landed
    =
    task {
        let! replay = (ApprovedService.executeSubmission actor ((operation)) (token))

        if landed then
            Expect.isTrue
                (match replay.Outcome with
                 | ExecuteResult.AlreadyAccepted _ -> true
                 | _ -> false)
                "Commit landed exactly once"
        else
            accepted replay |> ignore

        let! head =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        Expect.equal
            (VerificationSupport.position head).Sequence
            (Sequence.successor before)
            "Replay accepts exactly one operation root"
    }

let private proxyCore (database: PostgresFixture.Database) source =
    let store =
        LedgerStore(
            source,
            database.Installation,
            database.Cipher,
            PostgresFixture.ledgerKey,
            Transactions.timeouts
        )
        :> IStore

    let actor =
        Service.create
            ignore
            BuildIdentity.current.Version
            database.Fixture.InstallationId
            store
            database.Fixture.Calendar

            database.Fixture.Owner

    actor

let private terminate (database: PostgresFixture.Database) backendId =
    task {
        // Simulate a provider disconnect in an owned backend.
        use! connection = database.SuperuserSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT pg_terminate_backend($1)"
                [| box backendId |]
                token

        Expect.isTrue
            (DatabaseSession.value<bool> 0 rows.Head)
            "Only the fixture's proxied backend is terminated"
    }

let private lostDigestCompletion drop (database: PostgresFixture.Database) =
    task {
        let! _ = bootstrap database.Fixture
        let claim = Guid.NewGuid()

        do!
            VerificationSupport.sql
                database
                """INSERT INTO claimgrind.digest_runs(actor_id,scheduled_date,authorized_date,attempt_id,authorized_at,deadline)
                   SELECT $1,DATE '2026-11-22',DATE '2026-11-22',$2,now,now+interval '1 minute'
                   FROM (SELECT clock_timestamp() AS now) observation"""
                [| box (id database.Fixture 1); box claim |]

        let settings =
            NpgsqlConnectionStringBuilder(database.RuntimeSource.ConnectionString)

        use proxy =
            new CommitProxy.Proxy(
                nonNull settings.Host,
                settings.Port,
                drop,
                terminate = terminate database,
                allowReconnect = true
            )

        settings.Password <- "synthetic-only"
        settings.Host <- "127.0.0.1"
        settings.Port <- proxy.Port
        settings.SslMode <- SslMode.Disable
        settings.GssEncryptionMode <- GssEncryptionMode.Disable
        use source = NpgsqlDataSource.Create settings.ConnectionString

        let! resolved =
            DigestStorage.complete
                source
                database.Installation
                claim
                DigestOutcome.RelayAccepted
                token

        do! proxy.Intercepted.WaitAsync(TimeSpan.FromSeconds 5.)

        let expected =
            if drop = CommitProxy.Drop.BeforeCommit then
                None
            else
                Some DigestOutcome.RelayAccepted

        Expect.equal
            resolved
            expected
            "An uncertain commit is resolved only by the stored terminal state"

        let! attempts =
            DatabaseSession.read database.RuntimeSource token (fun connection ->
                DatabaseSession.rows
                    connection
                    "SELECT count(*) FROM claimgrind.digest_runs WHERE attempt_id=$1"
                    [| box claim |]
                    token)

        Expect.equal
            (DatabaseSession.value<int64> 0 attempts.Head)
            1L
            "Either outcome retains the authorization identity"
    }

let private lostLookup drop (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture

        let! initial =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        let before = (VerificationSupport.position initial).Sequence

        let settings =
            NpgsqlConnectionStringBuilder(database.RuntimeSource.ConnectionString)

        use proxy =
            new CommitProxy.Proxy(
                nonNull settings.Host,
                settings.Port,
                drop,
                terminate = terminate database
            )

        settings.Password <- "synthetic-only"
        settings.Host <- "127.0.0.1"
        settings.Port <- proxy.Port
        settings.SslMode <- SslMode.Disable
        settings.GssEncryptionMode <- GssEncryptionMode.Disable
        use source = NpgsqlDataSource.Create(settings.ConnectionString)
        let throughProxy = proxyCore database source

        let operation = OperationIds.at (DateTimeOffset.UtcNow.AddMinutes(-11.))
        let! unknown = Service.operationGet throughProxy { OperationId = operation } token

        Expect.equal
            unknown.Outcome
            (Outcome.Failed CoreFault.StoreUnavailable)
            "Lost lookup transaction is a retriable storage failure"

        let! repeated = Service.operationGet actor { OperationId = operation } token

        match repeated.Outcome with
        | Outcome.Succeeded OperationLookupResult.NotAccepted -> ()
        | other -> failtestf "Repeating expired lookup confirms absence: %A" other

        let input =
            ClaimGrind.TestSupport.Submissions.withOperationId
                (operation)
                (request
                    (database.Fixture)
                    (140)
                    ("LOST-LOOKUP")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))

        let! delayed = ApprovedService.executeSubmission actor ((input)) token

        match delayed.Outcome with
        | ExecuteResult.Rejected(Refusal.OperationClockUnavailable _) -> ()
        | other -> failtestf "An expired ID cannot execute after confirmation: %A" other

        let! head =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        Expect.equal
            (VerificationSupport.position head).Sequence
            before
            "Final absence and the refused execution append nothing"
    }

let private lostPeople drop landed (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture

        let! initial =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        let before = (VerificationSupport.position initial).Sequence

        let settings =
            NpgsqlConnectionStringBuilder(database.RuntimeSource.ConnectionString)

        use proxy =
            new CommitProxy.Proxy(
                nonNull settings.Host,
                settings.Port,
                drop,
                terminate = terminate database,
                commitNumber = 2
            )

        settings.Password <- "synthetic-only"
        settings.Host <- "127.0.0.1"
        settings.Port <- proxy.Port
        settings.SslMode <- SslMode.Disable
        settings.GssEncryptionMode <- GssEncryptionMode.Disable
        use source = NpgsqlDataSource.Create(settings.ConnectionString)

        let target =
            PrincipalKey.human "https://issuer.example/" "people-commit"
            |> Result.defaultWith (string >> failtest)

        let! request =
            personSubmission
                database.Fixture.Store
                (id database.Fixture 145)
                target
                None
                "people.register"
                (Submissions.profile DomainInputs.actorProfile)

        let! unknown =
            (ApprovedService.executeSubmission (proxyCore database source) ((request)) (token))

        Expect.equal unknown.Outcome ExecuteResult.OutcomeUnknown "People commit loss is unknown"

        let! repeated = (ApprovedService.executeSubmission actor ((request)) (token))

        Expect.isTrue
            (match repeated.Outcome, landed with
             | ExecuteResult.AlreadyAccepted _, true
             | ExecuteResult.Accepted _, false -> true
             | _ -> false)
            "Exact people replay reconciles both commit outcomes"

        let! head =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        Expect.equal
            (VerificationSupport.position head).Sequence
            (Sequence.successor before)
            "One registration root accepts its identity and profile effects exactly once"
    }

let private resolveInitialization (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! present = DatabaseScenarios.installed connection

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        if present then
            let! status = administration.Status token
            Expect.isSome status.InitialOwner "A landed initialization includes its owner"

            do!
                DatabaseScenarios.refused
                    (fun () ->
                        administration.Initialize(
                            "Etc/UTC",
                            DatabaseScenarios.initialOwner database,
                            token
                        ))
                    "A landed initialization is inspected, not repeated"
        else
            let! _ =
                administration.Initialize("Etc/UTC", DatabaseScenarios.initialOwner database, token)

            let! status = administration.Status token
            Expect.isSome status.InitialOwner "A fresh retry after rollback records its owner"
    }

let private commitEvidence drop (operation: OperationSubmission) (proxy: CommitProxy.Proxy) result =
    task {
        if drop = CommitProxy.Drop.Never then
            accepted result |> ignore
        else
            do! proxy.Intercepted.WaitAsync(TimeSpan.FromSeconds 3.)

            Expect.isTrue
                (match result.Outcome with
                 | ExecuteResult.OutcomeUnknown -> result.OperationId = operation.OperationId
                 | _ -> false)
                "Lost commit reply stays unknown"

            Expect.equal
                (Transactions.failure false (IO.IOException()))
                StoreFailure.Unavailable
                "Misclassifying as pre-commit fails the control"

        if drop = CommitProxy.Drop.AfterCommitFatal then
            Expect.equal
                proxy.FatalSqlState
                (Some "57P01")
                "The server sent a real fatal SQLSTATE after committing"
    }

[<Tests>]
let tests =
    testList
        "real commit connection loss"
        [
            for drop, landed in
                [
                    CommitProxy.Drop.BeforeCommit, false
                    CommitProxy.Drop.AfterCommit, true
                    CommitProxy.Drop.AfterCommitFatal, true
                    CommitProxy.Drop.Never, true
                ] do
                testCaseAsync
                    ($"replay after {drop}")
                    (run (fun database ->
                        task {
                            let! actor = caseWorker database.Fixture

                            let! initial =
                                Verification.verify
                                    database.AdminSource
                                    database.MasterKey
                                    None
                                    None
                                    System.DateTimeOffset.UtcNow
                                    token

                            let before = (VerificationSupport.position initial).Sequence

                            let settings =
                                NpgsqlConnectionStringBuilder(
                                    database.RuntimeSource.ConnectionString
                                )

                            use proxy =
                                new CommitProxy.Proxy(
                                    nonNull settings.Host,
                                    settings.Port,
                                    drop,
                                    terminate = terminate database,
                                    commitNumber = 2
                                )

                            settings.Password <- "synthetic-only"
                            settings.Host <- "127.0.0.1"
                            settings.Port <- proxy.Port
                            settings.SslMode <- SslMode.Disable
                            settings.GssEncryptionMode <- GssEncryptionMode.Disable
                            settings.Pooling <- true
                            settings.MaxPoolSize <- 1
                            use source = NpgsqlDataSource.Create settings.ConnectionString

                            let throughProxy = proxyCore database source

                            let operation =
                                Submissions.create
                                    "case.open"
                                    (id database.Fixture 20)
                                    (Binding.CaseNew Revision.zero)
                                    (Submissions.fields (RegistrationInput.values registration))

                            let! result =
                                (ApprovedService.executeSubmission
                                    throughProxy
                                    ((operation))
                                    (token))

                            do! commitEvidence drop operation proxy result

                            do! replay database actor before operation landed
                        }))
            for drop, landed in
                [ CommitProxy.Drop.BeforeCommit, false; CommitProxy.Drop.AfterCommit, true ] do
                testCaseAsync ($"people replay after {drop}") (run (lostPeople drop landed))
            for drop in
                [
                    CommitProxy.Drop.BeforeCommit
                    CommitProxy.Drop.AfterCommit
                    CommitProxy.Drop.AfterCommitFatal
                ] do
                testCaseAsync ($"resolution repeats after {drop}") (run (lostLookup drop))
            for drop in
                [
                    CommitProxy.Drop.BeforeCommit
                    CommitProxy.Drop.AfterCommit
                    CommitProxy.Drop.AfterCommitFatal
                ] do
                testCaseAsync
                    ($"initializer is repeatable after {drop}")
                    (run (fun database ->
                        task {
                            use! connection = database.OwnerSource.OpenConnectionAsync()

                            do! DatabaseScenarios.resetForInitialization connection

                            let settings =
                                NpgsqlConnectionStringBuilder(
                                    PostgresFixture.adminConnectionString database
                                )

                            use proxy =
                                new CommitProxy.Proxy(
                                    nonNull settings.Host,
                                    settings.Port,
                                    drop,
                                    terminate = terminate database
                                )

                            settings.Host <- "127.0.0.1"
                            settings.Port <- proxy.Port
                            settings.SslMode <- SslMode.Disable
                            settings.GssEncryptionMode <- GssEncryptionMode.Disable
                            settings.Pooling <- false

                            use administration =
                                new Administration(
                                    settings.ConnectionString,
                                    BuildIdentity.current.Version,
                                    database.MasterKey,
                                    PostgresFixture.ledgerKey
                                )

                            let correlation = Guid.NewGuid()

                            let events =
                                Collections.Concurrent.ConcurrentQueue<FailureDiagnostic>()

                            use _subscription =
                                StorageDiagnostics.subscribe (fun evidence ->
                                    if evidence.RequestCorrelation = Some correlation then
                                        events.Enqueue evidence)

                            use _request = StorageDiagnostics.correlate correlation

                            let mutable unknown = false

                            try
                                let! _ =
                                    administration.Initialize(
                                        "Etc/UTC",
                                        DatabaseScenarios.initialOwner database,
                                        token
                                    ) in

                                ()
                            with :? AdministrationOutcomeUnknownException ->
                                unknown <- true

                            let primary =
                                events.ToArray()
                                |> Array.filter (fun value -> value.Phase <> FailurePhase.Cleanup)

                            Expect.hasLength
                                primary
                                1
                                "Owner COMMIT emits one primary event before uncertainty wrapping"

                            Expect.equal
                                primary[0].Phase
                                FailurePhase.Commit
                                "Original COMMIT phase survives public wrapping"

                            Expect.isTrue
                                (primary[0].Classification = FailureClass.Provider
                                 || primary[0].Classification = FailureClass.InputOutput)
                                "Original provider/transport class is not replaced with INTERNAL"

                            if drop = CommitProxy.Drop.AfterCommitFatal then
                                Expect.equal
                                    proxy.FatalSqlState
                                    (Some "57P01")
                                    "Real fatal owner commit response"

                            Expect.isTrue
                                unknown
                                "Lost owner commit reply has an explicit unknown outcome"

                            do! resolveInitialization database
                        }))
            for drop in [ CommitProxy.Drop.BeforeCommit; CommitProxy.Drop.AfterCommit ] do
                testCaseAsync
                    ($"digest completion reads durable state after {drop}")
                    (run (lostDigestCompletion drop))
            testCase "a SQLSTATE is not by itself proof that a dispatched commit aborted" (fun () ->
                for severity, state in
                    [ "FATAL", "57P01"; "PANIC", "XX000"; "ERROR", "08007"; "ERROR", "40003" ] do
                    let error =
                        PostgresException(
                            "Synthetic transport uncertainty",
                            severity,
                            severity,
                            state
                        )

                    Expect.equal
                        (Transactions.failure true error)
                        StoreFailure.CommitOutcomeUnknown
                        "No false definite failure"

                    Expect.equal
                        (Transactions.failure false error)
                        StoreFailure.Unavailable
                        "Before commit dispatch is definite"

                for state in [ "23514"; "40001"; "P0001" ] do
                    let error =
                        PostgresException("Synthetic transaction abort", "ERROR", "ERROR", state)

                    Expect.equal
                        (Transactions.failure true error)
                        StoreFailure.Unavailable
                        "Established transaction abort is definite")
        ]
