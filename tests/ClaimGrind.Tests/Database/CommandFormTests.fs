module ClaimGrind.Tests.CommandFormTests

open Expecto
open ClaimGrind.Application.Contracts
open ClaimGrind.CommandLine
open ClaimGrind.Server.Administration

let private pause = "10000000-0000-4000-8000-000000000099"
let private person = "20000000-0000-4000-8000-000000000001"
let private secret = "private-secret-sentinel"

let private admit = ClaimGrind.Server.Program.admitAdministration

let private issue arguments =
    match admit arguments with
    | Error(CommandInputFailure.Usage usage) -> usage.Issue
    | other -> failtestf "Expected a usage refusal: %A" other

let private notDeclared = UsageError.NotApplicable("arguments", "command")

[<Tests>]
let tests =
    testList
        "administration command forms"
        [
            testCase "help shows how each command is written" (fun () ->
                let expected =
                    [
                        CommandName.Initialize,
                        "claimgrind-server initialize TIME_ZONE --owner-issuer URL --owner-subject SUBJECT --owner-name NAME [--owner-contact TEXT] [--owner-role ROLE]... [--skip-existing]"
                        CommandName.RecoverOwner,
                        "claimgrind-server recover-owner --owner-issuer URL --owner-subject SUBJECT [--owner-name NAME] [--actor-id ID]"
                        CommandName.EndAccess,
                        "claimgrind-server end-access --actor-id ID | --issuer URL --subject SUBJECT"
                        CommandName.RotateMasterKey,
                        "claimgrind-server rotate-master-key --new-key-file FILE"
                        CommandName.RotateEncryptionGeneration,
                        "claimgrind-server rotate-encryption-generation --pause-generation GENERATION --pause-id PAUSE_ID"
                        CommandName.Verify, "claimgrind-server verify [--checkpoint FILE]"
                        CommandName.Rebuild,
                        "claimgrind-server rebuild --checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID"
                        CommandName.RepairAttachment,
                        "claimgrind-server repair-attachment --checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID --case-id ID --blob-id ID --payload-file FILE"
                        CommandName.AdmitRestoredInstallation,
                        "claimgrind-server admit-restored-installation --checkpoint FILE --pause-generation GENERATION --pause-id PAUSE_ID"
                        CommandName.Head, "claimgrind-server head"
                        CommandName.Status, "claimgrind-server status"
                        CommandName.Maintenance,
                        "claimgrind-server maintenance acquire GENERATION PAUSE_ID | resume GENERATION PAUSE_ID | takeover GENERATION PAUSE_ID NEW_PAUSE_ID"
                    ]

                Expect.equal
                    (CommandName.all |> List.map (fun name -> name, CommandName.synopsis name))
                    expected
                    "Every command has its synopsis")
            testCase "an unknown command is not repeated" (fun () ->
                Expect.equal
                    (issue [ secret ])
                    (UsageError.UnknownCommand("", []))
                    "The word may have been a secret in the wrong place")
            testCase "options may stand in any order and before an operand" (fun () ->
                let forward =
                    [
                        "rotate-encryption-generation"
                        "--pause-generation"
                        "3"
                        "--pause-id"
                        pause
                    ]

                let backward =
                    [
                        "rotate-encryption-generation"
                        "--pause-id"
                        pause
                        "--pause-generation"
                        "3"
                    ]

                Expect.isOk (admit forward) "The order that help shows"
                Expect.equal (admit backward) (admit forward) "The other order means the same"

                match
                    admit
                        [
                            "initialize"
                            "--skip-existing"
                            "--owner-name"
                            "Authored owner"
                            "--owner-subject"
                            "human-owner"
                            "Etc/UTC"
                            "--owner-issuer"
                            "https://issuer.example/"
                        ]
                with
                | Ok(Initialize("Etc/UTC", owner, true)) ->
                    Expect.equal
                        owner.Profile.DisplayName
                        "Authored owner"
                        "Each value keeps its name"
                | other -> failtestf "Expected initialization: %A" other)
            testCase "a refusal names the declared option or operand at fault" (fun () ->
                let rotate = [ "rotate-encryption-generation" ]

                let cases =
                    [
                        rotate, UsageError.MissingOption "--pause-generation"
                        rotate @ [ "--pause-id"; pause ],
                        UsageError.MissingOption "--pause-generation"
                        rotate @ [ "--pause-id" ], UsageError.MissingValue "--pause-id"
                        rotate @ [ "--pause-id"; "--pause-generation"; "3" ],
                        UsageError.MissingValue "--pause-id"
                        rotate @ [ "--pause-id"; pause; "--pause-id"; pause ],
                        UsageError.DuplicateOption "--pause-id"
                        rotate @ [ "--pause-id"; secret; "--pause-generation"; "3" ],
                        UsageError.InvalidValue("--pause-id", "")
                        rotate @ [ "--pause-id"; pause; "--pause-generation"; secret ],
                        UsageError.InvalidValue("--pause-generation", "")
                        [ "initialize" ], UsageError.MissingOperand "TIME_ZONE"
                        [ "end-access" ],
                        UsageError.MissingOperand "--actor-id ID | --issuer URL --subject SUBJECT"
                        [ "end-access"; "--issuer"; "https://issuer.example/" ],
                        UsageError.MissingOption "--subject"
                        [ "end-access"; "--actor-id"; person; "--subject"; secret ],
                        UsageError.NotApplicable("--subject", "--actor-id")
                        [ "end-access"; "--actor-id"; secret ],
                        UsageError.InvalidValue("--actor-id", "")
                        [ "end-access"; "--issuer"; secret; "--subject"; "person" ],
                        UsageError.InvalidValue("--issuer", "")
                        [ "end-access"; "--issuer"; "https://issuer.example/"; "--subject"; "\n" ],
                        UsageError.InvalidValue("--subject", "")
                        [ "maintenance"; "resume"; "1" ], UsageError.MissingOperand "PAUSE_ID"
                        [ "maintenance"; "resume"; "0"; pause ],
                        UsageError.InvalidValue("GENERATION", "")
                        [ "maintenance"; "takeover"; "1"; pause; secret ],
                        UsageError.InvalidValue("NEW_PAUSE_ID", "")
                    ]

                for arguments, expected in cases do
                    Expect.equal (issue arguments) expected (String.concat " " arguments))
            testCase "nothing that is not declared is repeated" (fun () ->
                for arguments in
                    [
                        [ "head"; secret ]
                        [ "status"; "--" + secret ]
                        [ "verify"; secret ]
                        [ "rebuild"; "--checkpoint=" + secret ]
                    ] do
                    Expect.equal (issue arguments) notDeclared (List.head arguments)

                match issue [ "maintenance"; secret ] with
                | UsageError.MissingOperand forms ->
                    Expect.isFalse (forms.Contains secret) "Only the declared forms are named"
                | other -> failtestf "Expected the forms: %A" other)
            testCase "exit codes separate usage, cancellation and faults" (fun () ->
                for fault, expected in
                    [
                        OperatorFault.Cancelled, 130
                        OperatorFault.Unavailable, 3
                        OperatorFault.IntegrityFailure, 3
                        OperatorFault.InternalFailure, 3
                        OperatorFault.InitialOwnerInvalid, 2
                        OperatorFault.MaintenanceConflict, 2
                    ] do
                    Expect.equal
                        (Replies.operatorFault fault |> snd)
                        expected
                        (OperatorFault.vocabulary
                         |> fun terms -> ClaimGrind.Domain.Vocabulary.token terms fault))
        ]
