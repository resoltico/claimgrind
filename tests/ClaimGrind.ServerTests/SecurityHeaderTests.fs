module ClaimGrind.ServerTests.SecurityHeaderTests

open System
open System.Net
open System.Net.Http
open System.Text
open ClaimGrind.Server
open ClaimGrind.TestSupport.TestServerFixture
open ClaimGrind.Wire
open Expecto

let private permissions =
    "accelerometer=(), autoplay=(), bluetooth=(), browsing-topics=(), camera=(), "
    + "clipboard-read=(), display-capture=(), encrypted-media=(), geolocation=(), gyroscope=(), hid=(), "
    + "idle-detection=(), local-fonts=(), magnetometer=(), microphone=(), midi=(), payment=(), "
    + "publickey-credentials-create=(), publickey-credentials-get=(), screen-wake-lock=(), serial=(), usb=(), xr-spatial-tracking=()"

let assertPolicies label (response: HttpResponseMessage) =
    let header name =
        match response.Headers.TryGetValues name with
        | true, values -> values |> nonNull |> Seq.toList
        | false, _ -> []

    // The fixture's origin is local, which must not pin HSTS on every other localhost service.
    Expect.equal (header "Strict-Transport-Security") [] ($"No HSTS for a local origin on {label}")

    Expect.equal
        (header "Cross-Origin-Embedder-Policy")
        [ "require-corp" ]
        ($"Cross-origin embedding on {label}")

    Expect.equal (header "Permissions-Policy") [ permissions ] ($"Permissions Policy on {label}")

[<Tests>]
let strictTransport =
    testCase "HSTS covers a public origin's subdomains for two years and no local origin"
    <| fun () ->
        for origin, expected in
            [
                "https://claims.example.com", Some "max-age=63072000; includeSubDomains"
                "https://claims.example.com:8443/", Some "max-age=63072000; includeSubDomains"
                "https://localhost:7443", None
                "https://LOCALHOST", None
                "https://claims.localhost:7443", None
                "https://127.0.0.1:7443", None
                "https://[::1]:7443", None
                "https://localhost.example.com", Some "max-age=63072000; includeSubDomains"
            ] do
            Expect.equal (HttpHeaders.strictTransport (Uri origin)) expected origin

[<Tests>]
let frontProtocols =
    testCase "the front accepts TLS 1.2 and 1.3 with only forward-secret AEAD suites on Linux"
    <| fun () ->
        Expect.equal
            FrontProtocols.tls
            (Security.Authentication.SslProtocols.Tls12
             ||| Security.Authentication.SslProtocols.Tls13)
            "TLS 1.2 and 1.3 only"

        for suite in FrontProtocols.suites do
            let name = string suite

            Expect.isTrue
                ((name.StartsWith("TLS_AES_", StringComparison.Ordinal)
                  || name.StartsWith("TLS_CHACHA20_", StringComparison.Ordinal)
                  || name.StartsWith("TLS_ECDHE_", StringComparison.Ordinal))
                 && (name.Contains("_GCM_", StringComparison.Ordinal)
                     || name.Contains("CHACHA20_POLY1305", StringComparison.Ordinal)))
                $"{name} is forward secret and authenticated"

        Expect.isSome (FrontProtocols.policy true) "Linux restricts the suites"
        Expect.isNone (FrontProtocols.policy false) "Other systems cannot"

        Expect.equal
            FrontProtocols.http
            Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2
            "HTTP/3 stays off"

[<Tests>]
let tests =
    testCaseAsync
        "security headers cover public, private, viewer and failure responses"
        (async {
            let asset = "assets/public-12345678.js"
            let bytes = Encoding.UTF8.GetBytes "export const synthetic = true;"
            use host = new Host(true, buildAssets = [ asset, bytes ])

            for path, expected in
                [
                    "/api/session", HttpStatusCode.OK
                    "/api/missing", HttpStatusCode.NotFound
                    "/" + asset, HttpStatusCode.OK
                    "/attachment-preview/viewer", HttpStatusCode.OK
                ] do
                use! response =
                    host.SendResponse(
                        HttpMethod.Get,
                        path,
                        None,
                        [ "ClaimGrind-Contract", ContractIdentity.value ]
                    )
                    |> Async.AwaitTask

                Expect.equal response.StatusCode expected path
                assertPolicies path response
        })
