module ClaimGrind.ServerTests.RequesterHttpTests

open System
open System.Net.Http
open System.Text
open System.Text.Json
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.TestServerFixture

let private claimsReachContext () =
    task {
        let! database = PostgresFixture.create ()

        use _owned =
            { new IDisposable with
                member _.Dispose() = database.Fixture.Dispose()
            }

        let installation = database.Fixture.InstallationId

        let observed = DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero)

        let storage =
            HandlerStub.ScriptedStore(observed, None, reads = database.Fixture.Store)

        let calendar = ClaimGrind.Application.Storage.BusinessCalendar.resolve "Etc/UTC"

        use host =
            new Host(
                true,
                installationId = installation,
                forActor = (Service.create ignore "synthetic" installation storage calendar)
            )

        let! login, _ =
            host.Send(
                HttpMethod.Post,
                "/__test/login?name=Signed%20hint&preferred_username=signed-user&email=hint%40example.invalid",
                None,
                []
            )

        Expect.equal
            login
            200
            "Synthetic cookie identity is authenticated through the production handler"

        let! token = host.Token()
        let! status, payload = host.Call("context", Encoding.UTF8.GetBytes "{}", token)

        if status <> 200 then
            failtestf
                "Expected authenticated context before registration, received HTTP %d. Synthetic host log follows.\n%s"
                status
                host.Log

        use doc = JsonDocument.Parse payload

        let requester =
            doc.RootElement.GetProperty("outcome").GetProperty("data").GetProperty("requester")

        Expect.equal
            (requester.GetProperty("kind").GetString())
            "NOT_REGISTERED"
            "Own context identifies the caller registration state"

        Expect.equal
            (requester.GetProperty("claims").GetProperty("name").GetString())
            "Signed hint"
            "Verified cookie hints cross the real ApiRoutes service binding"

        Expect.equal storage.ContextQueries.Length 1 "One status read reaches the store"

        let! status, refused =
            host.Call("people.requests", Encoding.UTF8.GetBytes "{\"limit\":50}", token)

        Expect.equal status 200 "Core refusal preserves the structured envelope"
        use failure = JsonDocument.Parse refused

        Expect.equal
            (failure.RootElement
                .GetProperty("outcome")
                .GetProperty("rejection")
                .GetProperty("code")
                .GetString())
            "REQUESTER_NOT_ACTIVE"
            "Own context hints do not grant request-directory access"

        Expect.equal
            (failure.RootElement
                .GetProperty("outcome")
                .GetProperty("rejection")
                .GetProperty("state")
                .GetString())
            "NOT_REGISTERED"
            "The refusal carries the same caller state as context"
    }

let private activeIssuer () =
    task {
        let installation = Guid.NewGuid()
        let observed = DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero)

        let principal =
            PrincipalKey.human oidc.Issuer.AbsoluteUri "synthetic-human"
            |> Result.defaultWith (string >> failtest)

        let actor =
            {
                Actor.ActorId = CaseFixtures.actorId (Guid.NewGuid())
                Principal = principal
                Enabled = true
                Profile = None
            }

        let disclosure = ResizeArray<DisclosureEvent>()

        let storage =
            HandlerStub.ScriptedStore(
                observed,
                Some actor,
                recordDisclosure =
                    (fun event ->
                        disclosure.Add event
                        System.Threading.Tasks.Task.FromResult(Ok()))
            )

        let calendar = ClaimGrind.Application.Storage.BusinessCalendar.resolve "Etc/UTC"

        let service principal =
            Service.create ignore "synthetic" installation storage calendar principal

        use host = new Host(true, installationId = installation, forActor = service)

        let! _, _ =
            host.Send(
                HttpMethod.Post,
                "/__test/login?issuer=https%3A%2F%2Fattacker.invalid%2F",
                None,
                []
            )

        let! token = host.Token()
        let! status, payload = host.Call("context", Encoding.UTF8.GetBytes "{}", token)
        Expect.equal status 200 "Authenticated ACTIVE context is available"

        Expect.equal
            (disclosure |> Seq.map (fun event -> event.ActorId, event.Kind) |> Seq.toList)
            [ actor.ActorId, DisclosureKind.RequesterContext ]
            "Active requester facts require a recorded disclosure"

        use doc = JsonDocument.Parse payload

        let requester =
            doc.RootElement.GetProperty("outcome").GetProperty("data").GetProperty("requester")

        Expect.equal
            (requester.GetProperty("kind").GetString())
            "ACTIVE"
            "Only the admitted own account gets ACTIVE fields"

        Expect.equal
            (requester.GetProperty("issuer").GetString())
            oidc.Issuer.AbsoluteUri
            "Issuer comes from configured authentication people, never request hints or guessed directory data"

        Expect.notEqual
            (requester.GetProperty("issuer").GetString())
            "https://attacker.invalid/"
            "Untrusted request input cannot select the authenticated issuer"
    }

[<Tests>]
let tests =
    testList
        "own requester authentication facts"
        [
            testCaseAsync
                "ACTIVE issuer is the configured authenticated people"
                (async { do! activeIssuer () |> Async.AwaitTask })
            testCaseAsync
                "authenticated requester hints flow through cookie gates into own context and the store boundary"
                (async { do! claimsReachContext () |> Async.AwaitTask })
        ]
