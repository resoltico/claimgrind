module ClaimGrind.Tests.SignInLifetimeTests

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage

let private installation = Guid.Parse "90000000-0000-4000-8000-000000000001"
let private observed = DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero)

let private actor =
    ActorId.create (Guid.Parse "10000000-0000-7000-8000-000000000001") |> Option.get

let private principal kind =
    PrincipalKey.ofKind kind "https://issuer.example/" "lifetime-control"
    |> Result.toOption
    |> Option.get

/// An account confirmed long ago, so that only the age of the sign-in can refuse a credential.
let private account: Credentials.Current =
    {
        RecoveryGeneration = installation
        RestoreFloor = None
        Binding =
            Some(
                actor,
                true,
                {
                    CredentialGeneration = Sequence.create 1L |> Option.get
                    CredentialCutoff = observed.AddDays -40.
                },
                Some(observed.AddDays -40.)
            )
    }

let private usable kind credential =
    Credentials.usable installation observed (principal kind) account credential

let private signedIn age =
    {
        IssuedAt = observed
        AuthenticatedAt = observed - age
    }

let private second = TimeSpan.FromSeconds 1.

[<Tests>]
let tests =
    testList
        "sign-in lifetime"
        [
            testCase "a person's sign-in is honoured for eight hours" (fun () ->
                Expect.equal SignInLifetime.maximum (TimeSpan.FromHours 8.) "The declared lifetime")
            testCase "a freshly issued token ends with the authentication time it states" (fun () ->
                for age, expected in
                    [
                        TimeSpan.Zero, true
                        SignInLifetime.maximum - second, true
                        SignInLifetime.maximum, false
                        SignInLifetime.maximum + second, false
                        TimeSpan.FromDays 30., false
                    ] do
                    Expect.equal
                        (usable PrincipalKind.Human (VerifiedCredential.HumanBearer(signedIn age)))
                        expected
                        $"A token issued now from a sign-in {age} old")
            testCase
                "a browser sign-in older than the lifetime opens no protected session"
                (fun () ->
                    let credential age =
                        Credentials.browser installation observed account (Some(signedIn age))

                    Expect.notEqual
                        (credential (SignInLifetime.maximum - second))
                        BrowserCredential.StatusOnly
                        "A sign-in within the lifetime is protected"

                    Expect.equal
                        (credential SignInLifetime.maximum)
                        BrowserCredential.StatusOnly
                        "An older one is not")
            testCase "a machine credential has no sign-in to age" (fun () ->
                Expect.isTrue
                    (usable
                        PrincipalKind.Service
                        (VerifiedCredential.MachineBearer(observed.AddHours -9.)))
                    "Its issue time is compared with the credential boundary only")
        ]
