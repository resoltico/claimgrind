module ClaimGrind.ServerTests.SignOutTokenTests

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text
open Expecto
open Microsoft.IdentityModel.Tokens
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Server
open ClaimGrind.ServerTests.LogoutTokens

let private now = DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero)

let private judge (keys: SigningKey list) raw =
    match SignOutToken.read raw with
    | Error problem -> Error problem
    | Ok message ->
        match message.Candidates(keys |> List.map _.Public) with
        | [] -> Error SignOutProblem.KeyUnknown
        | candidates ->
            (SignOutToken.verify (Uri issuer) client now candidates message)
                .GetAwaiter()
                .GetResult()

let private person = PrincipalKey.human issuer "person" |> Result.toOption

let private seconds (instant: DateTimeOffset) = box (instant.ToUnixTimeSeconds())
let private events (value: objnull) = box (Dictionary(dict [ event, value ]))

let private set name value (claims: Dictionary<string, objnull>) = claims[name] <- value
let private drop (name: string) (claims: Dictionary<string, objnull>) = claims.Remove name |> ignore

[<Tests>]
let tests =
    testList
        "logout token"
        [
            testCase "names a person, a session or both" (fun () ->
                use key = new SigningKey("current")

                for change, expected, message in
                    [
                        ignore,
                        {
                            Person = person
                            Session = Some "session"
                        },
                        "Both"
                        drop "sid", { Person = person; Session = None }, "Only the person"
                        drop "sub",
                        {
                            Person = None
                            Session = Some "session"
                        },
                        "Only the session"
                        set "aud" (box [| client |]),
                        {
                            Person = person
                            Session = Some "session"
                        },
                        "An audience list of one"
                        set "iat" (seconds (now.AddMinutes -5.)),
                        {
                            Person = person
                            Session = Some "session"
                        },
                        "Five minutes on the way"
                        set "iat" (seconds (now.AddMinutes 1.)),
                        {
                            Person = person
                            Session = Some "session"
                        },
                        "A provider's clock one minute ahead"
                    ] do
                    Expect.equal (judge [ key ] (altered key now change)) (Ok expected) message)
            testCase "is refused for each rule it breaks" (fun () ->
                use key = new SigningKey("current")

                for change, expected, message in
                    [
                        set "iss" (box (issuer + "/")),
                        SignOutProblem.IssuerRejected,
                        "Another issuer"
                        drop "iss", SignOutProblem.IssuerRejected, "No issuer"
                        set "aud" (box "claimgrind-cli"),
                        SignOutProblem.AudienceRejected,
                        "Another client"
                        set "aud" (box [| client; "claimgrind-cli" |]),
                        SignOutProblem.AudienceRejected,
                        "Another client as well"
                        drop "aud", SignOutProblem.AudienceRejected, "No audience"
                        set "exp" (seconds (now.AddMinutes -1.)),
                        SignOutProblem.TimeRejected,
                        "Expired beyond the clock allowance"
                        drop "exp", SignOutProblem.TimeRejected, "No expiry"
                        set "iat" (seconds (now.AddSeconds -301.)),
                        SignOutProblem.TimeRejected,
                        "Issued too long ago"
                        set "iat" (seconds (now.AddSeconds 61.)),
                        SignOutProblem.TimeRejected,
                        "Issued in the future"
                        drop "iat", SignOutProblem.TimeRejected, "No time of issue"
                        set "iat" (box "1"), SignOutProblem.TimeRejected, "A time that is text"
                        drop "events", SignOutProblem.EventMissing, "No events"
                        set "events" (box (Dictionary(dict [ event + "2", obj () ]))),
                        SignOutProblem.EventMissing,
                        "Another event"
                        set "events" (events (box true)),
                        SignOutProblem.EventMissing,
                        "An event that is no object"
                        set "events" (box [| event |]),
                        SignOutProblem.EventMissing,
                        "A list of events"
                        set "nonce" (box "n"), SignOutProblem.NoncePresent, "A nonce"
                        set "nonce" null, SignOutProblem.NoncePresent, "An empty nonce"
                        drop "jti", SignOutProblem.IdentifierMissing, "No identifier"
                        set "jti" (box " "), SignOutProblem.IdentifierMissing, "A blank identifier"
                        (fun claims ->
                            drop "sub" claims
                            drop "sid" claims),
                        SignOutProblem.NobodyNamed,
                        "Neither a person nor a session"
                        set "sub" (box ""), SignOutProblem.NobodyNamed, "A blank person"
                        set "sid" (box " "), SignOutProblem.NobodyNamed, "A blank session"
                        set "sid" (box 7), SignOutProblem.NobodyNamed, "A session that is no text"
                    ] do
                    Expect.equal (judge [ key ] (altered key now change)) (Error expected) message)
            testCase "is refused for another type, algorithm or key" (fun () ->
                use key = new SigningKey("current")
                use other = new SigningKey("other")
                use impostor = new SigningKey("current")
                let genuine = valid key now
                let parts = genuine.Split '.'

                let unsigned =
                    let bare = header key
                    bare["alg"] <- box "none"
                    encode bare + "." + parts[1] + "."

                let keyed =
                    // The provider's public key as an HMAC secret.
                    let bare = header key
                    bare["alg"] <- box "HS256"
                    let signed = encode bare + "." + parts[1]

                    let secret = Encoding.UTF8.GetBytes key.Jwk

                    signed
                    + "."
                    + Base64UrlEncoder.Encode(
                        HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes signed)
                    )

                let altered =
                    let stated = claims now
                    stated["sub"] <- box "someone-else"
                    parts[0] + "." + encode stated + "." + parts[2]

                for raw, expected, message in
                    [
                        reheaded key now (fun header -> header["typ"] <- box "JWT"),
                        SignOutProblem.TypeRejected,
                        "An ID or access token's type"
                        reheaded key now (fun header -> header.Remove "typ" |> ignore),
                        SignOutProblem.TypeRejected,
                        "No type"
                        reheaded key now (fun header -> header["alg"] <- box "RS512"),
                        SignOutProblem.AlgorithmRejected,
                        "An algorithm that is not accepted"
                        unsigned, SignOutProblem.AlgorithmRejected, "No signature"
                        keyed, SignOutProblem.AlgorithmRejected, "A symmetric signature"
                        valid other now, SignOutProblem.KeyUnknown, "A key nobody published"
                        valid impostor now,
                        SignOutProblem.SignatureInvalid,
                        "Another key under a published name"
                        altered, SignOutProblem.SignatureInvalid, "Claims changed after signing"
                        parts[0] + "." + parts[1] + ".",
                        SignOutProblem.SignatureInvalid,
                        "The signature left out"
                        "", SignOutProblem.Unreadable, "Nothing"
                        "a.b.c", SignOutProblem.Unreadable, "No token"
                        parts[0] + "." + parts[1], SignOutProblem.Unreadable, "Two parts"
                    ] do
                    Expect.equal (judge [ key ] raw) (Error expected) message

                Expect.isOk (judge [ key ] genuine) "The token they were made from is valid")
            testCase "without a key name is tried against each published key" (fun () ->
                use key = new SigningKey("current")
                use other = new SigningKey("other")

                let unnamed = reheaded key now (fun header -> header.Remove "kid" |> ignore)

                Expect.isOk (judge [ other; key ] unnamed) "One of the published keys signed it"

                Expect.equal
                    (judge [ other ] unnamed)
                    (Error SignOutProblem.SignatureInvalid)
                    "None of them did")
        ]
