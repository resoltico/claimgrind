module ClaimGrind.ServerTests.HostTransportTests

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

open System
open System.Net
open System.Net.Http
open Microsoft.Extensions.DependencyInjection
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Server
open ClaimGrind.TestSupport.HandlerStub
open ClaimGrind.TestSupport.TestServerFixture

let private peopleBody =
    Encoding.UTF8.GetBytes(
        $"""{{"operationId":"{operationId}","task":"people.register","binding":{{"kind":"PEOPLE","expectedRevision":0}},"inputs":{{"input:principal.kind":"HUMAN","input:principal.issuer":"https://issuer.example.test/realm","input:principal.subject":"person","input:profile.displayName":"Host transport person"}}}}"""
    )

let private body name =
    if name = "operation.preview" || name = "operation.execute" then
        Array.copy commandInput
    elif name = "session" || name = "session.logout" || name = "context" then
        Encoding.UTF8.GetBytes "{}"
    else
        ClaimGrind.TestSupport.RequestInputs.forEndpoint name |> WireWriter.bytes

let private parse bytes = JsonDocument.Parse(bytes: byte array)

let private loggedIn ready work =
    task {
        use host = new Host(ready)
        let! status, _ = host.Login()
        Expect.equal status 200 "Synthetic cookie login"
        let! token = host.Token()
        do! work host token
    }
    |> _.GetAwaiter().GetResult()

let private actorTarget (stub: Stub) endpoint =
    if endpoint = "people.grants" then
        let expected =
            Codec.decode Limits.MaximumRequestBytes Api.peopleGrants.Input (body endpoint)
            |> Result.defaultWith (string >> failtest)

        let actual =
            stub.Inputs
            |> List.choose (EndpointValues.tryInput Api.peopleGrants)
            |> List.last

        Expect.equal
            actual
            expected
            "The handler receives the typed target; its configured response is independent."

let private catalogueRoutes () =
    loggedIn true (fun host token ->
        task {
            let! status, bootstrap = host.Bootstrap()
            Expect.equal status 200 "Bootstrap GET"

            Expect.isOk (Codec.decode 100000 Api.session.Output bootstrap) "Bootstrap schema"

            let endpoints =
                Api.all
                |> List.filter (fun endpoint ->
                    match endpoint.Id with
                    | EndpointId.Host _ -> false
                    | EndpointId.Actor _ -> true)

            for endpoint in endpoints do
                let! status, response = host.Call((Api.id endpoint), body (Api.id endpoint), token)

                Expect.equal status 200 (Api.id endpoint)

                Expect.isOk
                    (StrictJson.read 100000 response |> Result.bind (Api.admitOutput endpoint))
                    "Typed response schema"

                actorTarget host.HandlerStub (Api.id endpoint)

            Expect.equal
                (host.HandlerStub.Calls |> List.sort)
                (endpoints |> List.map Api.id |> List.sort)
                "Every core endpoint exactly once"

            let! status, response = host.Call("session.logout", body "session.logout", token)
            Expect.equal status 200 "Logout"

            Expect.isOk (Codec.decode 100000 Api.logout.Output response) "Logout schema"

            let! status, _ = host.Call("context", body "context", token)
            Expect.equal status 401 "Revoked cookie cannot call core"
        })

[<Tests>]
let identityOutage =
    let check () =
        task {
            let services (services: IServiceCollection) =
                services.AddSingleton<IssuerMetadata>(fun _ ->
                    let handler =
                        { new HttpMessageHandler() with
                            override _.SendAsync(_, _) =
                                Task.FromResult(
                                    new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                                )
                        }

                    new IssuerMetadata(oidc, new HttpClient(handler), TimeProvider.System))
                |> ignore

            use host = new Host(true, serviceSetup = services)
            let! _ = host.Login()
            let! token = host.Token()
            let! status, _ = host.Call("context", body "context", token)
            Expect.equal status 200 "The existing local ticket still authorizes the request"

            let! status, bytes = host.Call("session.logout", body "session.logout", token)
            Expect.equal status 200 "Local sign-out completed"
            use document = JsonDocument.Parse(ReadOnlyMemory<byte> bytes)
            let handoff = document.RootElement.GetProperty("outcome").GetProperty("data")

            Expect.equal
                (handoff.GetProperty("kind").GetString())
                "LOCAL_ONLY"
                "No provider handoff"

            Expect.equal
                (handoff.GetProperty("reason").GetString())
                "IDENTITY_PROVIDER_UNAVAILABLE"
                "Typed provider outage"

            let! status, _ = host.Call("context", body "context", token)
            Expect.equal status 401 "The previous browser ticket was invalidated"
        }

    testCaseAsync
        "current browser sessions and local logout work during an issuer outage"
        (async { do! check () |> Async.AwaitTask })

/// Only an executed change is charged, and a change its budget cannot hold is refused before it runs.
let private changeBudget () =
    task {
        use host = new Host(true)
        let! status, _ = host.Login()
        Expect.equal status 200 "Synthetic cookie login"
        let! token = host.Token()
        let budget = host.Services.GetRequiredService<ChangeBudget>()

        let principal =
            PrincipalKey.human oidc.Issuer.AbsoluteUri "synthetic-human"
            |> Result.defaultWith (string >> failtest)

        let! refused, _ =
            host.Call(
                "operation.execute",
                body "operation.execute",
                token,
                fingerprint = String.replicate 64 "0"
            )

        Expect.equal refused 409 "A contract mismatch refuses the change"

        for endpoint in [ "operation.preview"; "context" ] do
            let! status, _ = host.Call(endpoint, body endpoint, token)
            Expect.equal status 200 endpoint

        Expect.equal budget.Retained 0 "Refused changes, reviews and reads are not charged"
        let! executed, _ = host.Call("operation.execute", body "operation.execute", token)
        Expect.equal executed 200 "A change within the budget runs"
        Expect.equal budget.Retained 1 "An executed change is charged"

        for charge in [ 65_536L; 1L ] do
            while budget.TryCharge(principal, charge) = Ok() do
                ()

        let before = host.HandlerStub.Inputs.Length
        // Insignificant whitespace is part of the body, so this change costs 60,000 bytes.
        let command = body "operation.execute"
        let large = Array.append command (Array.create (60_000 - command.Length) (byte ' '))
        use! response = host.CallResponse("operation.execute", large, token)
        Expect.equal (int response.StatusCode) 429 "A change over the budget is refused"
        let advised = string response.Headers.RetryAfter |> int

        // At most the minimum charge was left: 60,000 bytes at 18,641.35 a second take 3.2 seconds.
        Expect.isTrue (advised = 3 || advised = 4) $"The refusal names its wait, not {advised}"

        Expect.equal
            host.HandlerStub.Inputs.Length
            before
            "The refused change never reached the core"
    }

let private handshakeRefusals () =
    loggedIn true (fun host token ->
        task {
            for fingerprint in [ ""; String.replicate 64 "0" ] do
                let! status, response =
                    host.Call(
                        "operation.execute",
                        body "operation.execute",
                        token,
                        fingerprint = fingerprint
                    )

                Expect.equal status 409 "Contract refusal"
                use payload = parse response

                Expect.equal
                    (payload.RootElement.GetProperty("hostFailure").GetProperty("code").GetString())
                    "CONTRACT_MISMATCH"
                    "Typed host failure"

            let! status, _ =
                host.Send(
                    HttpMethod.Post,
                    "/api/operation.execute",
                    Some(body "operation.execute"),
                    [
                        "Origin", origin.GetLeftPart(UriPartial.Authority)
                        "X-ClaimGrind-Antiforgery", token
                    ]
                )

            Expect.equal status 409 "Missing header"
            Expect.isEmpty host.HandlerStub.Calls "No factory/core dispatch on mismatch"
            Expect.isNone host.HandlerStub.Principal "No actor factory on mismatch"
            let! status, _ = host.Call("operation.execute", body "operation.execute", token)
            Expect.equal status 200 "Matching header"
            Expect.equal host.HandlerStub.Calls [ "operation.execute" ] "One matching dispatch"
        })

let private gateRefusals () =
    loggedIn true (fun host token ->
        task {
            let! status, _ =
                host.Call("operation.execute", body "operation.execute", "incorrect")

            Expect.equal status 403 "Antiforgery"

            let! status, _ =
                host.Call(
                    "case.get",
                    Encoding.UTF8.GetBytes
                        "{\"target\":{\"kind\":\"REFERENCE\",\"caseReference\":\"WEB-001\"},\"extra\":true}",
                    token
                )

            Expect.equal status 400 "Exact shape"
            let! status, _ = host.Send(HttpMethod.Get, "/api/case.get", None, [])
            Expect.equal status 405 "Wrong method"

            let! status, _ = host.Send(HttpMethod.Post, "/API/context", Some(body "context"), [])

            Expect.equal status 404 "No path aliases"

            let! status, _ =
                host.Send(HttpMethod.Post, "/api/unsupported.endpoint", Some [||], [])

            Expect.equal status 404 "Absent endpoint"
            Expect.isEmpty host.HandlerStub.Calls "Refusing guards never call core"
        })

let private outcomes () =
    loggedIn true (fun host token ->
        task {
            let accepted = receipt operationId "WEB-001"

            let values =
                [
                    ExecuteResult.Accepted accepted, "ACCEPTED"
                    ExecuteResult.AlreadyAccepted accepted, "ALREADY_ACCEPTED"
                    ExecuteResult.Rejected(
                        Refusal.Case(CaseRefusal.NotOffered CaseRequirement.Active)
                    ),
                    "REJECTED"
                    ExecuteResult.Failed CoreFault.StoreUnavailable, "FAILED"
                    ExecuteResult.OutcomeUnknown, "OUTCOME_UNKNOWN"
                ]

            for value, tag in values do
                host.HandlerStub.Execute <-
                    (fun (_, ct) ->
                        Expect.equal
                            ct
                            CancellationToken.None
                            "Dispatched mutations are not request-cancellable"

                        Task.FromResult value)

                let! status, response =
                    host.Call("operation.execute", body "operation.execute", token)

                let expectedStatus = if tag = "FAILED" then 503 else 200
                Expect.equal status expectedStatus "Only the definite dependency failure uses 503"

                Expect.isOk (Codec.decode 100000 Api.operationExecute.Output response) "Schema"

                use payload = parse response

                Expect.equal
                    (payload.RootElement.GetProperty("operationId").GetGuid())
                    operationId
                    "Every outcome, including refusal, echoes admitted request identity"

                Expect.equal
                    (payload.RootElement.GetProperty("outcome").GetProperty("kind").GetString())
                    tag
                    "Outcome identity"
        })

let private peopleCancellation () =
    loggedIn true (fun host token ->
        task {
            host.HandlerStub.ExecutePeople <-
                fun (request, ct) ->
                    Expect.equal
                        ct
                        CancellationToken.None
                        "People mutations are not request-cancellable"

                    Task.FromResult(ExecuteResult.Accepted(peopleReceipt request))

            let! status, response = host.Call("operation.execute", peopleBody, token)

            Expect.equal status 200 "People dispatch"

            Expect.isOk
                (Codec.decode 100000 Api.operationExecute.Output response)
                "People response"
        })

let private malformedWire () =
    loggedIn true (fun host token ->
        task {
            let source = Encoding.UTF8.GetString commandInput

            let changes =
                [
                    for value in [ "-1"; "9007199254740992"; "1.0"; "1e0"; "\"1\"" ] do
                        yield "\"expectedRevision\":0", "\"expectedRevision\":" + value
                    yield "Synthetic claimant", "bad\\u0000name"
                    yield "Synthetic claimant", "bad\\ufdd0name"
                    yield "Synthetic claimant", "bad\\ud800name"
                ]

            for before, after in changes do
                let changed = source.Replace(before, after)
                Expect.notEqual changed source "Negative control changes actual bytes"

                let! status, _ =
                    host.Call("operation.execute", Encoding.UTF8.GetBytes changed, token)

                Expect.equal status 400 "Permanent malformed format refuses before dispatch"

            Expect.isEmpty host.HandlerStub.Calls "Malformed wire never reaches Application"
        })

let private businessFormatRefusals () =
    task {
        use! fixture = OidcCoreFixture.createFor oidc.Issuer.AbsoluteUri "synthetic-human"
        do! fixture.WaitForFreshBrowserProof()

        use host =
            new Host(
                true,
                forActor = fixture.Actor,
                installationId = fixture.InstallationId,
                sessions = fixture.Sessions
            )

        let! _ = host.LoginProtected()

        Expect.equal
            fixture.ProtectedSessionCount
            1L
            "The fixture authenticated a protected browser"

        let! token = host.Token()
        let fresh = ClaimGrind.TestSupport.OperationIds.fresh ()

        let source =
            (Encoding.UTF8.GetString commandInput).Replace(string operationId, string fresh)

        for before, after, field in
            [
                "\"LV\"", "\"Latvia\"", "incidentCountry"
                "2026-08-01", "not-a-date", "incidentDate"
                "\"1.00\"", "\"one\"", "claimedAmount"
                "\"EUR\"", "\"euros\"", "claimedCurrency"
            ] do
            let changed = source.Replace(before, after)
            Expect.notEqual changed source "Control changes the authored input."

            let! status, response =
                host.Call("operation.execute", Encoding.UTF8.GetBytes changed, token)

            Expect.equal status 200 "Business format refusal is a typed outcome."

            match Codec.decode 100000 Api.operationExecute.Output response with
            | Ok(RepresentationReply.Data {
                                              Outcome = ExecuteResult.Rejected value
                                          }) ->
                match value with
                | Refusal.InvalidInput issues ->
                    let fields =
                        InputIssues.toList issues
                        |> List.map (fun issue -> InputTarget.token issue.Target)

                    Expect.equal fields [ field ] "The malformed business field is identified."
                | _ -> failtest "Malformed business format must produce input issues."
            | _ -> failtest "Malformed business format must produce a typed rejection."
    }
    |> _.GetAwaiter().GetResult()

let private readiness () =
    for ready, status in [ true, 200; false, 503 ] do
        use host = new Host(ready)

        for path, expected in [ "/health/live", 200; "/health/ready", status ] do
            let actual, _ = host.Send(HttpMethod.Get, path, None, []).GetAwaiter().GetResult()
            Expect.equal actual expected "Process and database conditions are separate"

        let actual, _ =
            host.Send(HttpMethod.Post, "/health/ready", None, []).GetAwaiter().GetResult()

        Expect.equal actual 405 "Readiness is GET only"
        Expect.isEmpty host.HandlerStub.Calls "Health has no actor facade"

let private peoplePreview () =
    task {
        use! fixture = OidcCoreFixture.createFor oidc.Issuer.AbsoluteUri "synthetic-human"
        do! fixture.WaitForFreshBrowserProof()

        use host =
            new Host(
                true,
                forActor = fixture.Actor,
                installationId = fixture.InstallationId,
                sessions = fixture.Sessions
            )

        let! _ = host.LoginProtected()
        let! token = host.Token()
        let fresh = ClaimGrind.TestSupport.OperationIds.fresh ()

        let input =
            (Encoding.UTF8.GetString peopleBody).Replace(string operationId, string fresh)
            |> Encoding.UTF8.GetBytes

        let original = fixture.EntryCount
        let! status, response = host.Call("operation.preview", input, token)
        Expect.equal status 200 "People preview uses the unified route"

        match Codec.decode 100000 Api.operationPreview.Output response with
        | Ok(RepresentationReply.Data {
                                          OperationId = id
                                          Outcome = Outcome.Succeeded(Previewed.Reviewed review)
                                      }) ->
            Expect.equal id fresh "Original operation identity"

            Expect.equal
                review.Target
                (ReviewTarget.Person None)
                "Registration has no accepted actor target"

            match review.Changes.Head.Description with
            | PartDescription.Person changes ->
                Expect.equal
                    changes.Enabled
                    (Some { Before = None; After = Some true })
                    "Creation begins absent and proposes enabled"
            | _ -> failtest "Expected person part description"
        | _ -> failtest "Expected a DATA people review"

        let! humanStatus, human =
            host.Call("operation.preview", input, token, representation = Representation.Human)

        Expect.equal humanStatus 200 "Same preview is observed through HUMAN"

        match Codec.decode 100000 Api.operationPreview.Output human with
        | Ok(RepresentationReply.Human {
                                           OperationId = id
                                           Outcome = HumanPreviewResult.Reviewed review
                                       }) ->
            Expect.equal id fresh "HUMAN echoes the same command identity"

            Expect.isFalse
                (review.Presentation.Changes
                 |> List.exists (fun change -> change.LabelId = "label.enabled"))
                "HUMAN omits the account's creation default"

            Expect.isTrue
                (review.Presentation.Changes
                 |> List.exists (fun change -> change.LabelId = "field.profile.displayName.label"))
                "Registration profile is a supplied change"
        | _ -> failtest "Expected a HUMAN people review"

        Expect.equal fixture.EntryCount original "Preview records nothing"

        let! status, response =
            host.Call("operation.execute", input, token, representation = Representation.Human)

        Expect.equal status 200 "A refusal is a reply"

        match Codec.decode 100000 Api.operationExecute.Output response with
        | Ok(RepresentationReply.Human {
                                           OperationId = id
                                           Outcome = HumanExecuteResult.Rejected(HumanRejection.Refused advice)
                                       }) ->
            Expect.equal id fresh "The refusal echoes the reviewed command"

            Expect.equal
                advice.Message.MessageId
                "diagnostic.APPROVAL_REQUIRED"
                "The session alone does not carry out what was reviewed"
        | other -> failtestf "Expected a request for an approval: %A" other

        Expect.equal fixture.EntryCount original "The refused command records nothing"

        let submission =
            match Codec.decode 100000 Api.operationExecute.Input input with
            | Ok value -> value
            | Error problem -> failtestf "The synthetic command decodes: %A" problem

        let principal =
            PrincipalKey.human oidc.Issuer.AbsoluteUri "synthetic-human"
            |> Result.defaultWith (string >> failtest)

        let! _ =
            ClaimGrind.TestSupport.ApprovedService.executeSubmission
                (fixture.Actor principal)
                submission
                System.Threading.CancellationToken.None

        let! dataStatus, data = host.Call("operation.execute", input, token)
        Expect.equal dataStatus 200 "Observe the same accepted command through DATA"

        match Codec.decode 100000 Api.operationExecute.Output data with
        | Ok(RepresentationReply.Data {
                                          Outcome = ExecuteResult.AlreadyAccepted {
                                                                                      Subject = ReceiptSubject.People receipt
                                                                                  }
                                      }) ->
            Expect.equal
                (receipt.Effects |> List.map _.Act)
                [ TaskId.ofLiteral "people.register" ]
                "DATA retains the single accepting person part without another acceptance"
        | _ -> failtest "Expected same acceptance through DATA"

        let! humanStatus, human =
            host.Call("operation.execute", input, token, representation = Representation.Human)

        Expect.equal humanStatus 200 "The exact command is re-observed as HUMAN"

        match Codec.decode 100000 Api.operationExecute.Output human with
        | Ok(RepresentationReply.Human {
                                           OperationId = id
                                           Outcome = HumanExecuteResult.AlreadyAccepted document
                                       }) ->
            Expect.equal id fresh "Representation does not allocate an acceptance identity"

            Expect.isTrue
                (document.Screen.Regions
                 |> List.exists (fun region -> region.Role = RegionRole.Facts))
                "Actual people receipt supplies its outcome facts"

            Expect.equal
                document.Subject
                (DocumentSubject.Receipt(ClaimGrind.TestSupport.CaseFixtures.operationId id))
                "HUMAN receipt owns the accepted operation identity"
        | _ -> failtest "Expected same acceptance through HUMAN"

        let changed =
            let authored =
                Codec.decode 100000 Api.operationExecute.Input input
                |> Result.defaultWith (string >> failtest)

            OperationSubmission.admit
                { authored.Envelope with
                    Inputs =
                        Map.add
                            (TaskInputId.Target InputTarget.ProfileDisplayName)
                            (SubmissionValue.Text "Changed after acceptance")
                            authored.Envelope.Inputs
                }
            |> Result.defaultWith (fun () -> failtest "Valid changed registration shape")
            |> Codec.encode Api.operationExecute.Input

        let! changedStatus, changedReply = host.Call("operation.execute", changed, token)

        Expect.equal
            changedStatus
            200
            "Same identity with changed business input is a typed refusal"

        match Codec.decode 100000 Api.operationExecute.Output changedReply with
        | Ok(RepresentationReply.Data {
                                          Outcome = ExecuteResult.Rejected Refusal.IdempotencyConflict
                                      }) -> ()
        | _ -> failtest "Changed input cannot reuse the accepted operation identity"

        Expect.equal
            fixture.EntryCount
            (original + 1)
            "Registration and profile effects share one accepted operation root"
    }
    |> _.GetAwaiter().GetResult()

let private completionFailure () =
    loggedIn true (fun host token ->
        task {
            let invalid =
                { receipt operationId "WEB-001" with
                    Position = LedgerPosition.genesis
                }

            host.HandlerStub.Execute <- fun _ -> Task.FromResult(ExecuteResult.Accepted invalid)

            let! status, response =
                host.Call("operation.execute", body "operation.execute", token)

            Expect.equal status 500 "Encoding rejects the invalid core receipt"

            Expect.equal
                (HostFailureCodecs.decode response)
                (Ok(HostFailureCodecs.ofReason HostFailureReason.CompletedResponseFailed))
                "A returned core result is completed before response encoding"
        })

let private closedRuntime () =
    loggedIn true (fun host token ->
        task {
            host.HandlerStub.RuntimeAvailable <- false

            for endpoint in [ "context"; "operation.preview"; "operation.execute" ] do
                let! status, response = host.Call(endpoint, body endpoint, token)
                Expect.equal status 503 "Closed runtime refuses before invocation"

                Expect.equal
                    (HostFailureCodecs.decode response)
                    (Ok(HostFailureCodecs.ofReason HostFailureReason.RuntimeStopping))
                    "The refusal declares that execution did not start"

            Expect.isNone host.HandlerStub.Principal "Denied work never invokes the actor factory"
            Expect.isEmpty host.HandlerStub.Calls "No core call after runtime leases close"
        })

let private principalAdmission () =
    task {
        use! fixture = OidcCoreFixture.createFor oidc.Issuer.AbsoluteUri "synthetic-human"
        do! fixture.WaitForFreshBrowserProof()

        use host =
            new Host(
                true,
                forActor = fixture.Actor,
                installationId = fixture.InstallationId,
                sessions = fixture.Sessions
            )

        let! _ = host.LoginProtected()
        let! token = host.Token()
        let originalEntries = fixture.EntryCount

        let target kind issuer subject =
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes
                {|
                    operationId = Guid.CreateVersion7().ToString("D")
                    task = "people.register"
                    binding =
                        {|
                            kind = "PEOPLE"
                            expectedRevision = 0L
                        |}
                    inputs =
                        Map.ofList["input:principal.kind", kind
                                   "input:principal.issuer", issuer
                                   "input:principal.subject", subject
                                   "input:profile.displayName", "Principal boundary person"]
                |}

        let samples =
            [
                "HUMAN", "https://ISSUER.example.test/realm", "person"
                "HUMAN", "https://issuer.example.test/realm?x=1", "person"
                "HUMAN", "https://user@issuer.example.test/realm", "person"
                "HUMAN", "https://issuer.example.test/realm#part", "person"
                "HUMAN", "https://issuer.example.test/realm", " "
                "HUMAN", "https://issuer.example.test/realm", String.replicate 257 "🙂"
                "SERVICE", "https://issuer.example.test/realm", String.replicate 257 "x"
                "HUMAN", "https://issuer.example.test/" + String.replicate 2048 "x", "person"
            ]

        for kind, issuer, subject in samples do
            let input = target kind issuer subject

            let admitted = Codec.decode 100000 Api.operationExecute.Input input |> Result.isOk

            Expect.equal admitted true "Generic wire syntax does not claim identity admission"

            let! status, response = host.Call("operation.execute", input, token)
            Expect.equal status 200 "Principal content is an Application refusal."

            match Codec.decode 100000 Api.operationExecute.Output response with
            | Ok(RepresentationReply.Data {
                                              Outcome = ExecuteResult.Rejected refusal
                                          }) ->
                Expect.equal
                    (Error refusal)
                    (PrincipalKey.ofKind
                        (Vocabulary.tryParse PrincipalKind.vocabulary kind |> Option.get)
                        issuer
                        subject)
                    "Application preserves the authoritative identity refusal."
            | _ -> failtest "Invalid principal must receive a typed refusal."

        Expect.equal fixture.EntryCount originalEntries "Refused principal inputs append nothing."
    }
    |> _.GetAwaiter().GetResult()

[<Tests>]
let tests =
    testList
        "HTTP service"
        [
            testCase
                "generic principal syntax reaches Application admission without recording refusals"
                principalAdmission
            testCase "people execution preserves mutation cancellation semantics" peopleCancellation
            testCase "raw malformed numeric and unsafe Unicode inputs cannot dispatch" malformedWire
            testCase
                "business scalar formats reject through real Application after HTTP dispatch"
                businessFormatRefusals
            testCase "all registered endpoints use the registry and typed handlers" catalogueRoutes
            testCase "people preview reaches the shared core without recording" peoplePreview
            testCase "core completion precedes response encoding failure" completionFailure
            testCase
                "closed runtime preserves typed read preview and execute failures"
                closedRuntime
            testCase
                "matching contract dispatches; missing and different contracts never dispatch"
                handshakeRefusals
            testCaseAsync
                "a change over its principal's budget is refused before it runs"
                (async { do! changeBudget () |> Async.AwaitTask })
            testCase
                "antiforgery, shapes, methods and literal paths have refusing controls"
                gateRefusals
            testCase
                "every execute outcome reaches HTTP without cancellation reclassification"
                outcomes
            testCase "live and ready are exact read-only operational probes" readiness
        ]
    |> testSequenced

[<Tests>]
let installationBinding =
    testCaseAsync
        "stale installation binding cannot execute or inspect operations in another installation"
        (async {
            use! fixture =
                OidcCoreFixture.createFor oidc.Issuer.AbsoluteUri "synthetic-human"
                |> Async.AwaitTask

            do! fixture.WaitForFreshBrowserProof() |> Async.AwaitTask

            use host =
                new Host(
                    true,
                    forActor = fixture.Actor,
                    installationId = fixture.InstallationId,
                    sessions = fixture.Sessions
                )

            let! _ = host.LoginProtected() |> Async.AwaitTask
            let! token = host.Token() |> Async.AwaitTask
            let before = fixture.EntryCount

            for endpoint, input in
                [
                    "operation.execute", body "operation.execute"
                    "operation.preview", body "operation.preview"
                    "operation.get",
                    Encoding.UTF8.GetBytes
                        "{\"operationId\":\"10000000-0000-7000-8000-000000000099\"}"
                ] do
                let! status, response =
                    host.Call(
                        endpoint,
                        input,
                        token,
                        installation = "90000000-0000-4000-8000-000000000099"
                    )
                    |> Async.AwaitTask

                Expect.equal status 409 "An installation mismatch is rejected before the action"
                use json = System.Text.Json.JsonDocument.Parse response

                Expect.equal
                    (json.RootElement.GetProperty("hostFailure").GetProperty("code").GetString())
                    "INSTALLATION_MISMATCH"
                    "Stable replacement-installation diagnostic"

                Expect.equal
                    (json.RootElement.GetProperty("hostFailure").GetProperty("phase").GetString())
                    "NOT_STARTED"
                    "The stale request did not start"

            Expect.equal fixture.EntryCount before "No acceptance was appended"

            let! status, _ =
                host.Call(
                    "operation.get",
                    Encoding.UTF8.GetBytes
                        "{\"operationId\":\"10000000-0000-7000-8000-000000000099\"}",
                    token
                )
                |> Async.AwaitTask

            Expect.equal status 200 "Matching installation positive control"

            Expect.equal fixture.EntryCount before "The matching lookup appends nothing"

            let headers =
                [
                    "Origin", origin.GetLeftPart(UriPartial.Authority)
                    "X-ClaimGrind-Antiforgery", token
                    "ClaimGrind-Contract", ContractIdentity.value
                ]

            for supplied, expected in
                [
                    [ "not-a-uuid" ], HeaderProblemReason.Invalid
                    [ fixture.InstallationId.ToString("D"); fixture.InstallationId.ToString("D") ],
                    HeaderProblemReason.Duplicate
                ] do
                let! status, bytes =
                    host.Send(
                        HttpMethod.Post,
                        "/api/operation.preview",
                        Some(body "operation.preview"),
                        headers
                        @ (supplied |> List.map (fun value -> "ClaimGrind-Installation", value))
                    )
                    |> Async.AwaitTask

                Expect.equal
                    status
                    400
                    "Malformed or duplicate optional installation binding refuses"

                match HostFailureCodecs.decode bytes with
                | Ok failure ->
                    Expect.equal
                        failure.Problem
                        (Some(HostInputProblem.Header(HostInputHeader.Installation, expected)))
                        "The installation header has its own closed problem"
                | Error problem -> failtestf "Couldn't decode the header problem: %A" problem

            let! absent, _ =
                host.Send(
                    HttpMethod.Post,
                    "/api/operation.preview",
                    Some(body "operation.preview"),
                    headers
                )
                |> Async.AwaitTask

            Expect.equal
                absent
                200
                "Existing browser preview without the optional binding remains supported"

            let! matching, _ =
                host.Call(
                    "operation.preview",
                    body "operation.preview",
                    token,
                    installation = fixture.InstallationId.ToString("D")
                )
                |> Async.AwaitTask

            Expect.equal matching 200 "Explicit matching preview binding reaches the core"

            let problem endpoint headers bytes =
                async {
                    let! status, response =
                        host.Send(HttpMethod.Post, "/api/" + endpoint, Some bytes, headers)
                        |> Async.AwaitTask

                    Expect.equal status 400 "The host refuses structural input"

                    Expect.isFalse
                        ((Encoding.UTF8.GetString response).Contains "synthetic-private")
                        "Diagnostic data excludes submitted names and values"

                    match HostFailureCodecs.decode response with
                    | Ok failure ->
                        Expect.equal failure.Code HostFailureCode.InputInvalid "Stable failure code"

                        Expect.equal
                            failure.Phase
                            (Some ExecutionPhase.NotStarted)
                            "No action started"

                        return failure.Problem
                    | Error error -> return failtestf "Host diagnostic: %A" error
                }

            let! missing = problem "operation.execute" headers (body "operation.execute")

            Expect.equal
                missing
                (Some(
                    HostInputProblem.Header(
                        HostInputHeader.Installation,
                        HeaderProblemReason.Missing
                    )
                ))
                "A required header is identified before request-body admission"

            let! representation =
                problem
                    "operation.preview"
                    (headers @ [ "ClaimGrind-Representation", "synthetic-private" ])
                    (body "operation.preview")

            Expect.equal
                representation
                (Some(
                    HostInputProblem.Header(
                        HostInputHeader.Representation,
                        HeaderProblemReason.Invalid
                    )
                ))
                "An invalid representation header is identified by its declared name"

            let boundHeaders =
                headers @ [ "ClaimGrind-Installation", fixture.InstallationId.ToString("D") ]

            let utf8 (text: string) = Encoding.UTF8.GetBytes text

            for input, pointer, reason in
                [
                    utf8 "{", "", BodyProblemReason.NotJson
                    utf8 "\uFEFF{}", "", BodyProblemReason.Bom
                    [| 0xffuy |], "", BodyProblemReason.Encoding
                    utf8 "{\"synthetic-private\":1,\"synthetic-private\":2}",
                    "",
                    BodyProblemReason.Duplicate
                    utf8 (String.replicate 33 "[" + "0" + String.replicate 33 "]"),
                    "",
                    BodyProblemReason.Depth
                    utf8 "1.5", "", BodyProblemReason.Number
                    utf8 "\"\\uD800\"", "", BodyProblemReason.Unicode
                    utf8 "{\"synthetic-private\":\"synthetic-private\"}",
                    "",
                    BodyProblemReason.MemberUnknown
                    utf8 "{}", "", BodyProblemReason.MemberMissing
                    utf8 "{\"operationId\":\"synthetic-private\"}",
                    "/operationId",
                    BodyProblemReason.Schema
                ] do
                let! actual = problem "operation.get" boundHeaders input

                Expect.equal
                    actual
                    (Some(HostInputProblem.Body(pointer, reason)))
                    "Classified authenticated body problem"

            Expect.equal fixture.EntryCount before "No preview path can append an acceptance"

        })
