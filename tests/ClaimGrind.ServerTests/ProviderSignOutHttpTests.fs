module ClaimGrind.ServerTests.ProviderSignOutHttpTests

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.Logging
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Server
open ClaimGrind.Server.Composition
open ClaimGrind.ServerTests.LogoutTokens
open ClaimGrind.TestSupport

/// A provider whose published keys, health and pace the test decides.
type private Provider() =
    inherit HttpMessageHandler()
    let asked = Collections.Concurrent.ConcurrentQueue<int64>()
    member val Keys: SigningKey list = [] with get, set
    member val Down = false with get, set
    /// Holds the replies. One with the keys has them as they were when it was asked.
    member val Hold = Task.CompletedTask with get, set
    member _.Fetches = asked.Count

    /// The shortest time between two questions, each of which starts with the discovery. It is read
    /// here a little after the server put them.
    member _.ShortestPause =
        List.ofSeq asked
        |> List.pairwise
        |> List.map Diagnostics.Stopwatch.GetElapsedTime
        |> List.min

    override this.SendAsync(request, token) =
        task {
            let discovery =
                (nonNull request.RequestUri).AbsolutePath.EndsWith "/openid-configuration"

            if discovery then
                asked.Enqueue(Diagnostics.Stopwatch.GetTimestamp())

            let published = this.Keys
            do! this.Hold.WaitAsync token

            if this.Down then
                return raise (HttpRequestException "Synthetic outage")
            else
                let keys = published |> List.map _.Jwk |> String.concat ","

                let text =
                    if discovery then
                        $"""{{"issuer":"{issuer}","authorization_endpoint":"https://identity.example.test/auth","token_endpoint":"https://identity.example.test/token","end_session_endpoint":"https://identity.example.test/logout","jwks_uri":"https://identity.example.test/keys"}}"""
                    else
                        $"""{{"keys":[{keys}]}}"""

                return new HttpResponseMessage(Content = new StringContent(text))
        }

/// Records what it is asked to end, and answers as the test says.
type private Store() =
    let asked = Collections.Concurrent.ConcurrentQueue<ProviderSignOut>()
    member _.Asked = List.ofSeq asked

    member val Answer: unit -> Task<SessionChanges<Guid list>> =
        (fun () -> Task.FromResult(SessionChanges.unchanged [])) with get, set

    interface ISessionStore with
        member _.StartFlow _ = raise (NotSupportedException())
        member _.Create(_, _, _, _, _, _, _) = raise (NotSupportedException())
        member _.Retrieve(_, _, _) = raise (NotSupportedException())
        member _.Renew(_, _, _, _, _) = raise (NotSupportedException())
        member _.Remove(_, _, _) = raise (NotSupportedException())

        member this.EndFromProvider(signOut, _) =
            asked.Enqueue signOut
            this.Answer()

let private configuration =
    {
        Issuer = Uri issuer
        TrustRoot = None
        ClientId = client
        ClientSecret = "synthetic"
        ApiAudience = "claimgrind-api"
        CliClientId = "claimgrind-cli"
        CliApprovalClientId = "claimgrind-cli-approval"
        WebApprovalClientId = "claimgrind-web-approval"
        WebApprovalClientSecret = "synthetic"
        AcceptedMethods = SyntheticMethod.accepted
        ServiceClientIds = Set.empty
    }

let private within check =
    async {
        do!
            task {
                use provider = new Provider()
                use current = new SigningKey("current")
                provider.Keys <- [ current ]
                use client = new HttpClient(provider, disposeHandler = false)
                use metadata = new IssuerMetadata(configuration, client, TimeProvider.System)
                let store = Store()

                use endpoint =
                    new ProviderSignOutEndpoint(
                        configuration,
                        metadata,
                        store,
                        SessionResults.providerSessionTag,
                        TimeProvider.System
                    )

                let builder = WebApplication.CreateBuilder()
                builder.WebHost.UseTestServer() |> ignore
                builder.Logging.ClearProviders() |> ignore
                use application = builder.Build()

                application.Use(Func<HttpContext, RequestDelegate, Task>(endpoint.Handle))
                |> ignore

                application.Run(fun context ->
                    context.Response.StatusCode <- 418
                    Task.CompletedTask)

                do! application.StartAsync()
                use http = application.GetTestClient()
                do! check http provider store current
            }
            |> Async.AwaitTask
    }

let private send (http: HttpClient) (fields: (string * string) list) =
    http.PostAsync(
        HostPaths.providerSignOut.Path,
        new FormUrlEncodedContent(fields |> List.map KeyValuePair)
    )

let private post http token = send http [ "logout_token", token ]

let private status (pending: Task<HttpResponseMessage>) =
    task {
        use! response = pending
        return int response.StatusCode
    }

let private now () = DateTimeOffset.UtcNow

let private person =
    PrincipalKey.human issuer "person" |> Result.toOption |> Option.get

let private answers (http: HttpClient) _ (store: Store) current =
    task {
        let tag = SessionResults.providerSessionTag "session"

        for change, expected in
            [
                ignore, ProviderSignOut.Session(tag, Some person)
                (fun (claims: Dictionary<string, objnull>) -> claims.Remove "sub" |> ignore),
                ProviderSignOut.Session(tag, None)
                (fun claims -> claims.Remove "sid" |> ignore), ProviderSignOut.Person person
            ] do
            use! response = post http (altered current (now ()) change)
            let! body = response.Content.ReadAsByteArrayAsync()
            Expect.equal (int response.StatusCode) 200 "A proven message is accepted"
            Expect.isEmpty body "The answer does not say what ended"
            Expect.isTrue (nonNull response.Headers.CacheControl).NoStore "It is not cached"
            Expect.isFalse (response.Headers.Contains "Set-Cookie") "It sets no cookie"
            Expect.equal (List.last store.Asked) expected "The store is asked for just these"

        let genuine = valid current (now ())
        let! extra = send http [ "other", "x"; "logout_token", genuine ] |> status
        Expect.equal extra 200 "Other fields are ignored, as the standard says"
        let before = store.Asked.Length

        for fields, message in
            [
                [ "logout_token", valid current (now().AddHours -1.) ], "An old message"
                [], "No token"
                [ "logout_token", genuine; "logout_token", genuine ], "Two tokens"
            ] do
            use! response = send http fields
            let! bytes = response.Content.ReadAsByteArrayAsync()
            Expect.equal (int response.StatusCode) 400 message
            Expect.isTrue (nonNull response.Headers.CacheControl).NoStore "It is not cached"
            use body = JsonDocument.Parse bytes
            let failure = body.RootElement.GetProperty "hostFailure"
            Expect.equal (failure.GetProperty("code").GetString()) "INPUT_INVALID" message

            Expect.isFalse
                ((string body.RootElement).Contains "REJECTED")
                "The answer does not say which rule refused it"

        use! read = http.GetAsync HostPaths.providerSignOut.Path
        Expect.equal (int read.StatusCode) 405 "It is only posted to"
        Expect.equal (List.ofSeq read.Content.Headers.Allow) [ "POST" ] "And says so"

        let! typed =
            http.PostAsync(HostPaths.providerSignOut.Path, new StringContent(genuine))
            |> status

        Expect.equal typed 415 "The message is a form"
        let! large = post http (String('a', 17 * 1024)) |> status
        Expect.equal large 413 "A message has a size limit"
        let! elsewhere = http.PostAsync("/other", new StringContent "") |> status
        Expect.equal elsewhere 418 "Other paths pass"
        Expect.equal store.Asked.Length before "None of them reached the store"
    }

let private failures (http: HttpClient) (provider: Provider) (store: Store) current =
    task {
        provider.Down <- true
        let! unreachable = post http (valid current (now ())) |> status
        Expect.equal unreachable 503 "Nothing is proven without the provider's keys"
        Expect.isEmpty store.Asked "The store is not asked"
        provider.Down <- false
        do! Task.Delay(TimeSpan.FromSeconds 2.1)

        for failure, expected in
            [
                (fun () -> raise (AdmissionRejectedException())), 429
                (fun () ->
                    raise (
                        Npgsql.NpgsqlException("Synthetic outage", IOException "Synthetic outage")
                    )),
                503
            ] do
            store.Answer <- failure
            let! answered = post http (valid current (now ())) |> status
            Expect.equal answered expected "The provider learns that nothing was ended"
    }

let private newKey (http: HttpClient) (provider: Provider) (store: Store) current =
    task {
        let! known = post http (valid current (now ())) |> status
        Expect.equal known 200 "The first message brings the provider's keys"
        use next = new SigningKey("next")
        use unknown = new SigningKey("unknown")
        provider.Keys <- [ current; next ]
        let! rotated = post http (valid next (now ())) |> status
        Expect.equal rotated 200 "A key published since is found"
        Expect.equal provider.Fetches 2 "By asking the provider once"

        for _ in 1..3 do
            let! refused =
                [ for _ in 1..6 -> post http (valid unknown (now ())) |> status ]
                |> Task.WhenAll

            Expect.allEqual refused 400 "A key nobody published proves nothing"

        Expect.isLessThanOrEqual provider.Fetches 5 "Messages that wait together share a question"

        Expect.isGreaterThanOrEqual
            provider.ShortestPause
            (TimeSpan.FromSeconds 1.95)
            "The provider is asked at most every 2 seconds"

        Expect.equal store.Asked.Length 2 "Only proven messages reach the store"
    }

/// The provider signs with a new key after it has answered a question that is still on its way.
let private newerThanQuestion (http: HttpClient) (provider: Provider) (store: Store) current =
    task {
        let! known = post http (valid current (now ())) |> status
        Expect.equal known 200 "The first message brings the provider's keys"
        use next = new SigningKey("next")
        use unknown = new SigningKey("unknown")
        let held = TaskCompletionSource()
        provider.Hold <- held.Task
        let first = post http (valid unknown (now ())) |> status
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

        while provider.Fetches < 2 do
            do! Task.Delay(10, deadline.Token)

        // The held reply is the discovery. The next one has the keys, still without the new one.
        let keysHeld = TaskCompletionSource()
        provider.Hold <- keysHeld.Task
        held.SetResult()
        do! Task.Delay 300
        provider.Keys <- [ current; next ]
        let genuine = post http (valid next (now ())) |> status
        do! Task.Delay 300
        provider.Hold <- Task.CompletedTask
        keysHeld.SetResult()
        let! refused = first
        Expect.equal refused 400 "Nobody published this key"
        let! answered = genuine
        Expect.equal answered 200 "An answer from before the message says nothing about its key"
        Expect.equal store.Asked.Length 2 "The genuine message reached the store"
    }

let private outageDuringSearch (http: HttpClient) (provider: Provider) (store: Store) current =
    task {
        let! known = post http (valid current (now ())) |> status
        Expect.equal known 200 "The first message brings the provider's keys"
        use next = new SigningKey("next")
        provider.Keys <- [ current; next ]
        provider.Down <- true
        let blamed = Collections.Concurrent.ConcurrentQueue<SecurityEvent>()

        use _events =
            Runtime.subscribeSecurityEvents (fun value ->
                if value.Event = SecurityEvent.ProviderSignOutRefused then
                    blamed.Enqueue value.Event)

        for _ in 1..2 do
            let! refused =
                [ for _ in 1..3 -> post http (valid next (now ())) |> status ] |> Task.WhenAll

            Expect.allEqual refused 503 "The provider is away, and the messages are not to blame"

        Expect.isEmpty blamed "Nor does the security log blame them"
        let! trusted = post http (valid current (now ())) |> status
        Expect.equal trusted 200 "The keys at hand still serve"
        provider.Down <- false
        let! found = post http (valid next (now ())) |> status
        Expect.equal found 200 "The key is found once the provider is back"
        Expect.equal store.Asked.Length 3 "Only proven messages reach the store"
    }

/// Keycloak waits 5 seconds for an answer and does not repeat its message.
let private senderLeaves (http: HttpClient) (provider: Provider) (store: Store) current =
    /// Sends a message, gives up while the server waits for the provider, and then goes on.
    let holds count key (waiting: unit -> Task<unit>) proceed message =
        task {
            use patience = new CancellationTokenSource()

            use content =
                new FormUrlEncodedContent([ KeyValuePair("logout_token", valid key (now ())) ])

            let sent = http.PostAsync(HostPaths.providerSignOut.Path, content, patience.Token)
            do! waiting ()
            patience.Cancel()
            Expect.equal store.Asked.Length (count - 1) "The message still waits"
            proceed ()

            // This host's client returns only once the server has finished with the request.
            let! left =
                task {
                    try
                        use! _ = sent
                        return false
                    with :? OperationCanceledException ->
                        return true
                }

            Expect.isTrue left "The sender stopped waiting"
            Expect.equal store.Asked.Length count message
        }

    task {
        let held = TaskCompletionSource()
        provider.Hold <- held.Task

        let asked () =
            task {
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                while provider.Fetches = 0 do
                    do! Task.Delay(10, deadline.Token)
            }

        do! holds 1 current asked held.SetResult "A message holds that waited for the first keys"

        use next = new SigningKey("next")
        provider.Keys <- [ current; next ]
        // The next question is not put before 2 seconds have passed.
        let soon () = task { do! Task.Delay 300 }
        do! holds 2 next soon ignore "A message holds that waited for a new key"
    }

let private flood (http: HttpClient) (provider: Provider) (store: Store) (current: SigningKey) =
    task {
        let! first = post http (valid current (now ())) |> status
        Expect.equal first 200 "The provider's keys are known"
        use forger = new SigningKey(current.Name)

        // Making keys takes seconds on a slow computer, and the server waits only 14 for the provider.
        let unknown =
            [
                for index in 1..40 do
                    use stranger = new SigningKey($"unknown-{index}")
                    valid stranger (now ())
            ]

        let forgeries = [ for _ in 1..200 -> valid forger (now ()) ]
        let held = TaskCompletionSource()
        provider.Hold <- held.Task
        let strangers = unknown |> List.map (post http >> status)

        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

        while strangers |> List.filter _.IsCompleted |> List.length < 32 do
            do! Task.Delay(10, deadline.Token)

        let forged = forgeries |> List.map (post http >> status)
        let genuine = post http (valid current (now ())) |> status
        let! answered = genuine.WaitAsync(TimeSpan.FromSeconds 2.)
        Expect.equal answered 200 "A genuine message still ends its session"
        let waiting = strangers |> List.filter (fun one -> not one.IsCompleted)
        Expect.equal waiting.Length 8 "Eight messages with unknown keys wait for the provider"
        held.SetResult()
        let! refused = Task.WhenAll forged
        Expect.allEqual refused 400 "Every forged message with a known key name is refused"
        let! strangers = Task.WhenAll strangers

        Expect.equal
            (strangers |> Array.countBy id |> Array.sortBy fst)
            [| 400, 8; 429, 32 |]
            "The others with an unknown key are refused at once"

        Expect.equal store.Asked.Length 2 "Only the genuine messages reached the store"
        // One message can come first and be asked about alone.
        Expect.isLessThanOrEqual provider.Fetches 3 "The messages that waited share a question"

        Expect.isGreaterThanOrEqual
            provider.ShortestPause
            (TimeSpan.FromSeconds 1.95)
            "The provider is asked at most every 2 seconds"
    }

let private logged (http: HttpClient) _ (store: Store) current =
    task {
        use writer = new StringWriter()
        let clock = SecurityEventLogTests.SetClock(DateTimeOffset.UtcNow)
        let log = SecurityEventLog.attach clock writer
        let actor = Guid.CreateVersion7()

        store.Answer <-
            fun () ->
                Task.FromResult
                    {
                        Value = [ actor ]
                        Ended = List.replicate 2 SessionEndReason.ProviderSignOut
                    }

        let! _ = post http (valid current (now ())) |> status
        store.Answer <- fun () -> Task.FromResult(SessionChanges.unchanged [])
        let! _ = post http (valid current (now ())) |> status

        for index in 1..500 do
            let! _ =
                post
                    http
                    (altered current (now ()) (fun claims -> claims["iss"] <- box $"other-{index}"))
                |> status

            let! _ = post http $"no-token-{index}" |> status
            ()

        log.Dispose()

        let lines =
            writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            |> List.ofArray

        let entries =
            lines
            |> List.map (fun line ->
                use document = JsonDocument.Parse line
                let root = document.RootElement

                root.GetProperty("event").GetString() |> nonNull,
                root.GetProperty("count").GetInt64(),
                root.GetProperty("details").GetRawText())
            |> List.sort

        Expect.equal
            entries
            (List.sort
                [
                    "PROVIDER_SIGN_OUT", 1L, $"""[{{"actors":["{actor}"],"sessions":2}}]"""
                    "PROVIDER_SIGN_OUT_REFUSED", 1L, """[{"cause":"ISSUER_REJECTED"}]"""
                    "PROVIDER_SIGN_OUT_REFUSED",
                    999L,
                    """[{"cause":"UNREADABLE"},{"cause":"ISSUER_REJECTED"}]"""
                ])
            "One line for the message that ended sessions, and two for a thousand refused ones"

        Expect.isFalse
            (lines
             |> List.exists (fun line -> line.Contains "other-" || line.Contains "person"))
            "Nothing a message says is written"
    }

[<Tests>]
let tests =
    // Security events have one process-wide channel.
    testSequenced
    <| testList
        "sign-out message from the provider"
        [
            testCaseAsync "is answered by its proof alone" (within answers)
            testCaseAsync "is refused while keys or sessions are unavailable" (within failures)
            testCaseAsync "with a new key asks the provider once" (within newKey)
            testCaseAsync
                "with a key newer than the question under way waits for the next one"
                (within newerThanQuestion)
            testCaseAsync
                "with a new key during an outage is not blamed"
                (within outageDuringSearch)
            testCaseAsync "holds although its sender stopped waiting" (within senderLeaves)
            testCaseAsync "is heard during a flood of forged ones" (within flood)
            testCaseAsync "leaves a bounded log" (within logged)
        ]
