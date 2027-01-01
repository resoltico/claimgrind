module ClaimGrind.Tests.OwnerInputTests

open ClaimGrind.CommandLine

open System
open Expecto
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Server.Administration
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Presentation

let private flags =
    [
        "initialize"
        "Etc/UTC"
        "--owner-issuer"
        "https://issuer.example/"
        "--owner-subject"
        "human-owner"
        "--owner-name"
        "Authored owner"
    ]

let private issue args =
    match ClaimGrind.Server.Program.admitAdministration args with
    | Error(CommandInputFailure.Usage value) -> value.Issue
    | Error other -> failtestf "Expected a closed usage issue: %A" other
    | Ok _ -> failtest "Expected invalid initialization arguments"

let private fault args =
    match ClaimGrind.Server.Program.admitAdministration args with
    | Error(CommandInputFailure.Operator value) -> value
    | other -> failtestf "Expected a sanitized operator category: %A" other

[<Tests>]
let tests =
    testList
        "initial owner flags"
        [
            testCase
                "initialization accepts a human profile and allowed installation roles"
                (fun () ->
                    match
                        ClaimGrind.Server.Program.admitAdministration (
                            flags
                            @ [
                                "--owner-contact"
                                "owner@example.test"
                                "--owner-role"
                                "CASE_HANDLER"
                                "--owner-role"
                                "PAYMENT_RECORDER"
                            ]
                        )
                    with
                    | Ok(Initialize(zone, owner, false)) ->
                        Expect.equal zone "Etc/UTC" "Explicit business zone"

                        Expect.equal
                            owner.Principal
                            (PrincipalKey.human "https://issuer.example/" "human-owner"
                             |> Result.defaultWith (string >> invalidOp))
                            "Human identity"

                        Expect.equal
                            owner.Profile
                            {
                                DisplayName = "Authored owner"
                                DigestEmail = None
                                Contact = Some "owner@example.test"
                            }
                            "Authored profile"

                        Expect.equal
                            owner.Roles
                            [ Role.CaseHandler; Role.PaymentRecorder ]
                            "Only additional roles are authored"
                    | other -> failtestf "Expected initialization: %A" other)
            testCase "the obsolete reference policy flag is refused" (fun () ->
                Expect.equal
                    (issue (flags @ [ "--case-reference-policy"; "CUSTOM_ALLOWED" ]))
                    (UsageError.NotApplicable("arguments", "command"))
                    "Setup issues references without a policy selection")
            testCase
                "owner flags are required without an operation identity or private principal file"
                (fun () ->
                    Expect.equal
                        (issue [ "initialize"; "Etc/UTC" ])
                        (UsageError.MissingOption "--owner-issuer")
                        "Missing owner identity"

                    Expect.equal
                        (issue (flags @ [ "--operation-id"; Guid.NewGuid().ToString("D") ]))
                        (UsageError.NotApplicable("arguments", "command"))
                        "Identity is minted inside initialization"

                    Expect.isTrue
                        (match
                            ClaimGrind.Server.Program.admitAdministration [ "provision-owner" ]
                         with
                         | Error _ -> true
                         | _ -> false)
                        "Retired command refuses")
            testCase "initial roles reject unsupported and duplicate grants" (fun () ->
                let refused =
                    UsageError.InvalidChoice(
                        "--owner-role",
                        "",
                        [ "CASE_HANDLER"; "PAYMENT_RECORDER"; "DATA_STEWARD"; "AUDITOR" ]
                    )

                for role in [ "OWNER"; "CASE_READER"; "CASE_REGISTRAR"; "case-handler" ] do
                    Expect.equal
                        (issue (flags @ [ "--owner-role"; role ]))
                        refused
                        "An unsupported role is answered with the supported ones"

                Expect.equal
                    (issue (
                        flags @ [ "--owner-role"; "CASE_HANDLER"; "--owner-role"; "CASE_HANDLER" ]
                    ))
                    refused
                    "Duplicate role is not silently discarded")
            testCase
                "profile validation uses a sanitized owner category without authored values"
                (fun () ->
                    let invalidName =
                        flags
                        |> List.map (fun value -> if value = "Authored owner" then " " else value)

                    Expect.equal
                        (fault invalidName)
                        OperatorFault.InitialOwnerInvalid
                        "Name admission is shared with actor profiles"

                    Expect.equal
                        (fault (flags @ [ "--owner-contact"; "\n" ]))
                        OperatorFault.InitialOwnerInvalid
                        "Contact admission is shared"

                    Expect.equal
                        (issue (flags @ [ "--owner-name"; "Second" ]))
                        (UsageError.DuplicateOption "--owner-name")
                        "A scalar flag has one value")
            testCase "maintenance commands require exact generation and pause selection" (fun () ->
                Expect.equal
                    (ClaimGrind.Server.Program.admitAdministration
                        [ "maintenance"; "acquire"; "0"; "10000000-0000-4000-8000-000000000099" ])
                    (Ok(
                        Maintenance(
                            ClaimGrind.Application.Contracts.MaintenanceChange.Acquire(
                                0L,
                                System.Guid.Parse "10000000-0000-4000-8000-000000000099"
                            )
                        )
                    ))
                    "On"

                Expect.equal
                    (ClaimGrind.Server.Program.admitAdministration
                        [ "maintenance"; "resume"; "1"; "10000000-0000-4000-8000-000000000099" ])
                    (Ok(
                        Maintenance(
                            ClaimGrind.Application.Contracts.MaintenanceChange.Resume(
                                ClaimGrind.Application.Contracts.MaintenanceHandle.create
                                    1L
                                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                                |> Option.get
                            )
                        )
                    ))
                    "Off"

                Expect.isTrue
                    (match
                        ClaimGrind.Server.Program.admitAdministration
                            [ "maintenance"; "resume"; "--generation"; "1" ]
                     with
                     | Error _ -> true
                     | _ -> false)
                    "No generation contract remains")
        ]
