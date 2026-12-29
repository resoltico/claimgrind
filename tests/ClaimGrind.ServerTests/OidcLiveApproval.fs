/// An approval from a real provider, and every token that could be mistaken for one.
module internal ClaimGrind.ServerTests.OidcLiveApproval

open System.Net.Http
open System.Text.Json
open System.Threading
open Expecto
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Json
open ClaimGrind.ServerTests.OidcLiveApi
open ClaimGrind.ServerTests.OidcLiveBrowser
open ClaimGrind.ServerTests.OidcLiveTokens
open ClaimGrind.TestSupport
open ClaimGrind.Wire

let private registration issuer operation subject name =
    let newcomer =
        PrincipalKey.human issuer subject |> Result.defaultWith (string >> invalidOp)

    Submissions.create
        "people.register"
        operation
        (Binding.PeopleNew Revision.zero)
        (Submissions.principal newcomer
         |> Map.fold
             (fun values key value -> Map.add key value values)
             (Submissions.profile
                 { DomainInputs.actorProfile with
                     DisplayName = name
                 }))

let private execute
    (local: HttpClient)
    (installation: System.Guid)
    (bearer: string)
    (approvals: string list)
    submission
    =
    task {
        use request = new HttpRequestMessage(HttpMethod.Post, "/api/operation.execute")

        let content =
            new ByteArrayContent(Codec.encode Api.operationExecute.Input submission)

        content.Headers.ContentType <- Headers.MediaTypeHeaderValue "application/json"
        request.Content <- content

        for name, value in
            [
                "Authorization", "Bearer " + bearer
                "ClaimGrind-Contract", ContractIdentity.value
                "ClaimGrind-Installation", installation.ToString "D"
            ]
            @ (approvals |> List.map (fun approval -> Approval.HeaderName, approval)) do
            request.Headers.TryAddWithoutValidation(name, value) |> ignore

        use! response = local.SendAsync request
        let! bytes = response.Content.ReadAsByteArrayAsync()
        requireStatus 200 response

        match Codec.decode 1_000_000 Api.operationExecute.Output bytes with
        | Ok(RepresentationReply.Data reply) -> return reply.Outcome
        | _ -> return failtest "The writer answers an execution with DATA."
    }

let private filters: DisclosureTrailRequest =
    {
        ActorId = None
        CaseId = None
        CaseReference = None
        Kind = None
        From = None
        Until = None
        FromDate = None
        ThroughDate = None
        AfterCursor = None
        Limit = 1
    }

/// What the reply shows: whether the page came, and the proof in its header.
let private trailReply (response: HttpResponseMessage) =
    task {
        requireStatus 200 response
        let! bytes = response.Content.ReadAsByteArrayAsync()

        let proof =
            match response.Headers.TryGetValues Approval.ProofHeaderName with
            | true, values -> values |> nonNull |> Seq.exactlyOne |> Some
            | _ -> None

        match Codec.decode 1_000_000 Api.disclosureTrail.Output bytes with
        | Ok(RepresentationReply.Data(Outcome.Succeeded(page: DisclosureTrailPage))) ->
            return Ok page.NextCursor, proof
        | Ok(RepresentationReply.Data(Outcome.Rejected refusal)) -> return Error refusal, proof
        | other -> return failtestf "The trail answers with DATA: %A" other
    }

let private trailContent (request: DisclosureTrailRequest) =
    let content = new ByteArrayContent(Codec.encode Api.disclosureTrail.Input request)
    content.Headers.ContentType <- Headers.MediaTypeHeaderValue "application/json"
    content

let private notApproved = Error Refusal.ApprovalRequired, None

/// The trail read by another client: an approval from the real provider, then the proof alone.
let qualifyTrail
    issuer
    (browser: HttpClient)
    (local: HttpClient)
    (credentials: JsonElement)
    (core: OidcCoreFixture.Fixture)
    person
    =
    task {
        let user = credentials.GetProperty("users")[0]
        let id = System.Guid.NewGuid()

        let fingerprint =
            ApprovalFingerprint.ofTrail core.InstallationId person id filters
            |> ApprovalFingerprint.text

        let! ordinary = publicSignIn browser issuer "cli" "ordinary" user
        let! approval = publicSignIn browser issuer "cli-approval" fingerprint user

        let read request headers =
            task {
                use message = new HttpRequestMessage(HttpMethod.Post, "/api/disclosure.trail")
                message.Content <- trailContent request

                for name, value in
                    [
                        "Authorization", "Bearer " + ordinary.Access
                        "ClaimGrind-Contract", ContractIdentity.value
                    ]
                    @ headers do
                    message.Headers.TryAddWithoutValidation(name, (value: string)) |> ignore

                use! response = local.SendAsync message
                return! trailReply response
            }

        let given = Approval.HeaderName, approval.Id
        let under (id: string) = Approval.IdHeaderName, id
        let own = id.ToString "D"

        for name, headers in
            [
                "nothing", []
                "an approval without its ID", [ given ]
                "an ID without its approval", [ under own ]
                "another ID", [ given; under (string (System.Guid.NewGuid())) ]
                "a malformed ID", [ given; under "malformed" ]
                "two IDs", [ given; under own; under own ]
                "an ordinary ID token", [ Approval.HeaderName, ordinary.Id; under own ]
                "a made-up proof", [ Approval.ProofHeaderName, "1900000000.AAAA" ]
                "no proof at all", [ Approval.ProofHeaderName, "" ]
            ] do
            let! reply = read filters headers
            Expect.equal reply notApproved $"The trail stays closed: {name}"

        let! narrowed =
            read
                { filters with
                    Kind = Some DisclosureKind.Export
                }
                [ given; under own ]

        Expect.equal narrowed notApproved "Other filters than those approved"

        match! read filters [ given; under own ] with
        | Ok(Some cursor), Some proof ->
            let next =
                { filters with
                    AfterCursor = Some cursor
                }

            let! page, again = read next [ Approval.ProofHeaderName, proof ]
            Expect.isOk page "The proof alone opens the next page"
            Expect.equal again (Some proof) "And does not grow"

            let! repeated, same = read filters [ given; under own ]
            Expect.isOk repeated "Within its five minutes the approval counts again"
            Expect.equal same (Some proof) "Both proofs end at the same moment"

            let! altered = read filters [ Approval.ProofHeaderName, proof + "A" ]
            Expect.equal altered notApproved "An altered proof"
        | other -> failtestf "The approved read shows a first page and gives a proof: %A" other
    }

let qualify
    issuer
    (browser: HttpClient)
    (local: HttpClient)
    (credentials: JsonElement)
    (core: OidcCoreFixture.Fixture)
    person
    =
    task {
        let user = credentials.GetProperty("users")[0]
        let operation = OperationIds.fresh ()

        let submission = registration issuer operation "approved-newcomer"
        let reviewed = submission "Synthetic newcomer"

        let fingerprint =
            ApprovalFingerprint.ofSubmission core.InstallationId person reviewed
            |> Option.map ApprovalFingerprint.text
            |> Option.get

        // The ordinary sign-in carries the same nonce, so only its client tells it from an approval.
        let! ordinary = publicSignIn browser issuer "cli" fingerprint user
        let! approval = publicSignIn browser issuer "cli-approval" fingerprint user

        for name, token in [ "ID", approval.Id; "access", approval.Access ] do
            let! status = bearerRequest local token
            Expect.equal status 401 $"An approval's {name} token opens nothing"

        let send = execute local core.InstallationId ordinary.Access
        let before = core.EntryCount

        for name, approvals in
            [
                "none", []
                "the ID token of an ordinary sign-in", [ ordinary.Id ]
                "an ordinary access token", [ ordinary.Access ]
                "the approval's access token", [ approval.Access ]
                "a changed signature", [ approval.Id + "x" ]
                "no signature", [ alterHeader "none" "JWT" approval.Id ]
                "no token at all", [ "malformed" ]
                "two at once", [ approval.Id; approval.Id ]
            ] do
            let! outcome = send approvals reviewed

            Expect.equal
                outcome
                (ExecuteResult.Rejected Refusal.ApprovalRequired)
                $"Presented as an approval: {name}"

        let! altered = send [ approval.Id ] (submission "Altered after the approval")

        Expect.equal
            altered
            (ExecuteResult.Rejected Refusal.ApprovalRequired)
            "A request altered after its approval"

        Expect.equal core.EntryCount before "Nothing was recorded"
        let! accepted = send [ approval.Id ] reviewed

        match accepted with
        | ExecuteResult.Accepted _ -> ()
        | other -> failtestf "The approved request is recorded: %A" other

        let! repeated = send [] reviewed

        match repeated with
        | ExecuteResult.AlreadyAccepted _ -> ()
        | other -> failtestf "Its receipt needs no approval: %A" other
    }

/// The same in a browser: started in one browser, approved at the provider and returned only there.
let qualifyBrowser
    issuer
    (identity: HttpClient)
    (local: HttpClient)
    (credentials: JsonElement)
    (session: string list)
    (core: OidcCoreFixture.Fixture)
    =
    task {
        let user = credentials.GetProperty("users")[0]

        let named (prefix: string) =
            List.filter (fun (cookie: string) -> cookie.StartsWith prefix)

        let send path (cookies: string list) headers (content: HttpContent | null) =
            let request =
                new HttpRequestMessage(
                    (if isNull content then HttpMethod.Get else HttpMethod.Post),
                    (path: string)
                )

            request.Content <- content

            for name, value in ("Cookie", String.concat "; " cookies) :: headers do
                request.Headers.TryAddWithoutValidation(name, (value: string)) |> ignore

            local.SendAsync request

        let contract = "ClaimGrind-Contract", ContractIdentity.value
        use! opened = send "/api/session" session [ contract ] null
        requireStatus 200 opened
        let! state = opened.Content.ReadAsByteArrayAsync()

        let token =
            match Codec.decode 1_000_000 Api.session.Output state with
            | Ok(Outcome.Succeeded reply) -> reply.Data.AntiforgeryToken |> Option.get
            | _ -> failtest "The browser is signed in."

        let browser = session @ cookies opened

        let origin =
            "Origin", (nonNull local.BaseAddress).GetLeftPart System.UriPartial.Authority

        let antiforgery = "X-ClaimGrind-Antiforgery", token

        let post path cookies headers bytes =
            let content = new ByteArrayContent(bytes)
            content.Headers.ContentType <- Headers.MediaTypeHeaderValue "application/json"
            send path cookies (contract :: origin :: headers) content

        let startRequest headers request =
            post
                "/api/approval.start"
                browser
                headers
                (Codec.encode
                    Api.startApproval.Input
                    {
                        ApprovalStart.Request = request
                        ApprovalStart.Language = Some "lv"
                    })

        let start headers submission =
            startRequest headers (ApprovalRequest.Change submission)

        let execute approvals submission =
            task {
                use! response =
                    post
                        "/api/operation.execute"
                        (browser @ approvals)
                        [ antiforgery; "ClaimGrind-Installation", core.InstallationId.ToString "D" ]
                        (Codec.encode Api.operationExecute.Input submission)

                requireStatus 200 response
                let! bytes = response.Content.ReadAsByteArrayAsync()

                match Codec.decode 1_000_000 Api.operationExecute.Output bytes with
                | Ok(RepresentationReply.Data reply) -> return reply.Outcome
                | _ -> return failtest "The writer answers an execution with DATA."
            }

        let startedRequest request headers =
            task {
                use! response = startRequest headers request
                requireStatus 200 response
                let! bytes = response.Content.ReadAsByteArrayAsync()

                match Codec.decode 1_000_000 Api.startApproval.Output bytes with
                | Ok(Outcome.Succeeded reply) ->
                    let secret = cookies response |> named "__Host-ClaimGrindApprovalStart."
                    Expect.hasLength secret 1 "The browser that starts keeps a secret"
                    return System.Uri reply.Data.Location, secret
                | _ -> return failtest "An approval starts."
            }

        let started submission =
            startedRequest (ApprovalRequest.Change submission) [ antiforgery ]

        let returned path cookies (fields: _ list) =
            task {
                use content = new FormUrlEncodedContent(fields)
                use! response = send path cookies [] content

                let set =
                    match response.Headers.TryGetValues "Set-Cookie" with
                    | true, values -> List.ofSeq (nonNull values)
                    | _ -> []

                let location = response.Headers.Location |> Option.ofObj |> Option.map string
                return int response.StatusCode, location, set
            }

        let operation = OperationIds.fresh ()
        let submission = registration issuer operation "browser-newcomer"
        let reviewed = submission "Synthetic newcomer"
        let required = ExecuteResult.Rejected Refusal.ApprovalRequired
        let before = core.EntryCount

        use! withoutToken = start [] reviewed
        Expect.equal (int withoutToken.StatusCode) 403 "A start needs the page's own token"

        use! needless =
            start
                [ antiforgery ]
                (Submissions.create
                    "note.add"
                    (OperationIds.fresh ())
                    (Binding.NoteNew(CaseSelector.Id core.CaseId))
                    (Map.ofList
                        [ Submissions.text (Submissions.input InputTarget.NoteText) "Synthetic" ]))

        Expect.equal (int needless.StatusCode) 400 "Only a change that needs an approval starts one"

        let! address, secret = started reviewed

        for expected in [ "client_id=web-approval"; "prompt=login"; "max_age=0"; "ui_locales=lv" ] do
            Expect.stringContains address.Query expected "The provider is asked for a new sign-in"

        let! unapproved = execute [] reviewed
        Expect.equal unapproved required "The session alone records nothing"

        let! callback, fields = signInAt identity address user

        Expect.equal
            callback.AbsolutePath
            "/signin-approval"
            "An approval has a callback of its own"

        let ended = Some("/approval-ended.html#" + (reviewed.OperationId.ToString "D"))

        let approvalsIn = named "__Host-ClaimGrindApproval."
        let sessionsIn = named "__Host-ClaimGrindSession"

        let! status, location, set = returned callback.AbsolutePath [] fields
        Expect.equal (status, location) (302, ended) "The other browser's window ends as well"
        Expect.isEmpty (approvalsIn set) "A browser that did not start the approval gets none"

        let! status, _, set = returned "/signin-oidc" (session @ secret) fields
        Expect.equal status 401 "An approval signs nobody in"
        Expect.isEmpty (sessionsIn set) "No session comes from an approval"

        let! status, location, set = returned callback.AbsolutePath secret fields
        Expect.equal (status, location) (302, ended) "The window ends on our own page"
        Expect.isEmpty (sessionsIn set) "The session is neither replaced nor extended"

        let approval =
            match approvalsIn set with
            | [ cookie ] ->
                for attribute in
                    [ "secure"; "httponly"; "samesite=strict"; "max-age=300"; "path=/" ] do
                    Expect.stringContains (cookie.ToLowerInvariant()) attribute "Cookie protection"

                cookie.Split(';')[0]
            | other -> failtestf "One approval returns: %d" other.Length

        let! altered = execute [ approval ] (submission "Altered after the approval")
        Expect.equal altered required "A request altered after its approval"

        let other = registration issuer (OperationIds.fresh ()) "browser-newcomer" "Another"

        let renamed =
            approval.Replace(
                reviewed.OperationId.ToString "D",
                other.OperationId.ToString "D",
                System.StringComparison.Ordinal
            )

        let! moved = execute [ renamed ] other
        Expect.equal moved required "An approval moved to another operation"

        let! forged = execute [ approval + "x" ] reviewed
        Expect.equal forged required "A changed seal"
        Expect.equal core.EntryCount before "Nothing was recorded"

        // The provider signs what the address asks for, so an address altered on its way approves
        // something else.
        let! address, secret = started other

        let tampered =
            System.Text.RegularExpressions.Regex.Replace(
                address.Query,
                "nonce=[^&]+",
                "nonce=other"
            )

        let! callback, fields =
            signInAt identity (System.UriBuilder(address, Query = tampered).Uri) user

        let! _, _, set = returned callback.AbsolutePath secret fields
        Expect.isEmpty (approvalsIn set) "A token for another fingerprint is no approval"

        match! execute [ approval ] reviewed with
        | ExecuteResult.Accepted _ -> ()
        | other -> failtestf "The approved request is recorded: %A" other

        match! execute [] reviewed with
        | ExecuteResult.AlreadyAccepted _ -> ()
        | other -> failtestf "Its receipt needs no approval: %A" other

        // A read is approved in the same way, under an ID that the page draws.
        let id = System.Guid.NewGuid()

        let! address, secret =
            startedRequest (ApprovalRequest.DisclosureTrail(id, filters)) [ antiforgery ]

        let! callback, fields = signInAt identity address user
        let! _, location, set = returned callback.AbsolutePath secret fields
        Expect.equal location (Some("/approval-ended.html#" + id.ToString "D")) "Names the read"

        let read headers cookies =
            task {
                use! response =
                    post
                        "/api/disclosure.trail"
                        (browser @ cookies)
                        (antiforgery :: headers)
                        (Codec.encode Api.disclosureTrail.Input filters)

                return! trailReply response
            }

        let given = approvalsIn set |> List.map (fun cookie -> cookie.Split(';')[0])
        let named = [ Approval.IdHeaderName, id.ToString "D" ]
        let! closed = read named []
        Expect.equal closed notApproved "The session alone reads nothing"

        match! read named given with
        | Ok _, Some proof ->
            let! again, _ = read [ Approval.ProofHeaderName, proof ] []
            Expect.isOk again "The proof alone renews the page"
        | other -> failtestf "The approved read shows a page: %A" other
    }
