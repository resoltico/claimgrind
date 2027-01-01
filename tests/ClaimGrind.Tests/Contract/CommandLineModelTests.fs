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
            testCase "shared exit-code vocabulary uses its declared numeric statuses" (fun () ->
                let expected =
                    [
                        ExitCode.Success, 0
                        ExitCode.Rejected, 2
                        ExitCode.Failed, 3
                        ExitCode.OutcomeUnknown, 4
                        ExitCode.Diverged, 5
                        ExitCode.Usage, 64
                        ExitCode.InternalError, 70
                        ExitCode.Configuration, 78
                        ExitCode.Cancelled, 130
                    ]

                Expect.equal
                    (ExitCode.all |> List.map (fun code -> code, ExitCode.value code))
                    expected
                    "Each status has its documented value")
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

                for code in
                    [
                        ExitCode.Usage
                        ExitCode.InternalError
                        ExitCode.Configuration
                        ExitCode.Cancelled
                    ] do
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
                        DatabaseSuccess.Verified(position, [], 12L)
                        DatabaseSuccess.Verified(
                            position,
                            [
                                VerificationNotice.HistoryGapAccepted
                                    {
                                        Activation =
                                            Guid.Parse "10000000-0000-7000-8000-000000000009"
                                        ActivatedAt =
                                            DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero)
                                        Reason = RestoreGapReason.WalUnavailable
                                        Waived = Some position
                                        WaivedDisclosures = 3L
                                    }
                                VerificationNotice.HistoryGapAccepted
                                    {
                                        Activation =
                                            Guid.Parse "10000000-0000-7000-8000-00000000000a"
                                        ActivatedAt =
                                            DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero)
                                        Reason = RestoreGapReason.DiscontinuousHistory
                                        Waived = None
                                        WaivedDisclosures = 0L
                                    }
                                VerificationNotice.AnchorCorrected
                                    {
                                        Correction = 1L
                                        CorrectedAt =
                                            DateTimeOffset(2026, 12, 20, 11, 0, 0, TimeSpan.Zero)
                                        Reason = "Synthetic rollback accepted after investigation."
                                        Waived = position
                                        WaivedDisclosures = 2L
                                    }
                            ],
                            12L
                        )
                    ]

                let replies =
                    (successes |> List.map Reply.Succeeded)
                    @ [
                        yield!
                            OperatorFault.all
                            |> List.map (fun (fault, _) -> Reply.Fault(fault, None))
                        Reply.Fault(
                            OperatorFault.ConnectionFileRequired,
                            Some(
                                "CLAIMGRIND_ADMIN_CONNECTION_FILE",
                                "Provide a private connection file."
                            )
                        )
                        Reply.OutcomeUnknown None
                        Reply.Diverged(
                            {
                                Sequence = None
                                Finding = VerificationFinding.Head
                                Attachment = None
                            },
                            Some 12L
                        )
                        Reply.Usage
                            {
                                Issue = UsageError.MissingOperand "TIME_ZONE"
                                Usage = []
                            }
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
                        (ClaimGrind.Server.Program.commands
                         |> List.collect _.ExitCodes
                         |> List.distinct)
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
