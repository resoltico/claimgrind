/// Commands that the core declares to need an approval, and the sign-in that gives it.
module ClaimGrind.Tests.ApprovedCommandTests

open System
open System.IO
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Application.Contracts
open ClaimGrind.Cli
open ClaimGrind.CommandLine
open ClaimGrind.Domain
open ClaimGrind.Json
open ClaimGrind.Presentation
open ClaimGrind.TestSupport
open ClaimGrind.Tests.ShellTestClock
open ClaimGrind.Wire

let private required result =
    result |> Result.defaultWith (fun error -> failtestf "%A" error)

let private sync (pending: Task<'value>) = pending.GetAwaiter().GetResult()
let private installation = Guid.Parse "90000000-0000-4000-8000-000000000001"
let private caseId = "10000000-0000-4000-8000-000000000001"

let private configuration =
    RemoteConfiguration.fromSettings (function
        | CliSetting.ServiceUrl -> Some "https://service.example/"
        | CliSetting.Issuer -> Some "https://identity.example.test/realm"
        | CliSetting.ClientId -> Some "synthetic-cli"
        | CliSetting.AuthMode -> Some "interactive"
        | _ -> None)
    |> required

let private person subject =
    PrincipalKey.human "https://identity.example.test/realm" subject |> required

let private context =
    match ResponseExamples.forRepresentation Representation.Data Api.context with
    | RepresentationReply.Data(Outcome.Succeeded({
                                                     Requester = RequesterState.Active actor
                                                 } as data)) ->
        { data with
            Requester =
                RequesterState.Active
                    { actor with
                        InstallationId = installation
                    }
        }
        |> Outcome.Succeeded
        |> RepresentationReply.Data
        |> Codec.encode Api.context.Output
    | _ -> failtest "Active requester fixture required"

let private erasureWith operationId =
    let submission =
        Submissions.create
            "case.erase"
            operationId
            (Binding.CaseErase(
                CaseSelector.Id(CaseId.create (Guid.Parse caseId) |> Option.get),
                Revision.first,
                ErasureReview.Token "11"
            ))
            Map.empty

    submission, Frames.create Api.operationExecute submission |> required

let private erasure () = erasureWith (OperationIds.fresh ())

let private reviewed (input: OperationSubmission) =
    Reviews.caseReview
        input.Task
        (Submissions.command input).Binding
        (Some ResponseExamples.snapshot)
        ResponseExamples.snapshot
        {
            ProductVersion = "synthetic"
            Basis = DomainInputs.workBasis
        }
    |> Previewed.Reviewed
    |> Outcome.Succeeded

let private refused = Refusal.Access AccessRefusal.ResourceUnavailable

/// What the synthetic service was sent: the path, the bearer value and the approval.
type private Sent =
    {
        Path: string
        Bearer: string
        Approval: string option
        ApprovalId: string option
        Proof: string option
        Body: string
    }

/// The service's answer to a read of the trail, and the proof it hands out with it.
type private Trail = Sent -> Outcome<DisclosureTrailPage> * string option

type private Service(preview: OperationSubmission -> Outcome<Previewed>, trail: Trail) =
    inherit HttpMessageHandler()
    let sent = ResizeArray<Sent>()
    member _.Sent = List.ofSeq sent

    override _.SendAsync(request, _) =
        task {
            let! body =
                match request.Content |> Option.ofObj with
                | Some content -> content.ReadAsStringAsync()
                | None -> Task.FromResult ""

            let path = (request.RequestUri |> nonNull).AbsolutePath

            let header (name: string) =
                match request.Headers.TryGetValues name with
                | true, values -> values |> nonNull |> Seq.exactlyOne |> Some
                | _ -> None

            let approval = header Approval.HeaderName

            let current =
                {
                    Path = path
                    Bearer = string request.Headers.Authorization
                    Approval = approval
                    ApprovalId = header Approval.IdHeaderName
                    Proof = header Approval.ProofHeaderName
                    Body = body
                }

            sent.Add current

            let input () =
                Codec.decode
                    Limits.MaximumRequestBytes
                    Api.operationPreview.Input
                    (Encoding.UTF8.GetBytes body)
                |> required

            let respond (bytes: byte array) = CliTransportFixture.response 200 bytes

            return
                match path with
                | "/api/disclosure.trail" ->
                    let outcome, proof = trail current

                    let response =
                        RepresentationReply.Data outcome
                        |> Codec.encode Api.disclosureTrail.Output
                        |> respond

                    proof
                    |> Option.iter (fun proof ->
                        response.Headers.Add(Approval.ProofHeaderName, proof))

                    response
                | "/api/context" -> respond context
                | "/api/operation.preview" ->
                    let input = input ()

                    RepresentationReply.Data
                        {
                            PreviewReply.OperationId = input.OperationId
                            Outcome = preview input
                        }
                    |> Codec.encode Api.operationPreview.Output
                    |> respond
                | "/api/operation.execute" ->
                    let refusal =
                        // The service's order: an ordinary refusal first, then the approval. An
                        // approved request ends in another refusal here, which needs no receipt.
                        if approval.IsSome then
                            refused
                        else
                            Refusal.ApprovalRequired

                    RepresentationReply.Data
                        {
                            ExecuteReply.OperationId = (input ()).OperationId
                            Outcome = ExecuteResult.Rejected refusal
                        }
                    |> Codec.encode Api.operationExecute.Output
                    |> respond
                | other -> failtestf "Unexpected path %s" other
        }

type private Run =
    {
        Exit: int
        Sent: Sent list
        Output: string
        Errors: string
        Fingerprints: string list
        Journal: int
    }

let private token (clock: Clock) value =
    AccessTokens.fromPartsAt
        {
            Clock = clock
            Utc = clock.GetUtcNow()
            Timestamp = clock.GetTimestamp()
        }
        "Bearer"
        value
        3600
    |> required

let private approvalToken =
    ApprovalToken.Admit "synthetic.approval.token" |> required

/// The approval sign-in, which takes as long as the person needs.
type private Answer = Clock -> Result<unit, CliFailure>

/// What `send` does with the whole client, with the approval sign-in replaced by `answer`.
let private runService
    (service: Service)
    (answer: Result<Answer, CliFailure> option)
    (document: byte array)
    (send: RemoteFrameProcessor -> int)
    =
    let directory = Directory.CreateTempSubdirectory "claimgrind-approved-"

    try
        use client = new HttpClient(service, false)

        use input = new MemoryStream(Array.append document [| byte '\n' |])

        use output = new MemoryStream()
        use errors = new MemoryStream()
        let clock = Clock()
        let first, renewed = token clock "first-token", token clock "renewed-token"
        let fingerprints = ResizeArray()
        let journal = Path.Combine(directory.FullName, "journal")

        let access =
            {
                Configuration = configuration
                Client = client
                TransferClient = client
                IsCurrent = fun _ -> true
                Discard = fun _ -> Task.FromResult()
                Clock = clock
                JournalDirectory = fun () -> Ok journal
                Approve =
                    answer
                    |> Option.map (
                        Result.map (fun answer ->
                            fun _ request _ ->
                                request (person "owner")
                                |> Option.map ApprovalFingerprint.text
                                |> Option.iter fingerprints.Add

                                answer clock
                                |> Result.map (fun () -> renewed, approvalToken)
                                |> Task.FromResult)
                    )
            }

        use processor =
            RemoteFrameProcessor.ForAuthenticatedTest(
                {
                    Input = input
                    Output = output
                    Errors = errors
                },
                access,
                first
            )

        let exit = send processor

        {
            Exit = exit
            Sent = service.Sent
            Output = Encoding.UTF8.GetString(output.ToArray())
            Errors = Encoding.UTF8.GetString(errors.ToArray())
            Fingerprints = List.ofSeq fingerprints
            Journal =
                if Directory.Exists journal then
                    Directory.GetFiles journal |> Array.length
                else
                    0
        }
    finally
        directory.Delete true

let private runWith preview answer document send =
    use service =
        new Service(preview, (fun _ -> failtest "The trail is not read here."))

    runService service answer document send

let private approves: Result<Answer, CliFailure> option = Some(Ok(fun _ -> Ok()))

let private runDocument preview answer batch document =
    runWith preview answer document (fun processor ->
        if batch then
            processor.Session CancellationToken.None
        else
            processor.Call CancellationToken.None)

let private run preview answer batch frame =
    runDocument preview answer batch (Frames.encodeInvocation frame)

/// After a refusal the client asks once whether its sign-in still stands; that is not under test.
let private requests run =
    match List.rev run.Sent with
    | last :: earlier when last.Path = "/api/context" && not earlier.IsEmpty -> List.rev earlier
    | _ -> run.Sent

let private paths run = requests run |> List.map _.Path

let private context' = "/api/context"
let private preview = "/api/operation.preview"
let private execute = "/api/operation.execute"

let private submissionSent path run =
    run.Sent
    |> List.find (fun sent -> sent.Path = path)
    |> _.Body
    |> Encoding.UTF8.GetBytes
    |> Codec.decode Limits.MaximumRequestBytes Api.operationPreview.Input
    |> required

let private fingerprintOf submission =
    ApprovalFingerprint.ofSubmission installation (person "owner") submission
    |> Option.get
    |> ApprovalFingerprint.text

[<Tests>]
let commands =
    testList
        "commands that need an approval"
        [
            testCase "the reviewed request is approved and sent unchanged" (fun () ->
                let submission, frame = erasure ()
                let run = run reviewed approves false frame

                Expect.equal
                    (requests run |> List.map (fun sent -> sent.Path, sent.Bearer, sent.Approval))
                    [
                        context', "Bearer first-token", None
                        preview, "Bearer first-token", None
                        execute, "Bearer renewed-token", Some "synthetic.approval.token"
                    ]
                    "The free review comes first; only the execution carries the approval"

                let body path =
                    run.Sent |> List.find (fun sent -> sent.Path = path) |> _.Body

                Expect.equal (body execute) (body preview) "What was reviewed is what is sent"

                Expect.equal
                    run.Fingerprints
                    [ fingerprintOf submission ]
                    "The person signs exactly this request, once"

                Expect.stringContains run.Errors ("case.erase " + caseId) "Shows the submitted ID"

                Expect.isFalse
                    (run.Errors.Contains "synthetic.approval"
                     || run.Output.Contains "synthetic.approval")
                    "The approval is never printed")
            testCase "every review says whether its command needs an approval" (fun () ->
                let input, _ = erasure ()

                let encoded =
                    RepresentationReply.Data
                        {
                            PreviewReply.OperationId = input.OperationId
                            Outcome = reviewed input
                        }
                    |> Codec.encode Api.operationPreview.Output
                    |> Encoding.UTF8.GetString

                let decode (text: string) =
                    Encoding.UTF8.GetBytes text
                    |> Codec.decode Limits.MaximumResponseBytes Api.operationPreview.Output

                let statement = ",\"requiresApproval\":true"
                Expect.stringContains encoded statement "Data for other clients"
                Expect.isOk (decode encoded) "As declared"
                Expect.isError (decode (encoded.Replace(statement, ""))) "Silence contradicts it"

                match reviewed input with
                | Outcome.Succeeded(Previewed.Reviewed review) ->
                    Expect.stringContains
                        (string (HumanReviewDocument.ofSubmission input review))
                        "notice.approvalNeeded"
                        "And a notice for people"
                | other -> failtestf "Expected a review, not %A" other)
            testCase "an ID the client assigns is reviewed, approved and sent alike" (fun () ->
                let submission, frame = erasure ()

                let withoutId =
                    (Encoding.UTF8.GetString(Frames.encodeInvocation frame))
                        .Replace($"\"operationId\":\"{submission.OperationId}\",", "")

                Expect.isFalse (withoutId.Contains "operationId") "The caller chose no ID"

                let run = runDocument reviewed approves false (Encoding.UTF8.GetBytes withoutId)

                let sent = submissionSent execute run
                Expect.equal sent (submissionSent preview run) "One ID throughout"

                Expect.equal
                    run.Fingerprints
                    [ fingerprintOf sent ]
                    "The approval covers the ID that is sent"

                Expect.equal run.Journal 0 "A definite refusal leaves no recovery record")
            testCase "a request that would be refused anyway asks nobody" (fun () ->
                let run = run (fun _ -> Outcome.Rejected refused) approves false (snd (erasure ()))

                Expect.isEmpty run.Fingerprints "No sign-in"

                Expect.equal (paths run) [ context'; preview; execute ] "The service answers it"

                Expect.isEmpty (run.Sent |> List.choose _.Approval) "Without an approval")
            testCase "an approval that fails sends nothing and keeps no recovery record" (fun () ->
                for failure, exit in
                    [
                        CliFailure.AuthenticationTimeout, ExitCode.Failed
                        CliFailure.AuthenticationFailed, ExitCode.Failed
                    ] do
                    let run =
                        run reviewed (Some(Ok(fun _ -> Error failure))) false (snd (erasure ()))

                    Expect.equal (paths run) [ context'; preview ] "Nothing was executed"

                    Expect.equal run.Exit (ExitCode.value exit) "The cause decides the exit code"

                    Expect.stringContains run.Output "\"step\":\"APPROVAL\"" "Names the step"

                    Expect.stringContains run.Output "\"delivery\":\"NOT_SENT\"" "Nothing was sent"

                    Expect.equal run.Journal 0 "Nothing to recover")
            testCase "without the approvals setting nobody is told to sign in" (fun () ->
                let missing =
                    CliFailure.ConfigurationIssue(
                        CliSetting.ApprovalClientId,
                        ConfigurationIssue.Missing
                    )

                let failed = run reviewed (Some(Error missing)) false (snd (erasure ()))
                let asked = run reviewed approves false (snd (erasure ()))
                let invitation = "Sign in again"
                Expect.stringContains asked.Errors invitation "What a person who can approve reads"
                Expect.isFalse (failed.Errors.Contains invitation) "Nobody is asked"
                Expect.equal (paths failed) [ context' ] "Not even the review is sent"
                Expect.equal failed.Exit (ExitCode.value ExitCode.Configuration) "The cause"
                Expect.stringContains failed.Output "\"step\":\"APPROVAL\"" "Names the step"
                Expect.equal failed.Journal 0 "Nothing to recover")
            testCase "an ID the client assigned outlives a slow approval" (fun () ->
                // The review was left open for most of the ID's life, and the sign-in takes just under
                // its two minutes.
                let opened = Clock().GetUtcNow() - TimeSpan.FromMinutes 8.5
                let _, frame = erasureWith (OperationIds.at opened)
                let slow: Answer = fun clock -> Ok(clock.Advance(TimeSpan.FromSeconds 119.))

                let run =
                    runWith reviewed (Some(Ok slow)) [||] (fun processor ->
                        (processor.Exchange(Frames.provisional frame, CancellationToken.None)
                         |> sync)
                            .ExitCode)

                let sent = submissionSent execute run
                let operation = OperationId.create sent.OperationId |> Option.get
                let arrival = Clock().GetUtcNow() + TimeSpan.FromSeconds 119.
                Expect.isTrue (OperationLifetime.admits arrival operation) "Still accepted"
                Expect.equal sent (submissionSent preview run) "Reviewed under the ID that is sent"
                Expect.equal run.Fingerprints [ fingerprintOf sent ] "And approved under it")
            testCase "a batch cannot ask, and says how to send the line" (fun () ->
                let run = run reviewed approves true (snd (erasure ()))
                Expect.isEmpty run.Fingerprints "A batch opens no sign-in"
                Expect.equal (paths run) [ context'; execute ] "The service refuses the line"
                Expect.stringContains run.Output "APPROVAL_REQUIRED" "Its own refusal"
                Expect.stringContains run.Errors "claimgrind call" "And what to do instead")
            testCase "a service account is not asked" (fun () ->
                let run = run reviewed None false (snd (erasure ()))
                Expect.equal (paths run) [ context'; execute ] "The service decides"
                Expect.stringContains run.Output "APPROVAL_REQUIRED" "Its own refusal")
            testCase "an ordinary change is neither reviewed first nor approved" (fun () ->
                let run =
                    run reviewed approves false (CliTransportFixture.frame "operation.execute")

                Expect.isEmpty run.Fingerprints "No sign-in"
                Expect.equal (paths run) [ context'; execute ] "Sent as before")
        ]

/// One page of the trail for each entry, the last without a cursor.
let private page cursor =
    match ResponseExamples.forRepresentation Representation.Data Api.disclosureTrail with
    | RepresentationReply.Data(Outcome.Succeeded(page: DisclosureTrailPage)) ->
        Outcome.Succeeded { page with NextCursor = cursor }
    | _ -> failtest "A page of the trail is an example"

let private trailRequest sent =
    Encoding.UTF8.GetBytes sent.Body
    |> Codec.decode Limits.MaximumRequestBytes Api.disclosureTrail.Input
    |> required

/// Two pages of one selection. The proof lasts for as many of them as `lasting` says.
let private twoPages lasting : Trail =
    let mutable proven = 0

    fun sent ->
        let request = trailRequest sent

        let cursor =
            if request.AfterCursor.IsNone then
                Some "older-events"
            else
                None

        match sent.Approval, sent.Proof with
        | Some _, _ -> page cursor, Some "1800000000.synthetic-proof"
        | None, Some _ when proven < lasting ->
            proven <- proven + 1
            page cursor, sent.Proof
        | _ -> Outcome.Rejected Refusal.ApprovalRequired, None

let private readTrail trail answer options =
    use service = new Service(reviewed, trail)
    use output = new MemoryStream()
    use errors = new MemoryStream()

    let prepared =
        Grammar.prepare
            (fun () -> failtest "A read has no operation ID")
            ([ "disclosure"; "trail"; "--kind"; "export"; "--format"; "json" ] @ options)
        |> required

    let run =
        runService service answer [||] (fun processor ->
            PageCommand.run
                {
                    Exchange = fun frame token -> processor.Exchange(frame, token)
                    Deliver = fun _ reply -> output.Write reply.Bytes
                    Output = fun bytes -> output.Write(bytes: byte array)
                    Errors = fun bytes -> errors.Write(bytes: byte array)
                }
                prepared
                CancellationToken.None
            |> sync)

    { run with
        Output = run.Output + Encoding.UTF8.GetString(output.ToArray())
        Errors = run.Errors + Encoding.UTF8.GetString(errors.ToArray())
    }

let private trailReads run =
    run.Sent |> List.filter (fun sent -> sent.Path = "/api/disclosure.trail")

[<Tests>]
let trail =
    testList
        "the disclosure trail in the command line"
        [
            testCase "one approval, after the free read, covers every page of --all" (fun () ->
                let run = readTrail (twoPages 1) approves [ "--all" ]
                Expect.equal run.Exit 0 run.Output

                match trailReads run with
                | [ free; approved; proven ] ->
                    Expect.equal
                        (free.Approval, free.ApprovalId, free.Proof)
                        (None, None, None)
                        "The service first says whether anything else is wrong"

                    Expect.equal
                        (approved.Approval, approved.Bearer)
                        (Some "synthetic.approval.token", "Bearer renewed-token")
                        "Then the approved read"

                    Expect.equal approved.Body free.Body "The same read"

                    Expect.equal
                        (proven.Approval, proven.ApprovalId, proven.Proof)
                        (None, None, Some "1800000000.synthetic-proof")
                        "The next page carries the proof alone"

                    let request = trailRequest approved
                    Expect.equal request.Kind (Some DisclosureKind.Export) "With its filter"

                    Expect.equal
                        run.Fingerprints
                        [
                            ApprovalFingerprint.ofTrail
                                installation
                                (person "owner")
                                (approved.ApprovalId |> Option.get |> Guid.Parse)
                                request
                            |> ApprovalFingerprint.text
                        ]
                        "The person signs exactly these filters, once"
                | other -> failtestf "Three reads, not %A" other

                Expect.stringContains run.Errors "Reading this needs your approval" "Says why"
                Expect.stringContains run.Errors "disclosure.trail" "And for what"

                for text in [ run.Output; run.Errors ] do
                    for secret in [ "synthetic-proof"; "synthetic.approval" ] do
                        Expect.isFalse (text.Contains secret) "Neither is printed")
            testCase "--all stops with the cursor when the proof ends" (fun () ->
                let run = readTrail (twoPages 0) approves [ "--all" ]
                Expect.hasLength run.Fingerprints 1 "No second sign-in"
                Expect.hasLength (trailReads run) 3 "The third read is refused"
                Expect.notEqual run.Exit 0 "Not everything was read"
                Expect.stringContains run.Output "\"nextCursor\":\"older-events\"" "The first page"
                Expect.stringContains run.Output "APPROVAL_REQUIRED" "Why it stops"
                Expect.stringContains run.Errors "older-events" "Where to go on")
            testCase "a read that would be refused anyway asks nobody" (fun () ->
                let run = readTrail (fun _ -> Outcome.Rejected refused, None) approves []
                Expect.isEmpty run.Fingerprints "No sign-in"
                Expect.hasLength (trailReads run) 1 "The service answers the free read")
            testCase "a requester who needs no approval is not asked" (fun () ->
                let run = readTrail (fun _ -> page None, None) approves []
                Expect.equal run.Exit 0 run.Output
                Expect.isEmpty run.Fingerprints "The service decides it"
                Expect.hasLength (trailReads run) 1 "One read")
            testCase "without the approvals setting nothing is read" (fun () ->
                let missing =
                    CliFailure.ConfigurationIssue(
                        CliSetting.ApprovalClientId,
                        ConfigurationIssue.Missing
                    )

                let run = readTrail (twoPages 1) (Some(Error missing)) []
                Expect.isEmpty (trailReads run) "Not even the free read"
                Expect.equal run.Exit (ExitCode.value ExitCode.Configuration) "The cause"
                Expect.isFalse (run.Errors.Contains "Sign in again") "Nobody is asked")
            testCase "an approval that fails reads nothing" (fun () ->
                let failed = Some(Ok(fun _ -> Error CliFailure.AuthenticationTimeout))
                let run = readTrail (twoPages 1) failed []
                Expect.hasLength (trailReads run) 1 "Only the free read"
                Expect.stringContains run.Output "\"step\":\"APPROVAL\"" "Names the step")
        ]

let private ask provider (session: MemoryTokenSession) token request =
    RequestApproval.ask
        configuration
        session
        (InteractiveAuthorization.approveWith
            (ShellIdentityFixture.interaction provider)
            provider
            provider.Issuer)
        "synthetic-approval"
        token
        request
        CancellationToken.None
    |> sync

[<Tests>]
let signIn =
    let submission, _ = erasure ()

    let request person =
        ApprovalFingerprint.ofSubmission installation person submission

    testList
        "the sign-in that approves"
        [
            testCase "it carries the fingerprint of the signed-in person's request" (fun () ->
                let clock = Clock()
                use provider = new ShellIdentityFixture.Provider(clock)
                provider.Subject <- Some "owner"
                use session = ShellIdentityFixture.session provider
                let access = ShellIdentityFixture.token session
                Expect.isNone provider.Nonce "An ordinary sign-in approves nothing"

                // The access token ends while the person approves, and its refresh names nobody.
                clock.Advance(TimeSpan.FromSeconds 45.)

                let current, approval = ask provider session access request |> required

                let expected = request (person "owner") |> Option.get |> ApprovalFingerprint.text

                Expect.equal provider.Nonce (Some expected) "The provider signs the fingerprint"

                Expect.equal
                    approval.Value
                    (ShellIdentityFixture.idToken
                        [
                            "iss", provider.Issuer.AbsoluteUri
                            "aud", "synthetic-approval"
                            "sub", "owner"
                            "nonce", expected
                        ])
                    "The approval is the ID token of the approvals client"

                Expect.isTrue (session.IsCurrent current) "The request goes with a usable token"
                Expect.equal provider.Refreshes 1 "Renewed, not signed in again"
                Expect.equal (string approval) "<redacted approval token>" "Never printed")
            testCase "without the person's name nobody is asked" (fun () ->
                use provider = new ShellIdentityFixture.Provider(Clock())
                provider.Subject <- None
                use session = ShellIdentityFixture.session provider
                let access = ShellIdentityFixture.token session

                match ask provider session access request with
                | Error failure -> Expect.equal failure CliFailure.AuthenticationFailed "Unnamed"
                | Ok _ -> failtest "Nothing can be approved"

                Expect.equal provider.SignIns 1 "Only the ordinary sign-in took place")
            testCase "another person who signs in meanwhile does not send it" (fun () ->
                let clock = Clock()
                use provider = new ShellIdentityFixture.Provider(clock)
                provider.Subject <- Some "owner"
                use session = ShellIdentityFixture.session provider
                let access = ShellIdentityFixture.token session
                clock.Advance(TimeSpan.FromSeconds 45.)
                provider.FailRefresh()

                let request person =
                    provider.Subject <- Some "somebody-else"
                    request person

                match ask provider session access request with
                | Error failure ->
                    Expect.equal failure CliFailure.AuthenticationFailed "The request is not sent"
                    Expect.equal provider.SignIns 3 "The third sign-in was somebody else's"
                | Ok _ -> failtest "The approved request belongs to the first person")
        ]
