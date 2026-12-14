module ClaimGrind.ServerTests.SpaRouteTests

open System.Net.Http
open System.Text
open System.Text.Json
open Expecto
open ClaimGrind.TestSupport.TestServerFixture

let private page =
    "<!doctype html><title>Synthetic ClaimGrind</title><script src=\"/assets/test-handshake.js\"></script>"

let private deepLinks () =
    task {
        use host = new Host(true)

        for path in
            [
                "/work"
                "/work/queue"
                "/cases/CASE.001"
                "/cases/A%2FB"
                "/cases/~bmV3"
                "/cases/~Lg"
                "/cases/~Li4"
                "/cases/~fg"
                "/cases/~fmJtVjM"
                "/cases/CASE.001/acts/CLOSE"
                "/operations/10000000-0000-4000-8000-000000000001"
                "/people/10000000-0000-4000-8000-000000000001"
            ] do
            let! status, bytes = host.Send(HttpMethod.Get, path, None, [])
            Expect.equal status 200 $"Deep reload {path}"
            Expect.equal (Encoding.UTF8.GetString bytes) page $"SPA index {path}"

        Expect.isEmpty host.HandlerStub.Calls "Document navigation never dispatches core work"
    }
    |> _.GetAwaiter().GetResult()

let private missingAssets () =
    task {
        use host = new Host(true)

        for path in [ "/assets/missing.js"; "/missing.css"; "/unknown.html" ] do
            let! status, bytes = host.Send(HttpMethod.Get, path, None, [])
            Expect.equal status 404 $"Missing static file {path}"
            Expect.notEqual (Encoding.UTF8.GetString bytes) page "Never disguise assets as HTML"
    }
    |> _.GetAwaiter().GetResult()

let private apiFailures () =
    task {
        use host = new Host(true)

        for path, expected in
            [
                "/api/missing", 404
                "/api/missing.endpoint", 404
                "/api-unregistered", 404
                "/health/unknown", 404
                "/healthz", 404
                "/health.unknown", 404
                "/api/case.get", 405
            ] do
            use! response = host.SendResponse(HttpMethod.Get, path, None, [])
            let status = int response.StatusCode
            Expect.equal status expected $"Preserved host failure {path}"

            let mediaType =
                response.Content.Headers.ContentType
                |> Option.ofObj
                |> Option.bind (fun content -> Option.ofObj content.MediaType)

            Expect.equal mediaType (Some "application/json") $"JSON type {path}"
            let! bytes = response.Content.ReadAsByteArrayAsync()
            use payload = JsonDocument.Parse bytes

            let code =
                payload.RootElement.GetProperty("hostFailure").GetProperty("code").GetString()

            let expected =
                if status = 405 then
                    "METHOD_REJECTED"
                else
                    "ENDPOINT_MISSING"

            Expect.equal code expected $"Typed JSON host failure {path}"

        Expect.isEmpty host.HandlerStub.Calls "Rejected API paths never dispatch core work"
    }
    |> _.GetAwaiter().GetResult()

[<Tests>]
let tests =
    testList
        "SPA host routes"
        [
            testCase "dotted and escaped references reload through the production host" deepLinks
            testCase "missing static assets retain file-not-found responses" missingAssets
            testCase "unknown API and health prefixes return JSON failures" apiFailures
        ]
