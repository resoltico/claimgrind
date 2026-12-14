/// A synthetic HTTPS identity provider and service on loopback. A published CLI process reaches it
/// through its real TLS, OIDC discovery, token and service transport, with a private trust root.
module internal ClaimGrind.TestSupport.SyntheticRemote

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Logging
open ClaimGrind.Wire

let identityHost = "identity.localhost"
let serviceHost = "service.localhost"
let clientId = "packaged-cli"
let accessToken = "synthetic-packaged-cli-access-token"
let private realm = "/realms/synthetic"

/// The service reply: an authenticated request reaches the host, which refuses dispatch.
let serviceFailure = HostFailureReason.RuntimeStopping

[<NoEquality; NoComparison>]
type Remote =
    {
        Issuer: Uri
        Service: Uri
        /// Private PEM file holding the server's public self-issued root.
        TrustRoot: string
        /// Private PEM file holding an unrelated root, for the untrusted-certificate control.
        UnrelatedRoot: string
        /// Private automation client secret.
        Secret: string
        TokenRequests: unit -> int
        ServiceAuthorizations: unit -> string list
    }

let private privateFile path (bytes: byte array) =
    use file =
        new FileStream(
            path,
            FileStreamOptions(
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            )
        )

    file.Write bytes
    path

let private publicRoot path (certificate: X509Certificate2) =
    privateFile path (Text.Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()))

let private base64Url (bytes: byte array) =
    Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

let private json (context: HttpContext) status (value: obj) =
    context.Response.StatusCode <- status
    context.Response.ContentType <- "application/json"
    context.Response.WriteAsync(JsonSerializer.Serialize value)

/// Run `work` against a fresh synthetic remote whose private files live in `directory`.
let run directory (work: Remote -> Task<unit>) =
    task {
        use certificate = ProbeHttpsFixture.certificateFor [ identityHost; serviceHost ]
        use unrelated = ProbeHttpsFixture.certificateFor [ identityHost; serviceHost ]
        use signing = RSA.Create 2048
        let keys = signing.ExportParameters false
        let secret = base64Url (RandomNumberGenerator.GetBytes 32)
        let mutable tokens = 0
        let authorizations = ConcurrentQueue<string>()
        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore

        builder.WebHost.ConfigureKestrel(fun options ->
            options.Listen(
                IPAddress.Loopback,
                0,
                fun listen -> listen.UseHttps(certificate) |> ignore
            ))
        |> ignore

        use application = builder.Build()
        let mutable issuer = Uri "https://identity.localhost/"

        application.Run(
            RequestDelegate(fun context ->
                let host = context.Request.Host.Host
                let path = context.Request.Path.Value |> Option.ofObj |> Option.defaultValue ""
                let under suffix = issuer.AbsoluteUri + suffix

                if host = identityHost then
                    match path with
                    | value when value = realm + "/.well-known/openid-configuration" ->
                        json
                            context
                            200
                            {|
                                issuer = issuer.AbsoluteUri
                                authorization_endpoint = under "/protocol/openid-connect/auth"
                                token_endpoint = under "/protocol/openid-connect/token"
                                jwks_uri = under "/protocol/openid-connect/certs"
                                response_types_supported = [| "code" |]
                                subject_types_supported = [| "public" |]
                                id_token_signing_alg_values_supported = [| "RS256" |]
                                code_challenge_methods_supported = [| "S256" |]
                            |}
                    | value when value = realm + "/protocol/openid-connect/certs" ->
                        json
                            context
                            200
                            {|
                                keys =
                                    [|
                                        {|
                                            kty = "RSA"
                                            ``use`` = "sig"
                                            alg = "RS256"
                                            kid = "synthetic"
                                            n = base64Url (nonNull keys.Modulus)
                                            e = base64Url (nonNull keys.Exponent)
                                        |}
                                    |]
                            |}
                    | value when
                        value = realm + "/protocol/openid-connect/token"
                        && context.Request.Method = "POST"
                        ->
                        task {
                            let! form = context.Request.ReadFormAsync()
                            Threading.Interlocked.Increment(&tokens) |> ignore

                            let presented (name: string) =
                                match form.TryGetValue name with
                                | true, values when values.Count = 1 -> string values[0]
                                | _ -> ""

                            // Duende sends client credentials in Basic authorization by default.
                            let basic =
                                match string context.Request.Headers.Authorization with
                                | value when value.StartsWith("Basic ", StringComparison.Ordinal) ->
                                    Text.Encoding.UTF8.GetString(
                                        Convert.FromBase64String(value.Substring 6)
                                    )
                                | _ -> ""

                            let credential =
                                basic =
                                    Uri.EscapeDataString clientId
                                    + ":"
                                    + Uri.EscapeDataString secret
                                || (presented "client_id" = clientId
                                    && presented "client_secret" = secret)

                            if presented "grant_type" = "client_credentials" && credential then
                                do!
                                    json
                                        context
                                        200
                                        {|
                                            access_token = accessToken
                                            token_type = "Bearer"
                                            expires_in = 300
                                        |}
                            else
                                do! json context 401 {| error = "invalid_client" |}
                        }
                        :> Task
                    | _ ->
                        context.Response.StatusCode <- 404
                        Task.CompletedTask
                elif host = serviceHost then
                    authorizations.Enqueue(string context.Request.Headers.Authorization)
                    let failure = HostFailureCodecs.ofReason serviceFailure

                    let body =
                        HostFailureCodecs.reply.Write failure |> ClaimGrind.Json.WireWriter.bytes

                    context.Response.StatusCode <- HostFailureReason.status serviceFailure
                    context.Response.ContentType <- "application/json"
                    context.Response.Body.WriteAsync(body, 0, body.Length)
                else
                    context.Response.StatusCode <- 421
                    Task.CompletedTask)
        )

        do! application.StartAsync()

        try
            let port = (application.Urls |> Seq.exactlyOne |> Uri).Port
            issuer <- Uri($"https://{identityHost}:{port}{realm}")

            do!
                work
                    {
                        Issuer = issuer
                        Service = Uri($"https://{serviceHost}:{port}/")
                        TrustRoot =
                            publicRoot (Path.Combine(directory, "trust-root.pem")) certificate
                        UnrelatedRoot =
                            publicRoot (Path.Combine(directory, "unrelated-root.pem")) unrelated
                        Secret =
                            privateFile
                                (Path.Combine(directory, "client-secret"))
                                (Text.Encoding.UTF8.GetBytes secret)
                        TokenRequests = fun () -> tokens
                        ServiceAuthorizations = fun () -> List.ofSeq authorizations
                    }
        finally
            application.StopAsync().GetAwaiter().GetResult()
    }
