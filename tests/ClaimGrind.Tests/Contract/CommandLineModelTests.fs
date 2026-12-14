module ClaimGrind.Tests.CommandLineModelTests

open ClaimGrind.CommandLine

open ClaimGrind.TestSupport

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Cli
open ClaimGrind.Server.Administration

[<Tests>]
let tests =
    testList
        "shared command-line models"
        [
            testCase "CLI mapped result exits stay in its supported subset" (fun () ->
                let outcomes =
                    [
                        Outcome.Succeeded(), ExitCode.Success
                        Outcome.Rejected Refusal.InvalidCursor, ExitCode.Rejected
                        Outcome.Failed CoreFault.StoreUnavailable, ExitCode.Failed
                    ]

                for outcome, expected in outcomes do
                    let actual = OutcomePresentation.classify outcome |> ReplyExitCode.ofKind
                    Expect.equal actual expected "Shared outcome exit meaning"

                    Expect.contains
                        CliIdentity.supportedExitCodes
                        actual
                        "CLI declares each mapped result"

                Expect.contains
                    CliIdentity.supportedExitCodes
                    (OutcomePresentation.classifyExecute ExecuteResult.OutcomeUnknown
                     |> ReplyExitCode.ofKind)
                    "Unknown delivery is supported"

                for code in [ ExitCode.Usage; ExitCode.InternalError; ExitCode.Cancelled ] do
                    Expect.contains CliIdentity.supportedExitCodes code "Local exits are declared")
            testCase "database mapped result exits stay in its supported subset" (fun () ->
                let position = LedgerPosition.genesis

                let checkpoint =
                    InstallationCheckpoint.create
                        (Guid.Parse "10000000-0000-4000-8000-000000000001")
                        position
                        None
                    |> Option.get

                let successes =
                    [
                        DatabaseSuccess.Initialized(
                            Guid.Parse "10000000-0000-7000-8000-000000000001"
                        )
                        DatabaseSuccess.MasterKeyRotated(
                            Guid.Parse "10000000-0000-7000-8000-000000000001"
                        )
                        DatabaseSuccess.Rebuilt
                            {
                                Position = position
                                PreviousDivergence = None
                            }
                        DatabaseSuccess.RestoredInstallationAdmitted
                            {
                                Checkpoint = checkpoint
                                InvalidatedSessions = 3L
                            }
                        DatabaseSuccess.Verified(position, 12L)
                    ]

                let replies =
                    (successes |> List.map Reply.Succeeded)
                    @ [
                        yield! OperatorFault.all |> List.map (fst >> Reply.Fault)
                        Reply.OutcomeUnknown None
                        Reply.Diverged(
                            {
                                Sequence = None
                                Finding = VerificationFinding.Head
                                Attachment = None
                            },
                            12L
                        )
                        Reply.Usage
                            {
                                Issue = UsageError.MissingOperand "TIME_ZONE"
                                Usage = []
                            }
                        Reply.Help { Acts = []; ExitCodes = [] }
                        Reply.Version
                            {
                                Product = "ClaimGrind"
                                Version = "0"
                                AssemblyVersion = "0"
                                FileVersion = "0"
                            }
                    ]

                for reply in replies do
                    Expect.contains
                        Command.supportedExitCodes
                        (Replies.exitCode reply)
                        "Every mapped database result has a local declaration"

                let _, headCode = Replies.head checkpoint

                Expect.equal
                    headCode
                    (ExitCode.value ExitCode.Success)
                    "Checkpoint artifact success is declared"

                Expect.equal
                    (Replies.exitCode (Reply.OutcomeUnknown None) |> ExitCode.value)
                    4
                    "Unknown commit remains distinct")
        ]
