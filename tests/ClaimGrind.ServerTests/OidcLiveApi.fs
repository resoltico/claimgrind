module ClaimGrind.ServerTests.OidcLiveApi

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Collections.Generic
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Expecto
open ClaimGrind.ServerTests.OidcLiveBrowser
open ClaimGrind.ServerTests.OidcLiveKeys
open ClaimGrind.ServerTests.OidcLiveTokens

exception CredentialDispatchMismatch of int * int * int
exception InvalidBearerAdmission of int * int

let private value (root: JsonElement) (name: string) =
    root.GetProperty(name).GetString()
    |> Option.ofObj
    |> Option.defaultWith (fun () -> invalidOp "Synthetic credential field is missing.")

let private serviceToken issuer (identity: HttpClient) clientId clientSecret =
    task {
        use form =
            new FormUrlEncodedContent(
                [
                    KeyValuePair("grant_type", "client_credentials")
                    KeyValuePair("client_id", clientId)
                    KeyValuePair("client_secret", clientSecret)
                ]
            )

        use! response = identity.PostAsync(issuer + "/protocol/openid-connect/token", form)
        requireStatus 200 response
        use! body = JsonDocument.ParseAsync(response.Content.ReadAsStreamAsync().Result)
        return value body.RootElement "access_token"
    }

let bearerRequest (local: HttpClient) token =
    task {
        use request = new HttpRequestMessage(HttpMethod.Get, "/auth/bearer")

        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token)
        |> ignore

        use! response = local.SendAsync(request)
        return int response.StatusCode
    }

let private caseRequest (local: HttpClient) token browserCookies caseId =
    task {
        use request = new HttpRequestMessage(HttpMethod.Post, "/api/case.get")

        request.Content <-
            new StringContent(
                JsonSerializer.Serialize
                    {|
                        target =
                            {|
                                kind = "ID"
                                caseId = CaseId.format caseId
                            |}
                    |},
                Encoding.UTF8,
                "application/json"
            )

        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token)
        |> ignore

        request.Headers.TryAddWithoutValidation("ClaimGrind-Contract", ContractIdentity.value)
        |> ignore

        browserCookies
        |> Option.iter (fun values ->
            request.Headers.TryAddWithoutValidation("Cookie", String.concat "; " values)
            |> ignore)

        use! response = local.SendAsync(request)
        let! payload = response.Content.ReadAsByteArrayAsync()
        use document = JsonDocument.Parse payload

        let outcome =
            match document.RootElement.TryGetProperty "outcome" with
            | true, value -> Some(value.Clone())
            | _ -> None

        return int response.StatusCode, outcome
    }

let private requireDenied (local: HttpClient) tokens =
    task {
        for index, token in List.indexed tokens do
            let! status = bearerRequest local token

            if status <> 401 then
                raise (InvalidBearerAdmission(index, status))
    }

let private wrongIssuerToken issuer (identity: HttpClient) (credentials: JsonElement) =
    let people = Uri issuer

    let foreignIssuer =
        people.GetLeftPart(UriPartial.Authority)
        + "/realms/"
        + value credentials "foreignRealm"

    serviceToken
        foreignIssuer
        identity
        (value credentials "serviceClientId")
        (value credentials "foreignClientSecret")

[<NoEquality; NoComparison>]
type private ServicePeopleScenario =
    {
        Issuer: string
        Identity: HttpClient
        Local: HttpClient
        Credentials: JsonElement
        Token: string
        First: JsonElement option
        CaseId: CaseId
    }

let private servicePeople (scenario: ServicePeopleScenario) =
    let issuer = scenario.Issuer
    let identity = scenario.Identity
    let local = scenario.Local
    let credentials = scenario.Credentials
    let token = scenario.Token
    let first = scenario.First

    task {
        let tag (value: JsonElement option) =
            value |> Option.map (fun value -> value.GetProperty("kind").GetString())

        Expect.equal
            (tag first)
            (Some "SUCCEEDED")
            "Registered service can read its synthetic case with a fresh bearer"

        let! second =
            serviceToken
                issuer
                identity
                (value credentials "secondServiceClientId")
                (value credentials "serviceClientSecret")

        let! authenticated = bearerRequest local second
        let! status, denied = caseRequest local second None scenario.CaseId

        let missing = CaseId.create (Guid.NewGuid()) |> Option.get
        let! _, absent = caseRequest local second None missing
        let! _, activeAbsent = caseRequest local token None missing

        Expect.equal
            (authenticated, status, tag denied)
            (204, 200, Some "REJECTED")
            "A second admitted client without a registered actor authenticates but cannot read"

        let refusal value =
            value
            |> Option.map (fun (value: JsonElement) -> value.GetProperty("rejection").GetRawText())

        Expect.equal
            (refusal denied)
            (refusal absent)
            "An inactive caller cannot distinguish an existing case from a missing case"

        let code value =
            value
            |> Option.map (fun (item: JsonElement) ->
                item.GetProperty("rejection").GetProperty("code").GetString())

        Expect.equal
            (code denied)
            (Some "REQUESTER_NOT_ACTIVE")
            "A valid bearer for an unregistered caller gives the requester refusal"

        Expect.equal
            (code activeAbsent)
            (Some "RESOURCE_UNAVAILABLE")
            "A missing item gives the opaque refusal for active callers"
    }

let qualifyBearers
    issuer
    (identity: HttpClient)
    (local: HttpClient)
    (credentials: JsonElement)
    browserCookies
    caseId
    =
    task {
        let! token =
            serviceToken
                issuer
                identity
                (value credentials "serviceClientId")
                (value credentials "serviceClientSecret")

        // Exercise the real JWT handler with unrelated malformed identities before its
        // independently issued valid-token control; no token values enter evidence.
        for _ in 1..128 do
            let! denied = bearerRequest local ("malformed-" + Guid.NewGuid().ToString("N"))

            if denied <> 401 then
                raise (InvalidBearerAdmission(-1, denied))

        let! allowed = bearerRequest local token
        let! caseAllowed, first = caseRequest local token None caseId
        let! mixed, _ = caseRequest local token (Some browserCookies) caseId

        if allowed <> 204 || caseAllowed <> 200 || mixed <> 401 then
            raise (CredentialDispatchMismatch(allowed, caseAllowed, mixed))

        do!
            servicePeople
                {
                    Issuer = issuer
                    Identity = identity
                    Local = local
                    Credentials = credentials
                    Token = token
                    First = first
                    CaseId = caseId
                }

        let! unscoped =
            serviceToken
                issuer
                identity
                (value credentials "unscopedClientId")
                (value credentials "unscopedClientSecret")

        let! foreign = wrongIssuerToken issuer identity credentials

        do!
            requireDenied
                local
                [
                    token + "x"
                    unscoped
                    foreign
                    alterHeader "none" "JWT" token
                    alterHeader "RS256" "ID" token
                ]

        // The synthetic host has zero JWT clock skew; prior boundary checks consume part of the TTL.
        do! Task.Delay(expiryDelay DateTimeOffset.UtcNow token)
        let! expired = bearerRequest local token

        if expired <> 401 then
            invalidOp "Synthetic expired token was accepted."
    }

let rec private acceptRotated (local: HttpClient) token remaining =
    task {
        let! status = bearerRequest local token

        if status = 204 then
            return ()
        elif remaining = 0 then
            invalidOp "Synthetic rotated signing key was not accepted."
        else
            do! Task.Delay(TimeSpan.FromSeconds(1.))
            return! acceptRotated local token (remaining - 1)
    }

let qualifyRotation issuer (identity: HttpClient) (local: HttpClient) (credentials: JsonElement) =
    task {
        do!
            rotate
                issuer
                identity
                (value credentials "adminUsername")
                (value credentials "adminPassword")

        let! rotated =
            serviceToken
                issuer
                identity
                (value credentials "serviceClientId")
                (value credentials "serviceClientSecret")

        do! acceptRotated local rotated 20
    }
