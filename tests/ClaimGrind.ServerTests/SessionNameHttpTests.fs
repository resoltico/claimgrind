module ClaimGrind.ServerTests.SessionNameHttpTests

open System
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Expecto
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.TestServerFixture

[<Tests>]
let tests =
    testCaseAsync
        "a session keeps its name, another one in the same browser has its own"
        (async {
            use! fixture =
                OidcCoreFixture.createFor oidc.Issuer.AbsoluteUri "synthetic-human"
                |> Async.AwaitTask

            use host =
                new Host(
                    true,
                    forActor = fixture.Actor,
                    installationId = fixture.InstallationId,
                    sessions = fixture.Sessions
                )

            let field (name: string) (body: byte array) =
                use json = JsonDocument.Parse body

                json.RootElement
                    .GetProperty("outcome")
                    .GetProperty("data")
                    .GetProperty(name)
                    .GetString()
                |> Option.ofObj

            let read () =
                async {
                    let! _, body = host.Bootstrap() |> Async.AwaitTask
                    return field "sessionName" body, field "antiforgeryToken" body
                }

            let login () =
                host.Send(HttpMethod.Post, "/__test/login?subject=unbound", None, [])
                |> Async.AwaitTask
                |> Async.Ignore

            let status token =
                async {
                    let! status, body =
                        host.Call("context", Encoding.UTF8.GetBytes "{}", Option.get token)
                        |> Async.AwaitTask

                    return status, Encoding.UTF8.GetString body
                }

            let! anonymous, _ = read ()
            Expect.isNone anonymous "A visitor without a session has no name"

            do! login ()
            let! first, token = read ()
            let! again, later = read ()
            Expect.isSome first "A session has a name"
            Expect.equal again first "The name stays"
            Expect.notEqual later token "The credentials differ on each answer"

            for text in host.Cookies.Split([| ';'; '='; ' ' |]) do
                let digest = text |> Encoding.UTF8.GetBytes |> SHA256.HashData

                Expect.notEqual
                    first
                    (Some(Convert.ToHexStringLower digest))
                    "The name does not follow from the cookie alone"

            let! signedOut, _ =
                host.Call("session.logout", Encoding.UTF8.GetBytes "{}", Option.get token)
                |> Async.AwaitTask

            Expect.equal signedOut 200 "Signed out"
            do! login ()
            let! second, _ = read ()
            Expect.isSome second "The newer session has a name"
            Expect.notEqual second first "Another session has another name"

            let! refused, body = status token
            Expect.equal refused 403 "The earlier credential does not open the newer session"
            Expect.stringContains body "ANTIFORGERY_REJECTED" "The page learns no more than that"
        })
