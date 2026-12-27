module ClaimGrind.Tests.RepresentationIngressTests

open System
open System.IO
open System.Net
open System.Security.Claims
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Primitives
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Server
open ClaimGrind.TestSupport

[<Tests>]
let tests =
    testCaseAsync
        "actor ingress refuses invalid negotiation before dispatching an otherwise valid mutation"
        (async {
            let directory = PrivateTestPaths.newPrivateDirectory "claimgrind-representation-"

            try
                let origin = Uri "https://localhost:5443"

                let configuration =
                    {
                        WriterConfiguration.KeyRingDirectory = DirectoryInfo directory
                        Binding = WebBindings.create origin "127.0.0.1" origin.Port
                        ConnectionString = "Host=localhost;Database=synthetic;Username=synthetic"
                        WitnessConnectionString = "synthetic-not-opened"
                        AuditorConnectionString = "synthetic-not-opened"
                        AuditAuthorityInterval = TimeSpan.FromMinutes 5.
                        AuditFullInterval = TimeSpan.FromHours 24.
                        MetricsHost = None
                        Socket = "/nonexistent/claimgrind-writer.sock"
                        HealthSocket = "/nonexistent/claimgrind-health.sock"
                        Peer = { User = 1u; Group = 1u }
                        SessionIdle = TimeSpan.FromMinutes 10.
                        SessionAbsolute = TimeSpan.FromHours 1.
                        RequestGate =
                            {
                                CorePermitLimit = 1
                                CoreQueueLimit = 0
                                LoginPermitLimit = 1
                            }
                        Digest = None
                        Oidc =
                            Some
                                {
                                    Issuer = Uri "https://issuer.example/"
                                    TrustRoot = None
                                    ClientId = "web"
                                    ClientSecret = "synthetic"
                                    ApiAudience = "api"
                                    CliClientId = "cli"
                                    CliApprovalClientId = "cli-approval"
                                    WebApprovalClientId = "web-approval"
                                    WebApprovalClientSecret = "synthetic"
                                    AcceptedMethods =
                                        ClaimGrind.TestSupport.SyntheticMethod.accepted
                                    ServiceClientIds = Set.singleton "synthetic-service"
                                }
                    }

                let principal =
                    ClaimsPrincipal(
                        ClaimsIdentity(
                            [
                                Claim("azp", "synthetic-service")
                                Claim("sub", "synthetic")
                                Claim("typ", "Bearer")
                                Claim("claimgrind_principal", "service")
                                Claim("iat", "1800000000", ClaimValueTypes.Integer64)
                            ],
                            "synthetic"
                        )
                    )

                let authentication =
                    { new IAuthenticationService with
                        member _.AuthenticateAsync(_, _) =
                            Task.FromResult(
                                AuthenticateResult.Success(
                                    AuthenticationTicket(principal, "synthetic")
                                )
                            )

                        member _.ChallengeAsync(_, _, _) = Task.CompletedTask
                        member _.ForbidAsync(_, _, _) = Task.CompletedTask
                        member _.SignInAsync(_, _, _, _) = Task.CompletedTask
                        member _.SignOutAsync(_, _, _) = Task.CompletedTask
                    }

                let antiforgery =
                    { new IAntiforgery with
                        member _.GetAndStoreTokens _ =
                            invalidOp "Bearer authentication does not use antiforgery"

                        member _.GetTokens _ =
                            invalidOp "Bearer authentication does not use antiforgery"

                        member _.IsRequestValidAsync _ = Task.FromResult true
                        member _.ValidateRequestAsync _ = Task.CompletedTask
                        member _.SetCookieTokenAndHeader _ = ()
                    }

                let dependencies = ServiceCollection()
                dependencies.AddSingleton<IAuthenticationService>(authentication) |> ignore
                dependencies.AddSingleton<IAntiforgery>(antiforgery) |> ignore

                dependencies.AddSingleton<AuthenticationAdmission>(fun _ ->
                    new AuthenticationAdmission(System.Threading.CancellationToken.None))
                |> ignore

                dependencies.AddSingleton<PrincipalAdmission>(fun _ -> new PrincipalAdmission(1, 0))
                |> ignore

                dependencies.AddSingleton<InFlightRequests>() |> ignore
                dependencies.AddSingleton<ChangeBudget>() |> ignore
                dependencies.AddSingleton(PrincipalTagger(fun _ -> "synthetic-tag")) |> ignore
                dependencies.AddScoped<RequestCapacity>() |> ignore
                use provider = dependencies.BuildServiceProvider()
                let mutable dispatched = 0

                let handler =
                    ClaimGrind.Server.Route.represented
                        Api.operationExecute
                        Api.operationExecuteUnavailable
                        (fun _ _ -> failwith "The request selects DATA")
                        (fun _ input _ ->
                            dispatched <- dispatched + 1

                            Task.FromResult
                                {
                                    ExecuteReply.OperationId = input.OperationId
                                    Outcome = ExecuteResult.OutcomeUnknown
                                })

                let body =
                    Encoding.UTF8.GetBytes
                        """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"case.close","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"SYNTHETIC"},"expectedRevision":1},"inputs":{"field:outcome":"OTHER"}}"""

                let withActor principal _ work =
                    task {
                        let services =
                            ClaimGrind.Tests.ReadFixtures.services
                                ClaimGrind.Tests.ReadFixtures.installation
                                ClaimGrind.Tests.ReadFixtures.calendar
                                principal

                        let! result = work services
                        return Ok result
                    }

                let send (values: string list) =
                    task {
                        use scope = provider.CreateScope()
                        use input = new MemoryStream(body)
                        use output = new MemoryStream()
                        let context = DefaultHttpContext()
                        context.RequestServices <- scope.ServiceProvider
                        context.Request.Scheme <- "https"
                        context.Request.Method <- "POST"
                        context.Request.Path <- "/api/operation.execute"
                        context.Request.Headers.Host <- origin.Authority
                        context.Request.Headers.Authorization <- "Bearer synthetic"
                        context.Request.Headers["ClaimGrind-Contract"] <- ContractIdentity.value

                        context.Request.Headers["ClaimGrind-Installation"] <-
                            ClaimGrind.Tests.ReadFixtures.installation.ToString("D")

                        context.Request.Headers[Representation.HeaderName] <-
                            StringValues(values |> List.toArray)

                        context.Request.ContentType <- "application/json"
                        context.Request.ContentLength <- Nullable(int64 body.Length)
                        context.Request.Body <- input
                        context.Response.Body <- output
                        context.Connection.RemoteIpAddress <- IPAddress.Loopback

                        let! result = ApiRoutes.handle handler configuration withActor context
                        do! result.ExecuteAsync context
                        return context.Response.StatusCode, output.ToArray()
                    }

                for values in [ [ "UNKNOWN" ]; [ "HUMAN"; "DATA" ]; [ "" ] ] do
                    let! status, response = send values |> Async.AwaitTask
                    Expect.equal status 400 "Sanitized pre-dispatch transport refusal"

                    Expect.isOk
                        (HostFailureCodecs.decode response)
                        "Host failure remains independently renderable"

                    Expect.equal dispatched 0 "No use case starts for invalid selection"

                let! status, _ = send [ "DATA" ] |> Async.AwaitTask

                Expect.equal
                    status
                    200
                    "The same authenticated request passes with valid negotiation"

                Expect.equal
                    dispatched
                    1
                    "Positive control proves the request was otherwise executable at ingress"
            finally
                Directory.Delete(directory, true)
        })
