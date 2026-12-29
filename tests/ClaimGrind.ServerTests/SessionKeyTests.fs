module ClaimGrind.ServerTests.SessionKeyTests

open ClaimGrind.TestSupport

open System
open System.IO
open System.Security.Claims
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Server
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Http

let private ticket () =
    AuthenticationTicket(
        ClaimsPrincipal(ClaimsIdentity([ Claim("sub", "synthetic") ], "oidc")),
        "Cookies"
    )

let private adapter storage provider =
    OidcTicketStore(
        System.Uri "https://issuer.example/",
        ClaimGrind.TestSupport.SyntheticMethod.accepted,
        TimeSpan.FromMinutes 30.,
        TimeSpan.FromHours 8.,
        storage,
        SessionResults.providerSessionTag,
        provider,
        ignore
    )
    :> ITicketStore

let private awaited () =
    task {
        let pending =
            TaskCompletionSource<SessionChanges<RetrievedSession option>>(
                TaskCreationOptions.RunContinuationsAsynchronously
            )

        let storage =
            { new ISessionStore with
                member _.StartFlow _ = Task.FromResult(Guid.NewGuid())

                member _.Create(_, _, _, _, _, _, _) =
                    Task.FromResult(SessionChanges.unchanged "synthetic-key")

                member _.Retrieve(_, _, _) = pending.Task

                member _.Renew(_, _, _, _, _) =
                    Task.FromResult(SessionChanges.unchanged ())

                member _.EndFromProvider(_, _) =

                    Task.FromResult(SessionChanges.unchanged [])


                member _.Remove(_, _, _) =
                    Task.FromResult(SessionChanges.unchanged ())
            }

        let store = adapter storage (EphemeralDataProtectionProvider())
        let retrieval = store.RetrieveAsync "synthetic-key"
        Expect.isFalse retrieval.IsCompleted "Retrieval awaits actual storage completion"
        pending.SetResult(SessionChanges.unchanged None)
        let! found = retrieval
        Expect.isNull found "Missing session refuses authentication"
    }

let private protectionFailures () =
    task {
        let mutable payload = SessionResults.stored [||]
        let mutable removed = false

        let storage =
            { new ISessionStore with
                member _.StartFlow _ = Task.FromResult(Guid.NewGuid())

                member _.Create(principal, _, protect, _, _, _, _) =
                    payload <- ClaimGrind.TestSupport.SessionResults.statusTicket principal protect

                    Task.FromResult(SessionChanges.unchanged "synthetic-key")

                member _.Retrieve(_, _, _) =
                    Task.FromResult(
                        SessionChanges.unchanged (Some(SessionResults.retrieved payload))
                    )

                member _.Renew(_, _, _, _, _) =
                    Task.FromResult(SessionChanges.unchanged ())

                member _.EndFromProvider(_, _) =

                    Task.FromResult(SessionChanges.unchanged [])


                member _.Remove(_, _, _) =
                    removed <- true
                    Task.FromResult(SessionChanges.unchanged ())
            }

        let diagnostics = ResizeArray<string>()

        let first =
            OidcTicketStore(
                System.Uri "https://issuer.example/",
                ClaimGrind.TestSupport.SyntheticMethod.accepted,
                TimeSpan.FromMinutes 30.,
                TimeSpan.FromHours 8.,
                storage,
                SessionResults.providerSessionTag,
                EphemeralDataProtectionProvider(),
                diagnostics.Add
            )
            :> ITicketStore

        let! key = first.StoreAsync(ticket ())
        let! recovered = first.RetrieveAsync key
        Expect.isNotNull recovered "Protected ticket round trips"

        let second =
            OidcTicketStore(
                System.Uri "https://issuer.example/",
                ClaimGrind.TestSupport.SyntheticMethod.accepted,
                TimeSpan.FromMinutes 30.,
                TimeSpan.FromHours 8.,
                storage,
                SessionResults.providerSessionTag,
                EphemeralDataProtectionProvider(),
                diagnostics.Add
            )
            :> ITicketStore

        let! lost = second.RetrieveAsync key
        Expect.isNull lost "Key loss fails closed"
        Expect.isTrue removed "Unprotectable row is invalidated"

        Expect.sequenceEqual
            diagnostics
            [ "OIDC_SESSION_UNREADABLE" ]
            "Malformed protected data has a safe distinct diagnostic"
    }

let private keyContinuity () =
    task {
        let path = PrivateTestPaths.newPrivateDirectory "claimgrind-key-continuity-"

        try
            let mutable payload = SessionResults.stored [||]

            let storage =
                { new ISessionStore with
                    member _.StartFlow _ = Task.FromResult(Guid.NewGuid())

                    member _.Create(principal, _, protect, _, _, _, _) =
                        payload <-
                            ClaimGrind.TestSupport.SessionResults.statusTicket principal protect

                        Task.FromResult(SessionChanges.unchanged "synthetic-key")

                    member _.Retrieve(_, _, _) =
                        Task.FromResult(
                            SessionChanges.unchanged (Some(SessionResults.retrieved payload))
                        )

                    member _.Renew(_, _, _, _, _) =
                        Task.FromResult(SessionChanges.unchanged ())

                    member _.EndFromProvider(_, _) =

                        Task.FromResult(SessionChanges.unchanged [])


                    member _.Remove(_, _, _) =
                        Task.FromResult(SessionChanges.unchanged ())
                }

            let first = adapter storage (DataProtectionProvider.Create(DirectoryInfo path))
            let! key = first.StoreAsync(ticket ())
            let restarted = adapter storage (DataProtectionProvider.Create(DirectoryInfo path))
            let! found = restarted.RetrieveAsync key
            Expect.isNotNull found "A fresh provider with the same key ring decrypts the session"
        finally
            Directory.Delete(path, true)
    }

let private storageFailure () =
    task {
        let storage =
            { new ISessionStore with
                member _.StartFlow _ = Task.FromResult(Guid.NewGuid())

                member _.Create(_, _, _, _, _, _, _) =
                    Task.FromException<SessionChanges<string>>(
                        IOException "Synthetic database failure"
                    )

                member _.Retrieve(_, _, _) =
                    Task.FromException<SessionChanges<RetrievedSession option>>(
                        IOException "Synthetic database failure"
                    )

                member _.Renew(_, _, _, _, _) =
                    Task.FromException<SessionChanges<unit>>(
                        IOException "Synthetic database failure"
                    )

                member _.EndFromProvider(_, _) =

                    Task.FromResult(SessionChanges.unchanged [])


                member _.Remove(_, _, _) =
                    Task.FromException<SessionChanges<unit>>(
                        IOException "Synthetic database failure"
                    )
            }

        let diagnostics = ResizeArray<string>()

        let store =
            OidcTicketStore(
                System.Uri "https://issuer.example/",
                ClaimGrind.TestSupport.SyntheticMethod.accepted,
                TimeSpan.FromMinutes 30.,
                TimeSpan.FromHours 8.,
                storage,
                SessionResults.providerSessionTag,
                EphemeralDataProtectionProvider(),
                diagnostics.Add
            )
            :> ITicketStore

        let assertInterruption expected (work: Task) =
            task {
                try
                    do! work
                    failtest "A provider failure cannot produce a normal ticket outcome."
                with :? SessionInterruptedException as error ->
                    Expect.equal error.Reason expected "The provider failure retains its meaning"
            }

        do! assertInterruption SessionInterruption.Unavailable (store.RetrieveAsync "synthetic")
        do! assertInterruption SessionInterruption.Unavailable (store.StoreAsync(ticket ()))

        do!
            assertInterruption
                SessionInterruption.Unavailable
                (store.RenewAsync("synthetic", ticket ()))

        do! assertInterruption SessionInterruption.LogoutUnconfirmed (store.RemoveAsync "synthetic")

        Expect.sequenceEqual
            diagnostics
            (List.replicate 4 "OIDC_SESSION_UNAVAILABLE")
            "Each database failure has a safe distinct diagnostic"
    }

let private requestAbort () =
    task {
        let mutable observed = CancellationToken.None

        let storage =
            { new ISessionStore with
                member _.StartFlow _ = Task.FromResult(Guid.NewGuid())

                member _.Create(_, _, _, _, _, _, _) =
                    Task.FromResult(SessionChanges.unchanged "synthetic")

                member _.Retrieve(_, _, token) =
                    task {
                        observed <- token
                        do! Task.Delay(Timeout.Infinite, token)
                        return SessionChanges.unchanged None
                    }

                member _.Renew(_, _, _, _, _) =
                    Task.FromResult(SessionChanges.unchanged ())

                member _.EndFromProvider(_, _) =

                    Task.FromResult(SessionChanges.unchanged [])


                member _.Remove(_, _, _) =
                    Task.FromResult(SessionChanges.unchanged ())
            }

        let store = adapter storage (EphemeralDataProtectionProvider())
        use aborted = new CancellationTokenSource()
        let context = DefaultHttpContext()
        context.RequestAborted <- aborted.Token
        let waiting = store.RetrieveAsync("synthetic", context, CancellationToken.None)
        Expect.isFalse waiting.IsCompleted "An active request awaits the actual storage operation"
        aborted.Cancel()

        try
            let! _ = waiting
            failtest "Request abortion is not an authoritative absence."
        with :? OperationCanceledException ->
            ()

        Expect.isTrue
            observed.IsCancellationRequested
            "The session port receives the context's cancellation"
    }

/// What a request says about the person reaches the store, and the page learns the session's end.
let private statedActivity () =
    task {
        let mutable stored = SessionResults.stored [||]
        let stated = ResizeArray<TimeSpan option>()

        let storage =
            { new ISessionStore with
                member _.StartFlow _ = Task.FromResult(Guid.NewGuid())

                member _.Create(principal, _, protect, _, _, _, _) =
                    stored <- SessionResults.statusTicket principal protect
                    Task.FromResult(SessionChanges.unchanged "synthetic")

                member _.Retrieve(key, idleFor, _) =
                    stated.Add idleFor

                    (if key = "synthetic" then
                         Some(SessionResults.retrieved stored)
                     else
                         None)
                    |> SessionChanges.unchanged
                    |> Task.FromResult

                member _.Renew(_, _, _, _, _) =
                    Task.FromResult(SessionChanges.unchanged ())

                member _.EndFromProvider(_, _) =
                    Task.FromResult(SessionChanges.unchanged [])

                member _.Remove(_, _, _) =
                    Task.FromResult(SessionChanges.unchanged ())
            }

        let store = adapter storage (EphemeralDataProtectionProvider())
        let! key = store.StoreAsync(ticket ())

        let request (key: string) (sent: string array) =
            task {
                let context = DefaultHttpContext()

                context.Request.Headers["ClaimGrind-Activity"] <-
                    Microsoft.Extensions.Primitives.StringValues sent

                let! found = store.RetrieveAsync(key, context, CancellationToken.None)
                return not (isNull found), string context.Response.Headers["ClaimGrind-Session-End"]
            }

        for sent, expected in
            [
                [||], None
                [| "4200" |], Some(TimeSpan.FromSeconds 4.2)
                [| "soon" |], None
                [| "4200"; "4200" |], None
            ] do
            stated.Clear()
            let! found = request key sent

            Expect.equal
                found
                (true, "IDLE;remaining=1800000;notice=120000")
                "No statement refuses a request, and each learns the end"

            Expect.sequenceEqual stated [ expected ] $"{List.ofArray sent}"

        let! missing = request "another" [| "0" |]
        Expect.equal missing (false, "") "Without a session there is no end to state"
    }

let private keyDirectory () =
    let path = PrivateTestPaths.newPrivateDirectory "claimgrind-key-policy-"

    try
        SessionKeys.admit path |> ignore

        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead
            ||| UnixFileMode.UserWrite
            ||| UnixFileMode.UserExecute
            ||| UnixFileMode.GroupRead
        )

        Expect.throws
            (fun () -> SessionKeys.admit path |> ignore)
            "Group-readable key directories refuse"
    finally
        Directory.Delete(path, true)

/// A synthetic installation key; production uses the key derived from the installation data key.
let private syntheticSeal () =
    let key = Security.Cryptography.RandomNumberGenerator.GetBytes 32

    let seal (plain: byte array) =
        let envelope = Array.zeroCreate<byte>(12 + plain.Length + 16)
        Security.Cryptography.RandomNumberGenerator.Fill(envelope.AsSpan(0, 12))
        use aes = new Security.Cryptography.AesGcm(key, 16)

        aes.Encrypt(
            ReadOnlySpan(envelope, 0, 12),
            ReadOnlySpan plain,
            envelope.AsSpan(12, plain.Length),
            envelope.AsSpan(12 + plain.Length, 16)
        )

        envelope

    let openSealed (envelope: byte array) =
        let plain = Array.zeroCreate<byte>(envelope.Length - 28)
        use aes = new Security.Cryptography.AesGcm(key, 16)

        aes.Decrypt(
            ReadOnlySpan(envelope, 0, 12),
            ReadOnlySpan(envelope, 12, plain.Length),
            ReadOnlySpan(envelope, 12 + plain.Length, 16),
            plain.AsSpan()
        )

        plain

    KeyRingSeal(seal, openSealed)

let private provider path keyRing =
    let services = Microsoft.Extensions.DependencyInjection.ServiceCollection()

    let storage =
        { new ISessionStore with
            member _.StartFlow _ = Task.FromResult(Guid.NewGuid())

            member _.Create(_, _, _, _, _, _, _) =
                Task.FromResult(SessionChanges.unchanged "unused")

            member _.Retrieve(_, _, _) =
                Task.FromResult(SessionChanges.unchanged None)

            member _.Renew(_, _, _, _, _) =
                Task.FromResult(SessionChanges.unchanged ())

            member _.EndFromProvider(_, _) =

                Task.FromResult(SessionChanges.unchanged [])


            member _.Remove(_, _, _) =
                Task.FromResult(SessionChanges.unchanged ())
        }

    SessionKeys.configure
        (SessionKeys.admit path)
        keyRing
        (Uri "https://issuer.example/")
        ClaimGrind.TestSupport.SyntheticMethod.accepted
        (TimeSpan.FromMinutes 30.)
        storage
        SessionResults.providerSessionTag
        services

    Microsoft.Extensions.DependencyInjection
        .ServiceCollectionContainerBuilderExtensions.BuildServiceProvider
        services

let private protector (services: IServiceProvider) =
    Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
        .GetRequiredService<IDataProtectionProvider>(services)
        .CreateProtector("claimgrind-key-ring-test")

let private keyRingAtRest () =
    let path = PrivateTestPaths.newPrivateDirectory "claimgrind-key-ring-"

    try
        let keyRing = syntheticSeal ()
        let canary = "synthetic-session-canary"
        let protectedValue = (protector (provider path keyRing)).Protect canary
        let files = Directory.GetFiles(path, "*.xml")
        Expect.isNonEmpty files "The provider persisted its key"

        for file in files do
            let text = File.ReadAllText file
            Expect.stringContains text "claimgrindKeyRing" "The key is sealed by the installation"
            Expect.isFalse (text.Contains "<value>") "No master key is stored in plain text"

            Expect.isTrue
                (SessionKeys.sealedKey (File.ReadAllBytes file))
                "The stored key is admitted"

        Expect.equal
            ((protector (provider path keyRing)).Unprotect protectedValue)
            canary
            "A restarted writer with the installation key reads its sessions"

        let other = protector (provider path (syntheticSeal ()))

        let refused =
            try
                other.Unprotect protectedValue |> ignore
                false
            with :? Security.Cryptography.CryptographicException ->
                true

        Expect.isTrue refused "Another installation's key cannot open the ring"
    finally
        Directory.Delete(path, true)

let private plaintextKeyRefused () =
    let path = PrivateTestPaths.newPrivateDirectory "claimgrind-key-ring-plain-"

    try
        // A key ring written without the installation key, as an earlier build or a copied ring would be.
        (DataProtectionProvider.Create(DirectoryInfo path)).CreateProtector("plain").Protect "x"
        |> ignore

        let file = Directory.GetFiles(path, "*.xml") |> Array.exactlyOne
        File.SetUnixFileMode(file, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

        Expect.isFalse
            (SessionKeys.sealedKey (File.ReadAllBytes file))
            "A plaintext key is not sealed"

        try
            SessionKeys.admit path |> ignore
            failtest "A plaintext key ring was admitted"
        with WebStartupException problem ->
            Expect.isTrue (problem.IsKeyRingUnprotected) "The refusal names the unprotected ring"
    finally
        Directory.Delete(path, true)

/// Someone who can write the key-ring directory but lacks the installation key cannot plant a key.
let private injectedKeyIgnored () =
    let path = PrivateTestPaths.newPrivateDirectory "claimgrind-key-ring-inject-"

    try
        let keyRing = syntheticSeal ()
        let writer = protector (provider path keyRing)
        let legitimate = writer.Protect "synthetic-legitimate"

        // The planted key is newer, so an unfiltered ring would prefer it for new protection too.
        let planted =
            (DataProtectionProvider.Create(
                DirectoryInfo path,
                fun builder -> builder.SetApplicationName(SessionKeys.applicationName) |> ignore
            ))
                .CreateProtector("claimgrind-key-ring-test")

        let forged = planted.Protect "synthetic-forged"
        // The running writer meets an unknown key id, reloads its ring and must skip the planted key.
        Expect.equal
            (writer.Unprotect legitimate)
            "synthetic-legitimate"
            "Sealed keys still serve the writer"

        let accepted =
            try
                writer.Unprotect forged |> ignore
                true
            with :? Security.Cryptography.CryptographicException ->
                false

        Expect.isFalse accepted "Data protected by a planted plaintext key is refused"

        let restartRefused =
            try
                provider path keyRing |> ignore
                false
            with WebStartupException problem ->
                problem.IsKeyRingUnprotected

        Expect.isTrue restartRefused "A restart refuses the planted key visibly"
    finally
        Directory.Delete(path, true)

[<Tests>]
let tests =
    testList
        "Database session adapter"
        [
            testCaseAsync
                "session retrieval awaits storage"
                (async { do! awaited () |> Async.AwaitTask })
            testCaseAsync
                "key loss invalidates protected tickets"
                (async { do! protectionFailures () |> Async.AwaitTask })
            testCaseAsync
                "key ring survives restart"
                (async { do! keyContinuity () |> Async.AwaitTask })
            testCaseAsync
                "database failure fails closed"
                (async { do! storageFailure () |> Async.AwaitTask })
            testCaseAsync
                "request abort reaches session storage"
                (async { do! requestAbort () |> Async.AwaitTask })
            testCaseAsync
                "a request states the person's last input and learns the session's end"
                (async { do! statedActivity () |> Async.AwaitTask })
            testCase "key directory is owner-only" keyDirectory
            testCase "the key ring is encrypted with the installation key at rest" keyRingAtRest
            testCase "a plaintext key ring is refused at startup" plaintextKeyRefused
            testCase "a plaintext key planted while the writer runs is ignored" injectedKeyIgnored
        ]
