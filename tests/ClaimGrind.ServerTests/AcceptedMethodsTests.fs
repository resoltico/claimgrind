/// Which sign-in methods prove a second factor, decided from the tokens a provider signs.
module ClaimGrind.ServerTests.AcceptedMethodsTests

open System
open System.IO
open System.Security.Claims
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.IdentityModel.JsonWebTokens
open Microsoft.IdentityModel.Tokens
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Domain
open ClaimGrind.Server
open ClaimGrind.TestSupport

let private issuer = Uri "https://issuer.example.test/realm"

let private methods text =
    AcceptedMethods.parse text
    |> Result.defaultWith (failtestf "The list is valid, got %A")

let private accepted = methods "passkey,otp"

/// The identity the product's own token handler makes of a signed token with this `amr`.
let private verified kind client profile (amr: string option) =
    let key = SymmetricSecurityKey(Array.init 32 byte)
    let handler = JsonWebTokenHandler(MapInboundClaims = false)

    let members =
        [
            "iss", "\"https://issuer.example.test/realm\""
            "sub", "\"person\""
            "azp", $"\"{client}\""
            "typ", $"\"{kind}\""
            "claimgrind_principal", $"\"{profile}\""
            "iat", "1800000000"
            "auth_time", "1800000000"
            for value in Option.toList amr do
                "amr", value
        ]
        |> List.map (fun (name, value) -> $"\"{name}\":{value}")
        |> String.concat ","

    let token =
        handler.CreateToken(
            "{" + members + "}",
            SigningCredentials(key, SecurityAlgorithms.HmacSha256)
        )

    let result =
        handler
            .ValidateTokenAsync(
                token,
                TokenValidationParameters(
                    ValidIssuer = issuer.AbsoluteUri,
                    IssuerSigningKey = key,
                    ValidateAudience = false,
                    ValidateLifetime = false
                )
            )
            .GetAwaiter()
            .GetResult()

    if not result.IsValid then
        failtestf "The synthetic token is valid, got %O" result.Exception

    ClaimsPrincipal result.ClaimsIdentity

let private browserProven list amr =
    match PrincipalIdentity.browserSignIn list (verified "ID" "web" "human" amr) with
    | Some(PersonSignIn.Proven _) -> true
    | Some(PersonSignIn.Unproven _) -> false
    | None -> failtest "The ID token states a sign-in"

let private commandLineProven list amr =
    match
        PrincipalIdentity.fromAccessToken
            issuer
            "cli"
            (Set.singleton "service")
            list
            (verified "Bearer" "cli" "human" amr)
    with
    | Ok(SignedIn.Proven _) -> true
    | Ok(SignedIn.Unproven key) ->
        Expect.equal
            (Ok key)
            (PrincipalKey.human issuer.AbsoluteUri "person")
            "An unproven sign-in still knows whose requests to limit"

        false
    | Error failure -> failtestf "The access token identifies a person, got %A" failure

let private claimForms =
    [
        Some "[\"pwd\",\"passkey\"]", true
        Some "[\"otp\"]", true
        // The handler presents a lone text and a list of one alike.
        Some "\"passkey\"", true
        Some "[1,null,\"otp\"]", true
        None, false
        Some "null", false
        Some "[]", false
        Some "[\"pwd\"]", false
        Some "[\"pwd\",\"recovery\"]", false
        Some "\"passkey,otp\"", false
        Some "\"pwd passkey\"", false
        Some "[\"Passkey\",\"OTP\"]", false
        Some "[\" passkey\",\"passkey2\"]", false
        Some "[[\"passkey\"]]", false
        Some "{\"passkey\":true}", false
        Some "{\"method\":\"passkey\"}", false
        Some "true", false
        Some "1", false
    ]

let private everyClaimForm () =
    for amr, expected in claimForms do
        let described = Option.defaultValue "no claim" amr
        Expect.equal (browserProven accepted amr) expected $"ID token with {described}"
        Expect.equal (commandLineProven accepted amr) expected $"Access token with {described}"

let private onlyText () =
    // The handler writes numbers and booleans as text of another type.
    Expect.isFalse (browserProven (methods "1") (Some "[1]")) "A number is not the text 1"
    Expect.isTrue (browserProven (methods "1") (Some "[\"1\"]")) "The text 1 is"
    Expect.isFalse (browserProven (methods "true") (Some "true")) "A truth value is not text"

let private serviceAccounts () =
    let admitted amr =
        PrincipalIdentity.fromAccessToken
            issuer
            "cli"
            (Set.singleton "service")
            accepted
            (verified "Bearer" "service" "service" amr)

    for amr in [ None; Some "[\"pwd\"]"; Some "[\"passkey\"]" ] do
        match admitted amr with
        | Ok(SignedIn.Proven principal) ->
            Expect.equal
                (Ok(AuthenticatedPrincipals.key principal))
                (PrincipalKey.service issuer.AbsoluteUri "service")
                "A service account signs in with its own secret, whatever the claim says"
        | other -> failtestf "A service account needs no second factor, got %A" other

let private lists () =
    Expect.equal (methods " otp , passkey ") accepted "Blanks around a value and order don't count"

    Expect.equal
        (AcceptedMethods.canonical (methods "passkey,otp"))
        (AcceptedMethods.canonical (methods "otp,passkey"))
        "Both orders are the same list"

    Expect.isOk (AcceptedMethods.parse "sms,tel,hwk,swk,sc,mfa") "An operator may accept these"

    for text in
        [
            ""
            " "
            ","
            "passkey,"
            "passkey,,otp"
            "otp,otp"
            "otp, otp"
            String('a', 65)
        ] do
        Expect.equal
            (AcceptedMethods.parse text)
            (Error [ MethodListProblem.Malformed ])
            $"Refused: '{text}'"

let private insufficientValues () =
    let expected =
        [
            for value in [ "pwd"; "pin"; "kba" ] do
                value, MethodShortcoming.KnowledgeOnly
            "user", MethodShortcoming.PresenceOnly
            for value in [ "geo"; "rba"; "wia" ] do
                value, MethodShortcoming.CircumstanceOnly
            for value in [ "face"; "fpt"; "iris"; "retina"; "vbm" ] do
                value, MethodShortcoming.BodyFeatureOnly
        ]

    for value, shortcoming in expected do
        for written in [ value; value.ToUpperInvariant() ] do
            Expect.equal
                (AcceptedMethods.parse ("passkey," + written))
                (Error [ MethodListProblem.Insufficient(value, shortcoming) ])
                $"{written} proves no second factor, also beside one that does"

    Expect.equal
        (AcceptedMethods.parse "pwd,passkey,face")
        (Error
            [
                MethodListProblem.Insufficient("pwd", MethodShortcoming.KnowledgeOnly)
                MethodListProblem.Insufficient("face", MethodShortcoming.BodyFeatureOnly)
            ])
        "Every refused value is named"

/// Opens a session under one list and reads it back under another. Returns whether it opened again,
/// why it ended, and what the log said.
let private reopened openedWith list prepare =
    task {
        let mutable stored = SessionResults.stored [||]
        let ended = ResizeArray<SessionEndReason>()
        let diagnostics = ResizeArray<string>()
        let protection = EphemeralDataProtectionProvider()

        let storage =
            { new ISessionStore with
                member _.StartFlow _ = Task.FromResult(Guid.NewGuid())

                member _.Create(principal, _, protect, _, _, _, _) =
                    stored <- SessionResults.statusTicket principal protect
                    Task.FromResult(SessionChanges.unchanged "synthetic-key")

                member _.Retrieve(_, _, _) =
                    Task.FromResult(
                        SessionChanges.unchanged (Some(SessionResults.retrieved stored))
                    )

                member _.Renew(_, _, _, _, _) =
                    Task.FromResult(SessionChanges.unchanged ())

                member _.EndFromProvider(_, _) =

                    Task.FromResult(SessionChanges.unchanged [])


                member _.Remove(_, reason, _) =
                    ended.Add reason
                    Task.FromResult(SessionChanges.unchanged ())
            }

        let store list =
            OidcTicketStore(
                issuer,
                methods list,
                TimeSpan.FromMinutes 30.,
                TimeSpan.FromHours 8.,
                storage,
                SessionResults.providerSessionTag,
                protection,
                diagnostics.Add
            )
            :> ITicketStore

        let ticket =
            AuthenticationTicket(
                ClaimsPrincipal(ClaimsIdentity([ Claim("sub", "synthetic") ], "oidc")),
                CookieAuthenticationDefaults.AuthenticationScheme
            )

        let! key = (store openedWith).StoreAsync ticket
        stored <- prepare protection stored
        let! found = (store list).RetrieveAsync key
        return not (isNull found), List.ofSeq ended, List.ofSeq diagnostics
    }

/// A sealed payload that states no method list, so nobody can tell what its sign-in proved.
let private sealedWithoutMethods (protection: IDataProtectionProvider) stored =
    let properties = AuthenticationProperties()
    properties.Items["ClaimGrind.BrowserCredential"] <- "status"

    let ticket =
        AuthenticationTicket(
            ClaimsPrincipal(ClaimsIdentity([ Claim("sub", "synthetic") ], "oidc")),
            properties,
            CookieAuthenticationDefaults.AuthenticationScheme
        )

    { stored with
        Payload =
            protection
                .CreateProtector(
                    "ClaimGrind.Server.DatabaseSessionTicket.2",
                    SessionBinding.purposes stored.Binding
                )
                .Protect(TicketSerializer.Default.Serialize ticket)
    }

let private listChanges () =
    task {
        let unchanged _ stored = stored
        let changed = false, [ SessionEndReason.AcceptedMethodsChanged ], []
        let! same = reopened "passkey,otp" "otp,passkey" unchanged
        Expect.equal same (true, [], []) "The same list in another order ends nobody's session"

        for before, after in [ "passkey,otp", "passkey"; "passkey", "passkey,otp" ] do
            let! other = reopened before after unchanged
            Expect.equal other changed $"A session opened under {before} ends under {after}"

        let! unstated = reopened "passkey,otp" "passkey,otp" sealedWithoutMethods

        Expect.equal
            unstated
            changed
            "A session without a method list ends for its own reason and is not reported as unreadable"
    }

let private passwordAloneRequest () =
    let authentication =
        { new IAuthenticationService with
            member _.AuthenticateAsync(_, _) =
                let principal = verified "Bearer" "cli" "human" (Some "[\"pwd\"]")

                Task.FromResult(
                    AuthenticateResult.Success(
                        AuthenticationTicket(principal, AuthMiddleware.BearerScheme)
                    )
                )

            member _.ChallengeAsync(_, _, _) = Task.CompletedTask
            member _.ForbidAsync(_, _, _) = Task.CompletedTask
            member _.SignInAsync(_, _, _, _) = Task.CompletedTask
            member _.SignOutAsync(_, _, _) = Task.CompletedTask
        }

    let services = ServiceCollection()
    services.AddSingleton<IAuthenticationService> authentication |> ignore
    let context = DefaultHttpContext()
    context.RequestServices <- services.BuildServiceProvider()
    context

let private events () =
    let clock =
        SecurityEventLogTests.SetClock(DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero))

    use writer = new StringWriter()
    use _log = SecurityEventLog.attach clock writer

    let admit () =
        RequestGate.bearerActor
            { TestServerFixture.oidc with
                AcceptedMethods = accepted
            }
            (passwordAloneRequest ())
        |> _.GetAwaiter().GetResult()
        |> function
            | Ok(SignedIn.Unproven _) -> ()
            | other -> failtestf "The sign-in is unproven, got %A" other

    for _ in 1..40 do
        admit ()

    clock.Now <- clock.Now + SecurityEventLog.interval
    admit ()

    let lines =
        writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun line ->
            use document = JsonDocument.Parse line
            let root = document.RootElement

            Expect.isFalse
                (root.TryGetProperty "details" |> fst)
                "The event carries nothing about the person"

            for told in [ "person"; "issuer.example.test"; "pwd" ] do
                Expect.isFalse (line.Contains told) "The event names nobody and no method"

            root.GetProperty("event").GetString(), root.GetProperty("count").GetInt64())

    Expect.equal
        lines
        [| "SECOND_FACTOR_MISSING", 1L; "SECOND_FACTOR_MISSING", 40L |]
        "Refused sign-ins are counted, with one line per interval"

[<Tests>]
let eventTests =
    // Security events have one process-wide channel, so this case must not overlap others.
    testSequenced
    <| testCase "refused sign-ins are counted in an event that names nobody" events

[<Tests>]
let tests =
    testList
        "accepted sign-in methods"
        [
            testCase "every form of the claim in both kinds of token" everyClaimForm
            testCase "only text counts as a method" onlyText
            testCase "service accounts are unaffected" serviceAccounts
            testCase "lists an operator may write" lists
            testCaseTask "a session ends when the accepted list changes" listChanges
            testCase "values that prove no second factor are refused" insufficientValues
        ]
