module internal ClaimGrind.ServerTests.OidcCoreFixture

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Threading
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport.StoreFixtures

open ClaimGrind.TestSupport
open ClaimGrind.Application

/// Real PostgreSQL preserves the same Application authorization exercised through OIDC.
type Fixture(database: PostgresFixture.Database, caseId: CaseId, principal: PrincipalKey) =
    member _.CaseId = caseId
    member _.InstallationId = database.Fixture.InstallationId
    member _.Actor principal = core database.Fixture principal

    // Fixture writes just advanced the credential cutoff. Wait for the real admission rule.
    member _.WaitForFreshBrowserProof() =
        task {
            use connection = database.RuntimeSource.OpenConnection()
            let timer = Diagnostics.Stopwatch.StartNew()
            let mutable ready = false

            while not ready && timer.Elapsed < TimeSpan.FromSeconds 10. do
                let! state = Credentials.current connection principal CancellationToken.None

                let issued =
                    DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())

                let! observed = SessionRows.now connection CancellationToken.None

                ready <-
                    match
                        Credentials.browser
                            database.Fixture.InstallationId
                            observed
                            state
                            (Some
                                {
                                    IssuedAt = issued
                                    AuthenticatedAt = issued
                                })
                    with
                    | BrowserCredential.Protected _ -> true
                    | BrowserCredential.StatusOnly -> false

                if not ready then
                    do! System.Threading.Tasks.Task.Delay 100

            if not ready then
                invalidOp "Synthetic browser credentials did not become fresh."
        }

    member _.Sessions =
        SessionStore(database.RuntimeSource, database.Installation) :> ISessionStore

    member _.SessionCount =
        use connection = database.OwnerSource.OpenConnection()

        use command =
            new Npgsql.NpgsqlCommand("SELECT count(*) FROM claimgrind.sessions", connection)

        command.ExecuteScalar() :?> int64

    member _.ProtectedSessionCount =
        use connection = database.OwnerSource.OpenConnection()

        use command =
            new Npgsql.NpgsqlCommand(
                "SELECT count(*) FROM claimgrind.sessions WHERE credential_actor IS NOT NULL",
                connection
            )

        command.ExecuteScalar() :?> int64

    member _.EntryCount =
        use connection = database.OwnerSource.OpenConnection()

        use command =
            new Npgsql.NpgsqlCommand("SELECT sequence FROM claimgrind.ledger_head", connection)

        command.ExecuteScalar() :?> int64 |> int

    interface IDisposable with
        member _.Dispose() = database.Fixture.Dispose()

let createFor issuer subject =
    task {
        let principal =
            PrincipalKey.human issuer subject |> Result.defaultWith (string >> invalidOp)

        let! database = PostgresFixture.createFor principal
        let fixture = database.Fixture

        try
            let! owner = caseWorker fixture

            let service =
                PrincipalKey.service issuer "service"
                |> Result.defaultWith (string >> invalidOp)

            let registrationInput =
                Submissions.create
                    "people.register"
                    (id fixture 20)
                    (Binding.PeopleNew Revision.zero)
                    (Submissions.principal service
                     |> Map.fold
                         (fun values key value -> Map.add key value values)
                         (Submissions.profile DomainInputs.actorProfile))

            let! registered =
                Service.executeSubmission owner registrationInput CancellationToken.None

            acceptedPeople registered

            let! granted =
                grant
                    owner
                    (id fixture 21)
                    service
                    {
                        Role = Role.CaseReader
                        Scope = GrantTarget.Installation
                    }
                    true

            acceptedPeople granted

            let opening =
                request
                    fixture
                    10
                    "SYNTHETIC-001"
                    0L
                    "case.open"
                    (Submissions.fields (RegistrationInput.values registration))

            let! opened = Service.executeSubmission owner opening CancellationToken.None

            let case = accepted opened |> caseReceipt
            return new Fixture(database, case.CaseId, principal)
        with error ->
            database.Fixture.Dispose()
            return raise error
    }

let create issuer = createFor issuer "synthetic-owner"
