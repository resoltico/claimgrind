/// Logout tokens a synthetic provider signs, each made from a valid one by one change.
module internal ClaimGrind.ServerTests.LogoutTokens

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Microsoft.IdentityModel.Tokens

let issuer = "https://identity.example.test/realms/expected"
let client = "claimgrind-web"
let event = "http://schemas.openid.net/event/backchannel-logout"

type SigningKey(name: string) =
    let rsa = RSA.Create 2048
    member _.Name = name

    member _.Sign(bytes: byte array, padding) =
        rsa.SignData(bytes, HashAlgorithmName.SHA256, padding)

    member _.Public: SecurityKey = RsaSecurityKey(rsa.ExportParameters false, KeyId = name)

    member _.Jwk =
        let parameters = rsa.ExportParameters false

        JsonSerializer.Serialize
            {|
                kty = "RSA"
                ``use`` = "sig"
                alg = "RS256"
                kid = name
                n = Base64UrlEncoder.Encode parameters.Modulus
                e = Base64UrlEncoder.Encode parameters.Exponent
            |}

    interface IDisposable with
        member _.Dispose() = rsa.Dispose()

let header (key: SigningKey) =
    Dictionary<string, objnull>(
        dict [ "alg", box "RS256"; "typ", box "logout+jwt"; "kid", box key.Name ]
    )

let claims (now: DateTimeOffset) =
    let issued = now.ToUnixTimeSeconds()

    Dictionary<string, objnull>(
        dict
            [
                "iss", box issuer
                "aud", box client
                "sub", box "person"
                "sid", box "session"
                "iat", box issued
                "exp", box (issued + 120L)
                "jti", box (Guid.NewGuid().ToString "D")
                "events", box (Dictionary(dict [ event, obj () ]))
            ]
    )

let encode (value: Dictionary<string, objnull>) =
    Base64UrlEncoder.Encode(JsonSerializer.SerializeToUtf8Bytes value)

let sign (key: SigningKey) header claims =
    let signed = encode header + "." + encode claims

    let signature = key.Sign(Encoding.ASCII.GetBytes signed, RSASignaturePadding.Pkcs1)

    signed + "." + Base64UrlEncoder.Encode signature

let valid key now = sign key (header key) (claims now)

let altered key now (change: Dictionary<string, objnull> -> unit) =
    let stated = claims now
    change stated
    sign key (header key) stated

let reheaded key now (change: Dictionary<string, objnull> -> unit) =
    let stated = header key
    change stated
    sign key stated (claims now)
