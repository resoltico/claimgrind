/// Decisions about a person while another connection changes that person. A decision that acts
/// waits for the change and sees it; nothing decided earlier outlives it.
module ClaimGrind.IntegrationTests.RevocationRaceTests

open System
open System.Diagnostics
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private human subject =
    PrincipalKey.human "https://issuer.example/" subject
    |> Result.defaultWith (string >> invalidOp)

/// Holds one change open: everything is written and locked, and nothing committed until released.
type private Held(store: IStore) =
    let asynchronous = TaskCreationOptions.RunContinuationsAsynchronously
    let written = TaskCompletionSource asynchronous
    let released = TaskCompletionSource asynchronous

    member _.Written = written.Task.WaitAsync(TimeSpan.FromSeconds 10.)
    member _.Release() = released.TrySetResult() |> ignore

    interface IStore with
        member _.KeyAttachment attachment = store.KeyAttachment attachment
        member _.Context query = store.Context query
        member _.Read operation = store.Read operation
        member _.RecordDisclosure(event, token) = store.RecordDisclosure(event, token)

        member _.Write operation =
            store.Write
                { operation with
                    Work =
                        fun tx ->
                            task {
                                let! verdict = operation.Work tx
                                written.TrySetResult() |> ignore
                                do! released.Task
                                return verdict
                            }
                }

let private waitsForHead (database: PostgresFixture.Database) =
    task {
        // Only its own login sees what the runtime waits for.
        use! observer = database.RuntimeSource.OpenConnectionAsync token
        let started = Stopwatch.GetTimestamp()
        let mutable waiting = false

        while not waiting do
            let! rows =
                DatabaseSession.rows
                    observer
                    "SELECT EXISTS(SELECT FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock' AND query LIKE '%lock_ledger_head%')"
                    [||]
                    token

            waiting <- DatabaseSession.value<bool> 0 rows.Head

            Expect.isLessThan
                (Stopwatch.GetElapsedTime started)
                (TimeSpan.FromSeconds 3.)
                "The decision waits for the change under way"

            if not waiting then
                do! Task.Delay 10
    }

/// Runs the decision while the change is written but not committed, then commits the change.
let private during database (owner: ServiceContext) change (decision: unit -> Task<'value>) =
    task {
        let held = Held owner.Store
        let changing: Task<ExecuteReply> = change { owner with Store = held }

        try
            do! held.Written
            let deciding = decision ()
            do! waitsForHead database
            held.Release()
            let! changed = changing
            acceptedPeople changed
            return! deciding
        finally
            held.Release()
    }

let private submit (services: ServiceContext) number principal taskName values =
    task {
        let! submission =
            personSubmission services.Store number principal None taskName values

        return! ApprovedService.executeSubmission services submission token
    }

let private person (owner: ServiceContext) principal =
    task {
        let! found =
            owner.Store.Read
                {
                    Work = (fun tx -> PersonAcquisition.principal tx principal)
                    Requester = ignore
                    CancellationToken = token
                }

        return
            found
            |> Result.defaultWith (fun failure -> failtestf "The person is read, got %A" failure)
            |> Option.get
    }

let private registered (database: PostgresFixture.Database) owner principal role =
    task {
        let! outcome =
            submit
                owner
                (id database.Fixture 50)
                principal
                "people.register"
                (Submissions.profile DomainInputs.actorProfile)

        acceptedPeople outcome

        let! granted =
            grant
                owner
                (id database.Fixture 51)
                principal
                {
                    Role = role
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted
        return! person owner principal
    }

let private credentialAdmission (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture
        let handler = human "revoked-handler"
        let! _ = registered database owner handler Role.CaseHandler
        // Proof counts only when it is newer than the account by more than the clock allowance.
        do! Task.Delay(TimeSpan.FromSeconds 3.)
        let now = DateTimeOffset.UtcNow

        let requester =
            core database.Fixture handler
            |> Service.withCredential (
                VerifiedCredential.HumanBearer
                    {
                        IssuedAt = now
                        AuthenticatedAt = now
                    }
            )

        let openCase number () =
            ApprovedService.executeSubmission
                requester
                (request
                    database.Fixture
                    number
                    $"race-{number}"
                    0L
                    "case.open"
                    (Submissions.fields (RegistrationInput.values registration)))
                token

        let! admitted = openCase 60 ()
        accepted admitted |> ignore

        let! during =
            during
                database
                owner
                (fun owner ->
                    submit owner (id database.Fixture 52) handler "people.disable" Map.empty)
                (openCase 61)

        match during.Outcome with
        | ExecuteResult.Rejected(Refusal.Access _) -> ()
        | other -> failtestf "A write that waited out the revocation is refused, got %A" other

        let! context = Service.context requester () token

        match context with
        | Outcome.Succeeded value ->
            Expect.isFalse (value.ToString().Contains "CASE_HANDLER") "A later read has no role"
        | _ -> ()

        let! _ = verified database
        ()
    }

let private sessionTermination (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture
        let deputy = human "revoked-deputy"
        let! _ = registered database owner deputy Role.Owner
        let! target = person owner database.Fixture.Owner

        let terminate () =
            Service.terminatePersonSessions
                (core database.Fixture deputy)
                {
                    ActorId = ActorId.value target.Id
                    OperationId = OperationIds.fresh () |> OperationId.create |> Option.get
                    SettleOnly = None
                    ConfirmRetirement = None
                }
                token

        let! permitted = terminate ()

        match permitted with
        | SessionTerminationResult.Succeeded _ -> ()
        | other -> failtestf "The deputy may end sessions, got %A" other

        let! during =
            during
                database
                owner
                (fun owner ->
                    grant
                        owner
                        (id database.Fixture 52)
                        deputy
                        {
                            Role = Role.Owner
                            Scope = GrantTarget.Installation
                        }
                        false)
                terminate

        Expect.equal
            during
            (SessionTerminationResult.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable))
            "A revoked Owner ends nobody's sessions"
    }

/// Ending a session while a request renews it: whichever comes second, the session stays ended.
let private endedSessionStaysEnded (database: PostgresFixture.Database) =
    task {
        let owner = database.Fixture.Owner

        let store =
            SessionStore(database.RuntimeSource, database.Installation) :> ISessionStore

        for renewsFirst in [ true; false ] do
            let! created =
                store.Create(
                    owner,
                    None,
                    (fun _ _ -> [| 1uy |]),
                    None,
                    TimeSpan.FromMinutes 30.,
                    TimeSpan.FromHours 8.,
                    token
                )

            let key = created.Value
            use! holder = database.OwnerSource.OpenConnectionAsync token
            use! locked = holder.BeginTransactionAsync token
            let! _ = SessionRows.lockRow holder key token

            let renew () =
                store.Renew(key, owner, (fun _ -> [| 2uy |]), (fun _ _ -> true), token) :> Task

            let finish () =
                store.Remove(key, SessionEndReason.Logout, token) :> Task

            let waiting expected =
                task {
                    let started = Stopwatch.GetTimestamp()
                    let mutable count = 0L

                    while count < expected do
                        use! observer = database.RuntimeSource.OpenConnectionAsync token

                        let! rows =
                            DatabaseSession.rows
                                observer
                                "SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock'"
                                [||]
                                token

                        count <- DatabaseSession.value<int64> 0 rows.Head

                        Expect.isLessThan
                            (Stopwatch.GetElapsedTime started)
                            (TimeSpan.FromSeconds 3.)
                            "Both requests wait for the session's row"
                }

            let first = if renewsFirst then renew () else finish ()
            do! waiting 1L
            let second = if renewsFirst then finish () else renew ()
            do! waiting 2L
            do! locked.CommitAsync token
            do! Task.WhenAll(first, second)

            for attempt in [ "read"; "renewal" ] do
                let! found = store.Retrieve(key, None, token)
                Expect.isNone found.Value $"The ended session is gone before the {attempt}"
                do! renew ()

            let! revived = store.Retrieve(key, None, token)
            Expect.isNone revived.Value "No later renewal brings the session back"
    }

let private zone = BusinessCalendar.civilTime TimeZoneInfo.Utc
let private digestTime = TimeOnly(7, 0)
let private oldAddress = "old@example.test"
let private newAddress = "new@example.test"

/// An Owner who is responsible for a case with a reminder due and has opted in to the digest.
let private withDigest work (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture

        let! opened =
            ApprovedService.executeSubmission
                owner
                (request
                    database.Fixture
                    60
                    "digest-race"
                    0L
                    "case.open"
                    (Submissions.fields (RegistrationInput.values registration)))
                token

        let case = CaseSelector.Id (accepted opened |> caseReceipt).CaseId
        let! recipient = person owner database.Fixture.Owner

        for submission in
            [
                Submissions.createRaw
                    "work.update"
                    (id database.Fixture 61)
                    (OperationBinding.Work(case, 0L))
                    (Submissions.work
                        {
                            Responsible = WorkValue.Set((ActorId.value recipient.Id).ToString "D")
                            Summary = WorkValue.Keep
                        })
                Submissions.createRaw
                    "reminder.create"
                    (id database.Fixture 62)
                    (OperationBinding.Reminder(case, None))
                    (Submissions.reminderPlan "Synthetic reminder" "2026-11-17")
            ] do
            let! outcome = ApprovedService.executeSubmission owner submission token
            accepted outcome |> ignore

        let readdress address number (services: ServiceContext) =
            submit
                services
                (id database.Fixture number)
                database.Fixture.Owner
                "people.setProfile"
                (Submissions.profile DomainInputs.actorProfile
                 |> Map.add
                     (Submissions.input InputTarget.ProfileDigestEmail)
                     (SubmissionValue.Text address))

        let! outcome = readdress oldAddress 63 owner
        acceptedPeople outcome

        do!
            setDigestClock
                database.OwnerSource
                (DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero))

        let authorize () =
            task {
                let! candidates =
                    DigestStorage.candidates
                        database.RuntimeSource
                        database.Installation
                        zone
                        digestTime
                        token

                let occurrence, actors = Option.get candidates
                Expect.equal actors [ recipient.Id ] "The recipient is due"

                let! authorized =
                    DigestStorage.authorize
                        database.RuntimeSource
                        database.Installation
                        database.Cipher
                        PostgresFixture.ledgerKey
                        zone
                        digestTime
                        occurrence
                        recipient.Id
                        token

                return Option.defaultWith (fun () -> failtest "The digest is authorized") authorized
            }

        do! work database owner recipient readdress authorize
    }

let private address (authorization: DigestStorage.Authorization) =
    EmailAddress.format (fst authorization.Payload)

let private digestAuthorization =
    withDigest (fun database owner _ readdress authorize ->
        task {
            let! authorized = during database owner (readdress newAddress 64) authorize

            Expect.equal
                (address authorized)
                newAddress
                "The digest is authorized for the new address"
        })

let private digestDelivery change expected =
    withDigest (fun database owner recipient readdress authorize ->
        task {
            let! authorized = authorize ()
            Expect.equal (address authorized) oldAddress "The address at authorization"
            let sent = ResizeArray()

            let! outcome =
                DigestDispatch.deliver
                    database.RuntimeSource
                    database.Installation
                    (fun _ ->
                        task {
                            do! change owner recipient readdress
                            return true
                        })
                    (fun _ _ ->
                        sent.Add(address authorized)
                        Task.FromResult DigestRelayResult.Accepted)
                    authorized
                    token

            Expect.sequenceEqual sent expected "Who the digest was sent to"

            Expect.equal
                outcome
                (if List.isEmpty expected then
                     DigestOutcome.FailedBeforeAcceptance
                 else
                     DigestOutcome.RelayAccepted)
                "The attempt's outcome"
        })

let private erased (database: PostgresFixture.Database) (owner: ServiceContext) (_: Person) _ =
    task {
        let! outcome =
            submit
                owner
                (id database.Fixture 65)
                database.Fixture.Owner
                "people.eraseProfile"
                Map.empty

        acceptedPeople outcome
    }

let private disabled (database: PostgresFixture.Database) (owner: ServiceContext) (_: Person) _ =
    task {
        // The last Owner cannot be disabled.
        let deputy = human "digest-deputy"
        let! _ = registered database owner deputy Role.Owner

        let! outcome =
            submit
                (core database.Fixture deputy)
                (id database.Fixture 66)
                database.Fixture.Owner
                "people.disable"
                Map.empty

        acceptedPeople outcome
    }

let private readdressed owner (_: Person) readdress =
    task {
        let! (outcome: ExecuteReply) = readdress newAddress 64 owner
        acceptedPeople outcome
    }

/// Authorizing a digest records disclosure evidence, which only a durable primary accepts.
let private runDurable action =
    async {
        let! database = PostgresFixture.createDurable () |> Async.AwaitTask

        try
            do! action database |> Async.AwaitTask
        finally
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testList
        "revocation races"
        [
            testCaseAsync
                "a write that waits for its requester's revocation is refused"
                (run credentialAdmission)
            testCaseAsync
                "an Owner whose role is being revoked ends no sessions"
                (run sessionTermination)
            testCaseAsync
                "a session ended during its renewal stays ended"
                (run endedSessionStaysEnded)
            testCaseAsync
                "a digest is authorized for the address that is being saved"
                (runDurable digestAuthorization)
            testCaseAsync
                "a digest whose recipient is unchanged is sent"
                (runDurable (digestDelivery (fun _ _ _ -> Task.FromResult()) [ oldAddress ]))
            testCaseAsync
                "a digest is not sent to an address replaced after its authorization"
                (runDurable (digestDelivery readdressed []))
            testCaseAsync
                "a digest is not sent to an address erased after its authorization"
                (runDurable (fun database -> digestDelivery (erased database) [] database))
            testCaseAsync
                "a digest is not sent to a person disabled after its authorization"
                (runDurable (fun database -> digestDelivery (disabled database) [] database))
        ]
