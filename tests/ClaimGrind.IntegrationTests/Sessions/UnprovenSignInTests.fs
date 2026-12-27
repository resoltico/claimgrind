/// A sign-in that stated no accepted method gets one answer everywhere, whoever the person is, and
/// nothing about them is looked up to give it.
module ClaimGrind.IntegrationTests.UnprovenSignInTests

open System
open System.Collections.Concurrent
open System.Net.Http
open System.Security.Claims
open System.Text
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Authentication
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Server
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.Wire
open ClaimGrind.IntegrationTests.VerificationSupport
open ClaimGrind.IntegrationTests.VerificationScenarioInputs

let private human subject =
    PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri subject
    |> Result.defaultWith (string >> invalidOp)

/// Stands in for the validated access token of a person who gave a password alone. The bearer
/// value is the subject.
type private PasswordAloneBearer(options, logger, encoder) =
    inherit AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)

    override this.HandleAuthenticateAsync() =
        let subject = this.Request.Headers.Authorization.ToString().Replace("Bearer ", "")

        let claims =
            [
                Claim("sub", subject)
                Claim("azp", "cli")
                Claim("typ", "Bearer")
                Claim("claimgrind_principal", "human")
                Claim("iat", "1800000000", ClaimValueTypes.Integer64)
                Claim("auth_time", "1800000000", ClaimValueTypes.Integer64)
                Claim("amr", "pwd")
            ]

        AuthenticationTicket(
            ClaimsPrincipal(ClaimsIdentity(claims, "bearer")),
            AuthMiddleware.BearerScheme
        )
        |> AuthenticateResult.Success
        |> Task.FromResult

let private operation = "019aa6a0-0000-7000-8000-000000000001"
let private item = "10000000-0000-4000-8000-000000000001"

let private target =
    "\"target\":{\"kind\":\"REFERENCE\",\"caseReference\":\"SYNTHETIC\"}"

let private submission =
    $"""{{"operationId":"{operation}","task":"case.close","binding":{{"kind":"CASE",{target},"expectedRevision":1}},"inputs":{{"field:outcome":"OTHER"}}}}"""

let private body =
    function
    | "operation.preview"
    | "operation.execute" -> submission
    | "operation.get" -> $"{{\"operationId\":\"{operation}\"}}"
    | "case.get"
    | "case.timeline"
    | "case.attachments"
    | "case.payments" -> $"{{{target}}}"
    | "case.assignees"
    | "case.parties"
    | "case.notes" -> $"{{{target},\"limit\":1}}"
    | "case.list"
    | "case.summary"
    | "reminder.list"
    | "people.list"
    | "people.history"
    | "people.requests"
    | "disclosure.trail" -> "{\"limit\":1}"
    | "reminder.get" -> $"{{{target},\"reminderId\":\"{item}\"}}"
    | "people.grants" -> $"{{\"actorId\":\"{item}\",\"limit\":1}}"
    | "context"
    | "work.views"
    | "people.requests.submit" -> "{}"
    | "people.requests.dismiss" ->
        "{\"input:principal.kind\":\"HUMAN\",\"input:principal.issuer\":\"https://issuer.example.test/realm\",\"input:principal.subject\":\"somebody\"}"
    | "session.terminateOwn" -> $"{{\"input:operationId\":\"{operation}\"}}"
    | "people.terminateSessions" ->
        $"{{\"input:actorId\":\"{item}\",\"input:operationId\":\"{operation}\"}}"
    | "export" -> "{\"query\":\"case.list\",\"selection\":{}}"
    | "attachment.download"
    | "attachment.preview" -> $"{{{target},\"attachmentId\":\"{item}\"}}"
    | other -> failtestf "Give %s a body, so its answer to an unproven sign-in is checked" other

let private upload () =
    let boundary = "claimgrind-test-boundary"
    let digest = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"

    let manifest =
        $"""{{"operationId":"{operation}","task":"attachment.add","binding":{{"kind":"ATTACHMENT","target":{{"kind":"REFERENCE","caseReference":"CC-55KW-SSJ4-8HMS-G1BH-73"}}}},"inputs":{{"input:attachmentName":"Synthetic.jpg","input:attachmentLength":"3","input:attachmentDigest":"{digest}"}}}}"""

    let part name file media value =
        $"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"; filename=\"{file}\"\r\nContent-Type: {media}\r\n\r\n{value}\r\n"

    $"multipart/form-data; boundary={boundary}",
    part "manifest" "manifest.json" "application/json; charset=utf-8" manifest
    + part "file" "payload.bin" "application/octet-stream" "abc"
    + $"--{boundary}--\r\n"

/// Every route that acts for a signed-in requester. A route added later is included.
let private actorRoutes =
    [
        for path, _, route in ApiRouting.routes do
            match route with
            | ApiRouting.Endpoint endpoint ->
                match Api.identity endpoint with
                | EndpointId.Actor _ -> path
                | _ -> ()
            | ApiRouting.Export
            | ApiRouting.Attachment _ -> path
    ]

let private answers (host: TestServerFixture.Host) credential installation =
    task {
        let replies = ResizeArray<(string * Representation) * (int * string)>()

        for path in actorRoutes do
            for representation in [ Representation.Human; Representation.Data ] do
                let name = path.Substring "/api/".Length

                let transfer =
                    path = ExportTransport.path || (AttachmentTransport.tryPath path).IsSome

                let media, content =
                    if path = AttachmentTransport.uploadPath then
                        upload ()
                    else
                        "application/json", body name

                use request = new HttpRequestMessage(HttpMethod.Post, path)
                request.Headers.Host <- TestServerFixture.origin.Authority
                request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)
                request.Headers.Add("ClaimGrind-Installation", (installation: Guid).ToString "D")

                if not transfer || path = AttachmentTransport.uploadPath then
                    request.Headers.Add(
                        Representation.HeaderName,
                        Representation.token representation
                    )

                for header: string, value: string in credential do
                    request.Headers.TryAddWithoutValidation(header, value) |> ignore

                let payload = new ByteArrayContent(Encoding.UTF8.GetBytes content)
                payload.Headers.TryAddWithoutValidation("Content-Type", media) |> ignore
                request.Content <- payload
                use! response = host.Client.SendAsync request
                let! reply = response.Content.ReadAsStringAsync()
                replies.Add(((name, representation), (int response.StatusCode, reply)))

        return List.ofSeq replies
    }

/// Five kinds of person, prepared through the product's own commands.
let private people (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = bootstrap fixture

        let submit number principal taskName values =
            task {
                let! submission =
                    personSubmission
                        fixture.Store
                        (id fixture number)
                        principal
                        None
                        taskName
                        values

                let! reply = ApprovedService.executeSubmission owner submission token
                acceptedPeople reply
            }

        let registered = human "kind-registered"
        let disabled = human "kind-disabled"
        let former = human "kind-former"
        let pending = human "kind-pending"
        let! _ = register fixture owner 100 registered
        let! _ = register fixture owner 101 disabled
        let! _ = register fixture owner 102 former
        do! submit 110 disabled "people.disable" Map.empty

        do!
            submit
                111
                former
                "people.changeSignInIdentity"
                (Submissions.principal (human "kind-successor")
                 |> Map.remove (Submissions.input InputTarget.PrincipalKind))

        let! asked = Service.requestAccess (core fixture pending) () token
        Expect.equal asked (Outcome.Succeeded()) "The request is pending"

        return
            [ registered; disabled; former; pending; human "kind-unknown" ]
            |> List.map (fun principal ->
                let _, _, subject = PrincipalKey.parts principal
                subject)
    }

let private statements (observer: Npgsql.NpgsqlConnection) =
    task {
        let! rows =
            DatabaseSession.rows
                observer
                "SELECT query FROM public.pg_stat_statements WHERE userid=(SELECT oid FROM pg_roles WHERE rolname='claimgrind_runtime') ORDER BY query"
                [||]
                token

        let! _ =
            DatabaseSession.rows
                observer
                "SELECT public.pg_stat_statements_reset() IS NULL"
                [||]
                token

        return rows |> List.map (DatabaseSession.value<string> 0)
    }

/// The check of a stored session. It reads a person only for a session that names one, and the test
/// shows that an unproven session names nobody.
let private sessionCheck (query: string) =
    query.Contains(
        "$2::uuid IS NULL OR EXISTS(SELECT FROM claimgrind.actors",
        StringComparison.Ordinal
    )

let private aboutPeople (query: string) =
    [ "actors"; "grants"; "access_request"; "credential_publications" ]
    |> List.exists (fun table -> query.Contains(table, StringComparison.Ordinal))
    && not (sessionCheck query)

let private sameAnswer () =
    task {
        let! database = PostgresFixture.createWithStatementCounts ()

        try
            let! subjects = people database
            let installation = database.Fixture.InstallationId
            let resolved = ConcurrentQueue<PrincipalKey>()

            let host () =
                new TestServerFixture.Host(
                    true,
                    forActor =
                        (fun principal ->
                            resolved.Enqueue principal
                            core database.Fixture principal),
                    installationId = installation,
                    sessions = TestServerFixture.sessionStore database,
                    serviceSetup =
                        fun services ->
                            services
                                .AddAuthentication()
                                .AddScheme<AuthenticationSchemeOptions, PasswordAloneBearer>(
                                    AuthMiddleware.BearerScheme,
                                    ignore
                                )
                            |> ignore
                )

            use! observer = database.SuperuserSource.OpenConnectionAsync(token)

            let! _ =
                DatabaseSession.execute observer "CREATE EXTENSION pg_stat_statements" [||] token

            let browser query subject =
                task {
                    use host = host ()
                    let! _ = statements observer

                    let! status, _ =
                        host.Send(
                            HttpMethod.Post,
                            $"/__test/login?subject={subject}&{query}",
                            None,
                            []
                        )

                    Expect.equal status 200 "The session opens"
                    let! antiforgery = host.Token()

                    let! replies =
                        answers
                            host
                            [
                                "Cookie", host.Cookies
                                "Origin", TestServerFixture.origin.GetLeftPart UriPartial.Authority
                                "X-ClaimGrind-Antiforgery", antiforgery
                            ]
                            installation

                    let! used = statements observer
                    return replies, used
                }

            let bearer subject =
                task {
                    use host = host ()
                    let! _ = statements observer

                    let! replies =
                        answers host [ "Authorization", "Bearer " + subject ] installation

                    let! used = statements observer
                    return replies, used
                }

            for kind, ask in [ "browser", browser "unproven=true"; "command line", bearer ] do
                let! first, _ = ask subjects.Head

                for (name, representation), (_, reply) in first do
                    Expect.stringContains
                        reply
                        "SECOND_FACTOR_REQUIRED"
                        $"{name} as {representation} asks a {kind} sign-in for a second factor"

                for subject in subjects do
                    let! replies, used = ask subject

                    for (route, expected), (_, actual) in List.zip first replies do
                        Expect.equal
                            actual
                            expected
                            $"{subject} gets the same answer to {route} from the {kind}"

                    Expect.isEmpty
                        (List.filter aboutPeople used)
                        $"Nothing about {subject} is read for the {kind}"

            let! named =
                DatabaseSession.rows
                    observer
                    "SELECT count(*), count(credential_actor) FROM claimgrind.sessions"
                    [||]
                    token

            let named = List.exactlyOne named

            Expect.equal
                (DatabaseSession.value<int64> 0 named, DatabaseSession.value<int64> 1 named)
                (6L, 0L)
                "The six unproven sessions name nobody"

            Expect.isEmpty resolved "No application service is made for an unproven sign-in"

            // The same person with a proven sign-in is looked up, so the checks above can fail.
            let! replies, used = browser "protected=true" subjects.Head
            Expect.isNonEmpty (List.filter aboutPeople used) "A proven sign-in is looked up"
            Expect.isNonEmpty resolved "A proven sign-in gets a service"

            Expect.isFalse
                (replies
                 |> List.exists (fun (_, (_, reply)) -> reply.Contains "SECOND_FACTOR_REQUIRED"))
                "A proven sign-in is not asked for a second factor"

            let! requests =
                DatabaseSession.rows
                    observer
                    "SELECT count(*) FROM claimgrind.access_request"
                    [||]
                    token

            Expect.equal
                (DatabaseSession.value<int64> 0 (List.exactlyOne requests))
                1L
                "Only the request made before is kept; an unproven sign-in leaves none"
        finally
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testCaseTask
        "a sign-in without a second factor gets one answer for every kind of person, without a lookup"
        sameAnswer
