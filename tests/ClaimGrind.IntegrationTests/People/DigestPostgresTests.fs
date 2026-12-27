module ClaimGrind.IntegrationTests.DigestPostgresTests

open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Verification
open ClaimGrind.Server
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting

let private recorded (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT actor_id,to_char(authorized_date,'YYYY-MM-DD'),outcome FROM claimgrind.digest_runs"
                [||]
                token

        return
            rows
            |> List.map (fun row ->
                DatabaseSession.value<Guid> 0 row,
                DatabaseSession.value<string> 1 row,
                DatabaseSession.optional<string> 2 row)
    }

let private withMailpit (work: MailpitFixture.Mailpit -> Async<unit>) =
    task {
        use mailpit =
            new MailpitFixture.Mailpit(DigestSmtpTls.StartTls, Some "@allowed[.]example[.]test$")

        do! mailpit.Start token
        return! Async.StartAsTask(work mailpit, cancellationToken = token)
    }

let private withDigestCalendar work =
    async {
        let! database =
            PostgresFixture.createDurableWithZone "Europe/Riga" |> Async.AwaitTask

        let witness = PostgresFixture.createWitness ()

        try
            do! withMailpit (work database witness) |> Async.AwaitTask
        finally
            witness.DisposeAsync().AsTask().GetAwaiter().GetResult()
            database.Fixture.Dispose()
    }

let private assertDisabledHost
    (database: PostgresFixture.Database)
    runtime
    (digest: DigestConfiguration)
    smtpCounts
    =
    task {
        let assets = Directory.CreateTempSubdirectory "claimgrind-disabled-digest-"

        try
            let configuration =
                { TestServerFixture.configuration with
                    KeyRingDirectory = assets
                }

            let host configuration =
                let builder =
                    HostProgram.configuredBuilder
                        (new BoundedLog(TimeProvider.System, IO.TextWriter.Null))
                        configuration
                        TestServerFixture.oidc
                        runtime

                builder.WebHost.UseTestServer() |> ignore
                builder.Build()

            let hasDigest (host: IHost) =
                host.Services.GetServices<IHostedService>()
                |> Seq.exists (fun service -> service :? DigestService)

            use disabled = host configuration
            do! disabled.StartAsync token

            let lifetime = disabled.Services.GetRequiredService<IHostApplicationLifetime>()

            Expect.isTrue
                lifetime.ApplicationStarted.IsCancellationRequested
                "The host starts with digest settings absent"

            Expect.isFalse (hasDigest disabled) "Startup leaves the digest worker unregistered"

            let! claims = recorded database
            Expect.isEmpty claims "An otherwise eligible recipient has no digest claim"
            let! sends = smtpCounts ()
            Expect.equal sends (0L, 0L) "Mailpit records zero accepted and rejected deliveries"
            do! disabled.StopAsync token

            use configured =
                host
                    { configuration with
                        Digest = Some digest
                    }

            Expect.isTrue
                (hasDigest configured)
                "The same builder registers the worker when configured"
        finally
            assets.Delete(true)
    }

let private integration
    (database: PostgresFixture.Database)
    witnessDatabase
    (mailpit: MailpitFixture.Mailpit)
    =
    async {
        let! initial = bootstrap database.Fixture |> Async.AwaitTask

        let! runtimeWitness, witnessOwner =
            // The digest scenarios simulate a week of business days.
            PostgresFixture.setupWitnessForSimulatedDays witnessDatabase token
            |> Async.AwaitTask

        use independent = NpgsqlDataSource.Create witnessOwner

        let! enrolled =
            WitnessEnrollment.enroll
                database.OwnerSource
                independent
                PostgresFixture.ledgerKey
                database.Installation.InstallationId
                token
            |> Async.AwaitTask

        use evidence =
            new RecoveryWitness(
                NpgsqlDataSource.Create runtimeWitness,
                database.Installation.InstallationId,
                PostgresFixture.ledgerKey
            )

        let! active = evidence.IsActive(enrolled, token) |> Async.AwaitTask
        Expect.isTrue active "The independent witness is enrolled before protected work"

        let store entropy =
            LedgerStore(
                database.RuntimeSource,
                database.Installation,
                database.Cipher,
                PostgresFixture.ledgerKey,
                Transactions.timeouts,
                ?caseReferenceEntropy = entropy,
                witness = (evidence, enrolled)
            )
            :> IStore

        let owner = { initial with Store = store None }

        let fixture =
            { database.Fixture with
                Store = owner.Store
            }

        let prepareCases () =
            task {
                do! grantCaseWork fixture owner

                do!
                    addPopulatedCase
                        database
                        { owner with
                            Store =
                                store (Some(fun () -> Array.zeroCreate CaseReference.EntropyBytes))
                        }


                let person operation label =
                    task {
                        let principal =
                            PrincipalKey.human "https://issuer.example/" label
                            |> Result.defaultWith (fun error -> failtestf "%A" error)

                        let! submission =
                            personSubmission
                                fixture.Store
                                (id fixture operation)
                                principal
                                None
                                "people.register"
                                (Submissions.profile DomainInputs.actorProfile)

                        let! result = ApprovedService.executeSubmission owner submission token
                        acceptedPeople result
                        return principal, id fixture operation
                    }

                let profile operation target value =
                    task {
                        let values =
                            Submissions.profile DomainInputs.actorProfile
                            |> Map.add
                                (Submissions.input InputTarget.ProfileDigestEmail)
                                (SubmissionValue.Text value)

                        let! submission =
                            personSubmission
                                fixture.Store
                                (id fixture operation)
                                target
                                None
                                "people.setProfile"
                                values

                        let! result = ApprovedService.executeSubmission owner submission token
                        acceptedPeople result
                    }

                let! worker, workerId = person 901 "digest-worker"
                let! empty, emptyId = person 902 "digest-empty"
                let! disabled, disabledId = person 903 "digest-disabled"
                do! profile 904 worker "recipient@allowed.example.test"
                do! profile 905 empty "empty@allowed.example.test"
                do! profile 906 disabled "disabled@allowed.example.test"

                let! disable =
                    personSubmission
                        fixture.Store
                        (id fixture 907)
                        disabled
                        None
                        "people.disable"
                        Map.empty

                let! result = ApprovedService.executeSubmission owner disable token
                acceptedPeople result

                let opening =
                    request
                        fixture
                        908
                        "DIGEST-HIDDEN-SYNTHETIC"
                        0L
                        "case.open"
                        (Submissions.fields (RegistrationInput.values registration))

                let! opened = ApprovedService.executeSubmission owner opening token
                let hiddenId = accepted opened |> caseReceipt |> _.CaseId

                let! existing =
                    Service.get
                        owner
                        {
                            Target = caseTarget fixture "synthetic-a"
                        }
                        token

                let visibleId =
                    match existing with
                    | Outcome.Succeeded value -> value.Snapshot.CaseId
                    | _ -> failtest "Synthetic visible case expected."

                let fixtureCases =
                    [
                        911, visibleId, "DEADLINE", "Synthetic private note visible"
                        914, hiddenId, "DEADLINE", "Synthetic private note hidden"
                    ]

                for operation, parent, kind, text in fixtureCases do
                    let role =
                        {
                            Role = Role.CaseHandler
                            Scope = GrantTarget.caseId parent
                        }

                    let! granted = grant owner (id fixture operation) worker role true
                    acceptedPeople granted

                    let selected = CaseSelector.Id parent

                    let assign =
                        Submissions.createRaw
                            "work.update"
                            (id fixture (operation + 1))
                            (OperationBinding.Work(selected, 0L))
                            (Submissions.work
                                {
                                    Responsible = WorkValue.Set(workerId.ToString "D")
                                    Summary = WorkValue.Keep
                                })

                    let! assigned = ApprovedService.executeSubmission owner assign token
                    accepted assigned |> ignore

                    let values =
                        Submissions.reminderPlan text "2026-11-17"
                        |> Map.add
                            (Submissions.input InputTarget.ReminderPlanKind)
                            (SubmissionValue.Text kind)

                    let reminder =
                        Submissions.createRaw
                            "reminder.create"
                            (id fixture (operation + 2))
                            (OperationBinding.Reminder(selected, None))
                            values

                    let! added = ApprovedService.executeSubmission owner reminder token
                    accepted added |> ignore

                let reader =
                    {
                        Role = Role.CaseReader
                        Scope = GrantTarget.caseId hiddenId
                    }

                let! keptRead = grant owner (id fixture 917) worker reader true
                acceptedPeople keptRead

                let! revoked =
                    grant
                        owner
                        (id fixture 920)
                        worker
                        {
                            Role = Role.CaseHandler
                            Scope = GrantTarget.caseId hiddenId
                        }
                        false

                acceptedPeople revoked

                let workerService = core fixture worker

                let read =
                    function
                    | Outcome.Succeeded data -> data
                    | other -> failtestf "Current work was unavailable: %A" other

                let! retained =
                    Service.get workerService { Target = CaseSelector.Id hiddenId } token

                Expect.isFalse
                    (read retained).Mine
                    "Read access alone leaves the retained assignment outside Mine"

                Expect.equal
                    (read retained).Work.Responsible.Value.Availability
                    ActorAvailability.NotEligible
                    "The assignee is unavailable"

                let list filter =
                    Service.list
                        workerService
                        {
                            Traversal = None
                            Filter = filter
                            Page = { Limit = 10; AfterCursor = None }
                        }
                        token

                let! mine =
                    list
                        { CaseListFilter.empty with
                            View = Some CaseView.Mine
                        }

                Expect.equal
                    ((read mine).Items |> List.map _.CaseId)
                    [ visibleId ]
                    "Only actionable work appears in Mine"

                let! recordedAssignment =
                    list
                        { CaseListFilter.empty with
                            Assignment = Some CaseAssignment.AssignedToMe
                        }

                Expect.equal
                    ((read recordedAssignment).Items |> List.map _.CaseId |> Set.ofList)
                    (set [ visibleId; hiddenId ])
                    "Recorded assignment composes with read scope"

                return
                    worker,
                    workerId,
                    empty,
                    emptyId,
                    disabled,
                    disabledId,
                    visibleId,
                    hiddenId,
                    profile
            }

        let! worker, workerId, empty, emptyId, disabled, disabledId, visibleId, hiddenId, profile =
            prepareCases () |> Async.AwaitTask

        let runtimeConnection = PostgresFixture.runtimeConnectionString database

        let singleConnection =
            NpgsqlConnectionStringBuilder(runtimeConnection, MaxPoolSize = 1)

        let openWitnessed () =
            ClaimGrind.Server.Composition.Runtime.openWitnessedConnection
                singleConnection.ConnectionString
                runtimeWitness
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        let! first = openWitnessed () |> Async.AwaitTask
        let! second = openWitnessed () |> Async.AwaitTask

        use first = first |> Result.defaultWith (fun error -> failtestf "%A" error)
        use second = second |> Result.defaultWith (fun error -> failtestf "%A" error)
        use log = new StringWriter()
        use sink = TextWriter.Synchronized log
        use metrics = new MetricObservations.Capture()

        let config =
            {
                DigestConfiguration.Smtp = mailpit.Smtp
                Time = TimeOnly(7, 0)
                Language = "en"
            }

        use http = new HttpClient(BaseAddress = mailpit.Api)

        let smtpCounts () =
            task {
                let! response = http.GetStringAsync("info", token)
                use info = JsonDocument.Parse response
                let stats = info.RootElement.GetProperty "RuntimeStats"

                return
                    stats.GetProperty("SMTPAccepted").GetInt64(),
                    stats.GetProperty("SMTPRejected").GetInt64()
            }

        do! assertDisabledHost database first config smtpCounts |> Async.AwaitTask

        let origin = Uri "https://claims.example.test"
        let runFirst = DigestService.runDue sink origin first config
        let runSecond = DigestService.runDue sink origin second config

        let instant day hour minute =
            DateTimeOffset(2026, 11, day, hour, minute, 0, TimeSpan.Zero)

        let setClock = setDigestClock database.OwnerSource

        let poll run day hour minute =
            task {
                do! setClock (instant day hour minute)
                do! run token
            }

        let exerciseDelivery () =
            task {
                do! setClock (instant 18 4 55)

                let! unwitnessed =
                    ClaimGrind.Server.Composition.Runtime.openConnection
                        runtimeConnection
                        database.MasterKey
                        PostgresFixture.ledgerKey
                        token

                use unwitnessed =
                    unwitnessed |> Result.defaultWith (fun error -> failtestf "%A" error)

                do! DigestService.runDue sink origin unwitnessed config token
                let! noWitness = recorded database

                Expect.isEmpty
                    noWitness
                    "A runtime without an independent witness authorizes no attempt"

                let! _ = Task.WhenAll(runFirst token, runSecond token)
                do! poll runFirst 18 5 0

                let! rows = recorded database

                Expect.equal
                    (Set.ofList rows)
                    (set [ workerId, "2026-11-18", Some "RELAY_ACCEPTED" ])
                    "The two hosts send once, skip the empty queue and exclude disabled or opted-out people"

                let! occurrence =
                    DatabaseSession.read database.OwnerSource token (fun connection ->
                        DatabaseSession.rows
                            connection
                            "SELECT scheduled_date,authorized_date FROM claimgrind.digest_runs"
                            [||]
                            token)

                Expect.equal
                    (DatabaseSession.value<DateOnly> 0 occurrence.Head,
                     DatabaseSession.value<DateOnly> 1 occurrence.Head)
                    (DateOnly(2026, 11, 17), DateOnly(2026, 11, 18))
                    "Catch-up reserves the prior occurrence and uses the actual business date"

                let! response = http.GetStringAsync "messages"
                use messages = JsonDocument.Parse response
                let items = messages.RootElement.GetProperty "messages"
                Expect.equal (items.GetArrayLength()) 1 "One SMTP delivery across hosts"
                let idOfMessage = items[0].GetProperty("ID").GetString() |> nonNull
                let! message = http.GetStringAsync("message/" + idOfMessage)
                use mail = JsonDocument.Parse message

                Expect.equal
                    (mail.RootElement.GetProperty("Subject").GetString())
                    "Daily reminder digest (1)"
                    "The inaccessible case contributes nothing"

                let body = mail.RootElement.GetProperty("Text").GetString() |> nonNull

                Expect.stringContains
                    body
                    "Overdue deadline — 1"
                    "The localized count uses singular wording"

                Expect.stringContains
                    body
                    "https://claims.example.test/reminders?view=MINE"
                    "Reminders Mine link"

                for privateValue in
                    [
                        "Synthetic private note"
                        "synthetic-a"
                        "DIGEST-HIDDEN-SYNTHETIC"
                        "Synthetic account"
                        "1000"
                        "Overdue follow-ups"
                    ] do
                    Expect.isFalse
                        (body.Contains privateValue)
                        "The digest discloses only authorized counts"

                do! profile 921 worker "denied@example.test"
                do! poll runFirst 18 5 10
                let! beforeRefusal = smtpCounts ()
                Expect.equal beforeRefusal (1L, 0L) "The successful day had one delivery"

                do! poll runFirst 19 5 0
                let! failedRows = recorded database

                Expect.contains
                    failedRows
                    (workerId, "2026-11-19", Some "FAILED_BEFORE_ACCEPTANCE")
                    "SMTP refusal is recorded as FAILED_BEFORE_ACCEPTANCE"

                let! firstRefusal = smtpCounts ()
                Expect.equal firstRefusal (1L, 1L) "Mailpit counts one rejected delivery"

                do! poll runSecond 19 5 10
                let! repeatedRows = recorded database

                Expect.equal
                    (Set.ofList repeatedRows)
                    (Set.ofList failedRows)
                    "The other host adds no claim on the same date"

                let! repeatedRefusal = smtpCounts ()
                Expect.equal repeatedRefusal (1L, 1L) "Mailpit counts no same-day retry"

                do! poll runSecond 20 5 0
                let! nextDay = smtpCounts ()

                Expect.equal
                    nextDay
                    (1L, 2L)
                    "Mailpit counts a new attempt on the following business date"

                let! rows = recorded database

                Expect.equal
                    (rows |> List.filter (fun (actor, _, _) -> actor = workerId) |> Set.ofList)
                    (set
                        [
                            workerId, "2026-11-18", Some "RELAY_ACCEPTED"
                            workerId, "2026-11-19", Some "FAILED_BEFORE_ACCEPTANCE"
                            workerId, "2026-11-20", Some "FAILED_BEFORE_ACCEPTANCE"
                        ])
                    "Both rejected attempts have distinct business-date claims"

                let deliveryLog = log.ToString()

                Expect.isFalse
                    (deliveryLog.Contains(workerId.ToString "D"))
                    "Logs exclude recipients"

                Expect.stringContains
                    deliveryLog
                    "FAILED_BEFORE_ACCEPTANCE"
                    "Logs identify the outcome"

                Expect.stringContains
                    deliveryLog
                    (DigestService.failureLine
                        {
                            Stage = DigestSendStage.Submission
                            Cause =
                                DigestSendCause.Rejected
                                    MailKit.Net.Smtp.SmtpStatusCode.MailboxUnavailable
                        })
                    "Logs give the stage and cause of the refused send"

                Expect.isFalse (deliveryLog.Contains "example.test") "Logs exclude addresses"

                let outcomes =
                    metrics.Values
                    |> List.filter (fun sample -> sample.Instrument = "claimgrind_digest_total")
                    |> List.map _.Tags

                Expect.equal
                    (Set.ofList outcomes)
                    (set
                        [
                            [ "outcome", "RELAY_ACCEPTED" ]
                            [ "outcome", "FAILED_BEFORE_ACCEPTANCE" ]
                        ])
                    "Metric dimensions carry only the outcome"

                let! erase =
                    personSubmission
                        fixture.Store
                        (id fixture 922)
                        worker
                        None
                        "people.eraseProfile"
                        Map.empty

                let! erased = ApprovedService.executeSubmission owner erase token
                acceptedPeople erased
                do! poll runFirst 21 5 0
                let! rows = recorded database

                Expect.isFalse
                    (rows
                     |> List.exists (fun (actor, date, _) ->
                         actor = workerId && date = "2026-11-21"))
                    "Erasing the profile removes opt-in"
            }

        do! exerciseDelivery () |> Async.AwaitTask

        let reconcileLostDelivery () =
            task {
                do! profile 923 worker "worker@allowed.example.test"
                do! setClock (instant 22 5 0)

                use interrupted = CancellationTokenSource.CreateLinkedTokenSource token

                let loseAcknowledgement
                    (released: Released<EmailAddress * Map<DigestCountKind, int64>>)
                    ct
                    =
                    task {
                        let recipient, _ = released.Value

                        do!
                            (profile 929 worker "post-authorization@denied.example.test")
                                .WaitAsync(TimeSpan.FromSeconds 5.)

                        let! ready = (first.Ready token).WaitAsync(TimeSpan.FromSeconds 5.)

                        Expect.isTrue
                            ready
                            "The relay callback holds neither the ledger lock nor the runtime's sole database connection"

                        Expect.equal
                            (EmailAddress.format recipient)
                            "worker@allowed.example.test"
                            "The already authorized payload keeps its address across a later profile commit"

                        let! accepted =
                            DigestSmtp.send
                                ignore
                                config.Smtp
                                (EmailAddress.format recipient)
                                "Synthetic digest"
                                "Synthetic aggregate counts"
                                ct

                        Expect.equal
                            accepted
                            DigestRelayResult.Accepted
                            "The real TLS relay accepted the test submission"

                        interrupted.Cancel()
                        return raise (OperationCanceledException(interrupted.Token))
                    }

                try
                    let! _ =
                        first.RunDigests(
                            config.Time,
                            loseAcknowledgement,
                            ignore,
                            interrupted.Token
                        )

                    ()
                with :? OperationCanceledException when interrupted.IsCancellationRequested ->
                    ()

                do! poll runSecond 22 5 10
                let! rows = recorded database

                Expect.contains
                    rows
                    (workerId, "2026-11-22", Some "UNKNOWN")
                    "Cancellation after relay acceptance leaves durable uncertainty across hosts"

                let! smtp = smtpCounts ()

                Expect.equal
                    smtp
                    (2L, 2L)
                    "The second host does not resend the accepted submission with a lost acknowledgement"
            }

        do! reconcileLostDelivery () |> Async.AwaitTask

        let verifySettlement () =
            task {
                let clockZone =
                    TimeZoneInfo.FindSystemTimeZoneById "Europe/Riga" |> BusinessCalendar.civilTime

                let actorId value = ActorId.create value |> Option.get
                let runtimeSource = database.RuntimeSource
                let installation = database.Installation

                do! setClock (instant 23 5 0)

                let! stale =
                    DigestStorage.candidates runtimeSource installation clockZone config.Time token

                let previous, previouslyEligible = Option.get stale

                Expect.equal
                    previouslyEligible
                    [ actorId workerId ]
                    "Discovery observed the original assignment"

                // Replace the contributing case with a different case in the same count category.
                let handler parent =
                    {
                        Role = Role.CaseHandler
                        Scope = GrantTarget.caseId parent
                    }

                let! removed = grant owner (id fixture 924) worker (handler visibleId) false
                acceptedPeople removed
                let! added = grant owner (id fixture 925) worker (handler hiddenId) true
                acceptedPeople added
                do! profile 926 worker "changed@allowed.example.test"

                do! setClock (instant 24 5 0)

                let! refusedStale =
                    DigestStorage.authorize
                        runtimeSource
                        installation
                        database.Cipher
                        database.LedgerKey
                        clockZone
                        config.Time
                        previous
                        (actorId workerId)
                        token

                Expect.isNone
                    refusedStale
                    "A stale discovery cannot authorize a different reached occurrence"

                let! current =
                    DigestStorage.candidates runtimeSource installation clockZone config.Time token

                let reached, candidates = Option.get current

                Expect.equal
                    candidates
                    previouslyEligible
                    "Swapping equal-count work leaves the candidate identity unchanged"

                // A recipient address that disagrees with accepted history must stop authorization
                // before any attempt or disclosure is recorded, instead of redirecting the digest.
                let redirect address =
                    task {
                        use! connection = database.OwnerSource.OpenConnectionAsync()

                        let! previous =
                            DatabaseSession.rows
                                connection
                                "UPDATE claimgrind.actors a SET digest_email=$2 FROM claimgrind.actors old WHERE a.actor_id=$1 AND old.actor_id=a.actor_id RETURNING old.digest_email"
                                [| box workerId; DatabaseSession.parameter address |]
                                token

                        return DatabaseSession.optional<string> 0 (List.exactlyOne previous)
                    }

                let! original = redirect (Some "redirect@attacker.example.test")
                let! attemptsBefore = recorded database

                let! redirected =
                    task {
                        try
                            let! _ =
                                DigestStorage.authorize
                                    runtimeSource
                                    installation
                                    database.Cipher
                                    database.LedgerKey
                                    clockZone
                                    config.Time
                                    reached
                                    (actorId workerId)
                                    token

                            return false
                        with :? RecordCorruptException ->
                            return true
                    }

                Expect.isTrue redirected "A tampered recipient address is an integrity failure"
                let! attemptsAfter = recorded database

                Expect.equal
                    attemptsAfter
                    attemptsBefore
                    "No attempt is authorized for a tampered recipient"

                let! _ = redirect original

                let! authorized =
                    DigestStorage.authorize
                        runtimeSource
                        installation
                        database.Cipher
                        database.LedgerKey
                        clockZone
                        config.Time
                        reached
                        (actorId workerId)
                        token

                let authorization = Option.get authorized

                Expect.equal
                    (EmailAddress.format (fst authorization.Payload), snd authorization.Payload)
                    ("changed@allowed.example.test",
                     Map.ofList [ DigestCountKind.OverdueDeadlines, 1L ])
                    "The committed snapshot uses the new address and the replacement case's counts"

                let! settled =
                    DigestStorage.complete
                        runtimeSource
                        installation
                        authorization.AttemptId
                        DigestOutcome.FailedBeforeAcceptance
                        token

                Expect.equal
                    settled
                    (Some DigestOutcome.FailedBeforeAcceptance)
                    "The low-level authorization is settled without SMTP"

                let! emptyGrant = grant owner (id fixture 927) empty (handler visibleId) true
                acceptedPeople emptyGrant

                let handover =
                    Submissions.createRaw
                        "work.update"
                        (id fixture 928)
                        (OperationBinding.Work(CaseSelector.Id visibleId, 1L))
                        (Submissions.work
                            {
                                Responsible = WorkValue.Set(emptyId.ToString "D")
                                Summary = WorkValue.Keep
                            })

                let! moved = ApprovedService.executeSubmission owner handover token
                accepted moved |> ignore
                do! runFirst token

                let! additional = smtpCounts ()

                Expect.equal
                    additional
                    (3L, 2L)
                    "A previously empty recipient can send after acquiring work in the same slot"

                do! setClock (instant 25 5 0)

                let! slot =
                    DigestStorage.candidates runtimeSource installation clockZone config.Time token

                let nextOccurrence, _ = Option.get slot

                let throughProxy
                    (settings: NpgsqlConnectionStringBuilder)
                    (proxy: ClaimGrind.IntegrationTests.CommitProxy.Proxy)
                    =
                    settings.Host <- "127.0.0.1"
                    settings.Port <- proxy.Port
                    settings.SslMode <- SslMode.Disable
                    settings.GssEncryptionMode <- GssEncryptionMode.Disable
                    NpgsqlDataSource.Create settings.ConnectionString

                let ownerSettings = NpgsqlConnectionStringBuilder runtimeConnection

                use commitProxy =
                    new ClaimGrind.IntegrationTests.CommitProxy.Proxy(
                        nonNull ownerSettings.Host,
                        ownerSettings.Port,
                        ClaimGrind.IntegrationTests.CommitProxy.Drop.AfterCommit
                    )

                use uncertainPrimary = throughProxy ownerSettings commitProxy

                let! returnedAuthorization =
                    task {
                        try
                            return!
                                DigestStorage.authorize
                                    uncertainPrimary
                                    installation
                                    database.Cipher
                                    database.LedgerKey
                                    clockZone
                                    config.Time
                                    nextOccurrence
                                    (actorId workerId)
                                    token
                        with :? AdministrationOutcomeUnknownException ->
                            return None
                    }

                do! commitProxy.Intercepted.WaitAsync(TimeSpan.FromSeconds 5.)

                Expect.isNone
                    returnedAuthorization
                    "A lost local commit acknowledgement returns no dispatch authority"

                let! committed = recorded database

                Expect.contains
                    committed
                    (workerId, "2026-11-25", None)
                    "The attempted local authorization actually committed and reserves the day"

                let witnessSettings = NpgsqlConnectionStringBuilder runtimeWitness

                use ackProxy =
                    new ClaimGrind.IntegrationTests.CommitProxy.Proxy(
                        nonNull witnessSettings.Host,
                        witnessSettings.Port,
                        ClaimGrind.IntegrationTests.CommitProxy.Drop.AfterCommit,
                        commitNumber = 2
                    )

                use uncertainWitness =
                    new RecoveryWitness(
                        throughProxy witnessSettings ackProxy,
                        installation.InstallationId,
                        PostgresFixture.ledgerKey
                    )

                let! generation =
                    DatabaseSession.read runtimeSource token (fun connection ->
                        WitnessPrimary.read connection token)

                let mutable submitted = false

                let! _ =
                    DigestDispatch.run
                        runtimeSource
                        installation
                        database.Cipher
                        database.LedgerKey
                        clockZone
                        config.Time
                        (uncertainWitness, generation)
                        (fun _ _ ->
                            submitted <- true
                            Task.FromResult DigestRelayResult.Accepted)
                        ignore
                        token

                do! ackProxy.Intercepted.WaitAsync(TimeSpan.FromSeconds 5.)

                Expect.isFalse
                    submitted
                    "An uncertain independent acknowledgement never releases SMTP"

                do! setClock (instant 25 5 2)
                do! runSecond token
                let! afterUncertainty = smtpCounts ()

                Expect.equal
                    afterUncertainty
                    additional
                    "A later poll resends neither uncertain authorization"

                let! rows = recorded database

                Expect.contains
                    rows
                    (workerId, "2026-11-25", Some "UNKNOWN")
                    "Expired local uncertainty reconciles without replay"

                Expect.contains
                    rows
                    (emptyId, "2026-11-25", Some "FAILED_BEFORE_ACCEPTANCE")
                    "A lost witness response prevented SMTP intake"

                let verifyRetention () =
                    async {
                        let today = DateOnly(2026, 11, 25)
                        let abandoned = DateOnly(2026, 11, 16)
                        let claim = Guid.NewGuid()

                        do!
                            sql
                                database
                                """INSERT INTO claimgrind.digest_runs(actor_id,scheduled_date,authorized_date,attempt_id,authorized_at,deadline)
                                   VALUES($1,$2,$2,$3,claimgrind.digest_observed_at()-interval '2 minutes',
                                          claimgrind.digest_observed_at()-interval '1 minute')"""
                                [| box workerId; box abandoned; box claim |]
                            |> Async.AwaitTask

                        do! runFirst token |> Async.AwaitTask
                        let! reconciled = recorded database |> Async.AwaitTask

                        Expect.contains
                            reconciled
                            (workerId,
                             abandoned.ToString(
                                 "yyyy-MM-dd",
                                 Globalization.CultureInfo.InvariantCulture
                             ),
                             Some "UNKNOWN")
                            "A later host observes and records the abandoned submission as unknown"

                        let! outcome =
                            DigestStorage.complete
                                database.RuntimeSource
                                database.Installation
                                claim
                                DigestOutcome.RelayAccepted
                                token
                            |> Async.AwaitTask

                        Expect.equal
                            outcome
                            (Some DigestOutcome.Unknown)
                            "A late completion cannot regress a terminal unknown outcome"

                        let stale = today.AddDays(-31)

                        do!
                            sql
                                database
                                "INSERT INTO claimgrind.digest_runs(actor_id,scheduled_date,authorized_date,attempt_id,authorized_at,deadline,outcome,completed_at) VALUES($1,$2,$2,gen_random_uuid(),claimgrind.digest_observed_at(),claimgrind.digest_observed_at()+interval '1 minute','RELAY_ACCEPTED',claimgrind.digest_observed_at())"
                                [| box disabledId; box stale |]
                            |> Async.AwaitTask

                        let! _ =
                            Housekeeping.prune
                                database.RuntimeSource
                                database.Installation
                                4
                                (fun _ -> today)
                                token
                            |> Async.AwaitTask

                        let! afterPrune = recorded database |> Async.AwaitTask

                        Expect.isFalse
                            (afterPrune
                             |> List.exists (fun (_, date, _) ->
                                 date =
                                     stale.ToString(
                                         "yyyy-MM-dd",
                                         System.Globalization.CultureInfo.InvariantCulture
                                     )))
                            "Housekeeping removes expired claims"

                        let! retained =
                            DatabaseSession.read database.OwnerSource token (fun connection ->
                                DatabaseSession.rows
                                    connection
                                    "SELECT pruned_through FROM claimgrind.digest_retention"
                                    [||]
                                    token)
                            |> Async.AwaitTask

                        Expect.equal
                            (DatabaseSession.value<DateOnly> 0 retained.Head)
                            stale
                            "Retention keeps a durable admission cutoff"

                        let insert scheduled authorized =
                            sql
                                database
                                """INSERT INTO claimgrind.digest_runs(actor_id,scheduled_date,authorized_date,attempt_id,authorized_at,deadline)
                                   VALUES($1,$2,$3,gen_random_uuid(),clock_timestamp(),clock_timestamp()+interval '1 minute')"""
                                [| box emptyId; box scheduled; box authorized |]

                        let expectSqlState expected (write: unit -> Task<unit>) =
                            task {
                                let! state =
                                    task {
                                        try
                                            do! write ()
                                            return None
                                        with :? PostgresException as failure ->
                                            return Some failure.SqlState
                                    }

                                Expect.equal
                                    state
                                    (Some expected)
                                    "The database independently refuses invalid digest evidence"
                            }

                        do!
                            expectSqlState "23505" (fun () -> insert (today.AddDays(-20)) today)
                            |> Async.AwaitTask

                        do!
                            expectSqlState "23505" (fun () -> insert today (today.AddDays 1))
                            |> Async.AwaitTask

                        do!
                            expectSqlState "23514" (fun () ->
                                insert (today.AddDays 2) (today.AddDays 1))
                            |> Async.AwaitTask

                        do! expectSqlState "CC003" (fun () -> insert stale stale) |> Async.AwaitTask

                        do!
                            expectSqlState "CC003" (fun () ->
                                sql
                                    database
                                    "UPDATE claimgrind.digest_runs SET outcome='UNKNOWN' WHERE actor_id=$1 AND authorized_date=$2"
                                    [| box emptyId; box today |])
                            |> Async.AwaitTask

                        let! _ =
                            Housekeeping.prune
                                runtimeSource
                                installation
                                50
                                (fun _ -> today.AddDays 45)
                                token
                            |> Async.AwaitTask

                        let! equality = recorded database |> Async.AwaitTask

                        Expect.equal
                            (equality |> List.map (fun (_, date, _) -> date) |> Set.ofList)
                            (set [ "2026-11-25" ])
                            "Aging rows out retains the equality boundary at the latest authorization day"

                        let! enable =
                            personSubmission
                                fixture.Store
                                (id fixture 930)
                                disabled
                                None
                                "people.enable"
                                Map.empty
                            |> Async.AwaitTask

                        let! enabled =
                            ApprovedService.executeSubmission owner enable token |> Async.AwaitTask

                        acceptedPeople enabled

                        let! restoredGrant =
                            grant owner (id fixture 931) disabled (handler visibleId) true
                            |> Async.AwaitTask

                        acceptedPeople restoredGrant

                        let reroute =
                            Submissions.createRaw
                                "work.update"
                                (id fixture 932)
                                (OperationBinding.Work(CaseSelector.Id visibleId, 2L))
                                (Submissions.work
                                    {
                                        Responsible = WorkValue.Set(disabledId.ToString "D")
                                        Summary = WorkValue.Keep
                                    })

                        let! rerouted =
                            ApprovedService.executeSubmission owner reroute token |> Async.AwaitTask

                        accepted rerouted |> ignore

                        do! setClock (instant 26 5 0) |> Async.AwaitTask

                        let! forward =
                            DigestStorage.candidates
                                runtimeSource
                                installation
                                clockZone
                                config.Time
                                token
                            |> Async.AwaitTask

                        Expect.contains
                            (snd (Option.get forward))
                            (actorId disabledId)
                            "The recipient whose only attempt was pruned has current eligible work"

                        do! setClock (instant 18 5 0) |> Async.AwaitTask

                        let! rolledBack =
                            DigestStorage.candidates
                                runtimeSource
                                installation
                                clockZone
                                config.Time
                                token
                            |> Async.AwaitTask

                        Expect.isEmpty
                            (snd (Option.get rolledBack))
                            "The primary's local cutoff suppresses old occurrences after a database-clock rollback"

                        do! runFirst token |> Async.AwaitTask
                        let! afterRollback = smtpCounts () |> Async.AwaitTask

                        Expect.equal
                            afterRollback
                            additional
                            "Rolling the database date back produces no relay intake"

                        let! hiddenUnavailable =
                            grant owner (id fixture 933) worker (handler hiddenId) false
                            |> Async.AwaitTask

                        acceptedPeople hiddenUnavailable

                        // Riga reaches midnight at 22:00Z in November. Both polls see the
                        // November 26 occurrence and the advance is shorter than the attempt budget.
                        return afterRollback
                    }

                let! afterRollback =
                    Async.StartAsTask(verifyRetention (), cancellationToken = token)

                let verifyMidnight () =
                    task {
                        let midnight = instant 26 22 0
                        do! setClock (midnight.AddSeconds(-10.))

                        let authorized =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let unblock =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let blockedRelay
                            (released: Released<EmailAddress * Map<DigestCountKind, int64>>)
                            ct
                            =
                            task {
                                authorized.TrySetResult() |> ignore
                                do! unblock.Task.WaitAsync(ct: CancellationToken)
                                let recipient, _ = released.Value

                                return!
                                    DigestSmtp.send
                                        ignore
                                        config.Smtp
                                        (EmailAddress.format recipient)
                                        "Synthetic midnight digest"
                                        "Synthetic aggregate counts"
                                        ct
                            }

                        let firstPoll = first.RunDigests(config.Time, blockedRelay, ignore, token)

                        try
                            do! authorized.Task.WaitAsync(TimeSpan.FromSeconds 10.)
                            do! setClock (midnight.AddSeconds 5.)
                            do! runSecond token

                            let! overlapping = recorded database

                            Expect.contains
                                overlapping
                                (disabledId, "2026-11-26", None)
                                "The first authorization remains in flight on its original day"

                            Expect.isFalse
                                (overlapping |> List.exists (fun (_, day, _) -> day = "2026-11-27"))
                                "The second host cannot authorize the same occurrence after midnight"

                            let! intake = smtpCounts ()

                            Expect.equal
                                intake
                                afterRollback
                                "The second host submitted nothing while the first relay waited"
                        finally
                            unblock.TrySetResult() |> ignore

                        let! _ = firstPoll
                        do! runSecond token

                        let! afterOverlap = recorded database

                        Expect.contains
                            afterOverlap
                            (disabledId, "2026-11-26", Some "RELAY_ACCEPTED")
                            "SMTP acceptance after midnight settles the original authorization"

                        let! dated =
                            DatabaseSession.read database.OwnerSource token (fun connection ->
                                DatabaseSession.rows
                                    connection
                                    """SELECT scheduled_date,authorized_date,completed_at >= $1
                                       FROM claimgrind.digest_runs WHERE actor_id=$2 AND authorized_date=DATE '2026-11-26'"""
                                    [| box midnight; box disabledId |]
                                    token)

                        let evidence = List.exactlyOne dated

                        Expect.equal
                            (DatabaseSession.value<DateOnly> 0 evidence,
                             DatabaseSession.value<DateOnly> 1 evidence,
                             DatabaseSession.value<bool> 2 evidence)
                            (DateOnly(2026, 11, 26), DateOnly(2026, 11, 26), true)
                            "Settling the attempt preserves both dates and observes the acknowledgement after midnight"

                        let! finalIntake = smtpCounts ()
                        let acceptedIntake, rejectedIntake = afterRollback

                        Expect.equal
                            finalIntake
                            (acceptedIntake + 1L, rejectedIntake)
                            "Exactly the original authorization reaches the TLS relay"

                        return afterOverlap
                    }

                let! afterOverlap = verifyMidnight ()

                return afterOverlap
            }

        let! afterOverlap = verifySettlement () |> Async.AwaitTask

        let verifyProjectionRebuild () =
            task {
                let! _ = verified database

                let! checkpoint =
                    LedgerAdministration.head database.AdminSource database.MasterKey token

                do! enterMaintenance database

                let maintenance =
                    MaintenanceHandle.create 1L (Guid.Parse "10000000-0000-4000-8000-000000000099")
                    |> Option.get

                let! rebuilt =
                    ProjectionRebuild.rebuild
                        database.AdminSource
                        database.MasterKey
                        checkpoint
                        maintenance
                        token

                Expect.isOk
                    rebuilt
                    "Operational digest authorizations cannot block rebuilding derived projections"

                let! afterRebuild = recorded database

                Expect.equal
                    (Set.ofList afterRebuild)
                    (Set.ofList afterOverlap)
                    "Rebuild preserves attempts for the current day"
            }

        do! verifyProjectionRebuild () |> Async.AwaitTask

        return ()
    }

[<Tests>]
let tests =
    testCaseAsync
        "PostgreSQL daily digest uses local time, current rights and one SMTP attempt per day"
        (withDigestCalendar integration)
