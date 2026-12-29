module ClaimGrind.Tests.DatabaseTimingTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Server.Administration

let private field name value =
    JsonValue.tryMember name value
    |> Option.defaultWith (fun () -> failtestf "Missing result fact: %s" name)

[<Tests>]
let tests =
    testCase "verification results retain elapsed milliseconds and outcome meaning" (fun () ->
        let cases =
            [
                ((VerificationResult.Verified(LedgerPosition.genesis, []), WitnessAgreement.Agrees),
                 "VERIFIED",
                 0)
                ((VerificationResult.Diverged
                    {
                        Sequence = None
                        Finding = VerificationFinding.Head
                        Attachment = None
                    },
                  WitnessAgreement.Agrees),
                 "DIVERGED",
                 5)
                // A register the witness disagrees with is never reported as verified.
                ((VerificationResult.Verified(LedgerPosition.genesis, []),
                  WitnessAgreement.Unanchored),
                 "UNANCHORED",
                 5)
                ((VerificationResult.Verified(LedgerPosition.genesis, []),
                  WitnessAgreement.WitnessDiverged),
                 "WITNESS_DIVERGED",
                 5)
                // During the operator's fenced restore the register verifies alone, and says so.
                ((VerificationResult.Verified(LedgerPosition.genesis, []),
                  WitnessAgreement.RestoreFenced),
                 "REGISTER_VERIFIED",
                 0)
            ]

        for result, kind, expectedCode in cases do
            let bytes, code = Replies.verification 23L result
            Expect.equal code expectedCode "Timing does not change the verification exit"

            let value =
                StrictJson.read Limits.MaximumResponseBytes bytes
                |> Result.defaultWith (fun _ -> failtest "Invalid database result JSON")

            Expect.equal
                (field "kind" value)
                (JsonValue.String kind)
                "The original verification outcome remains explicit"

            Expect.equal
                (field "elapsedMilliseconds" value)
                (JsonValue.Integer 23L)
                "Elapsed time is a numeric result fact"

            if kind = "REGISTER_VERIFIED" then
                Expect.equal
                    (field "witness" value)
                    (JsonValue.String "RESTORE_FENCED")
                    "A register verified without the witness names why"

            Expect.isOk
                (Codec.decode Limits.MaximumResponseBytes Replies.codec bytes)
                "The timed result follows its actual codec")

/// Rebuild, restore admission and attachment repair also report a divergence, but measure no time.
[<Tests>]
let unmeasured =
    testCase "a divergence found outside a verification states no time" (fun () ->
        let finding =
            {
                VerificationDivergence.Sequence = None
                Finding = VerificationFinding.all |> List.head |> fst
                Attachment = None
            }

        for bytes, _ in
            [
                Replies.rebuild (Error finding)
                Replies.restoreAdmission (Error finding)
                Replies.attachmentRepair (Error finding)
            ] do
            let value =
                StrictJson.read Limits.MaximumResponseBytes bytes
                |> Result.defaultWith (fun _ -> failtest "Invalid database result JSON")

            Expect.equal (field "kind" value) (JsonValue.String "DIVERGED") "The finding is kept"
            Expect.isNone (JsonValue.tryMember "elapsedMilliseconds" value) "No time is claimed"

            Expect.isOk
                (Codec.decode Limits.MaximumResponseBytes Replies.codec bytes)
                "The reply follows its codec")

/// An accepted gap is a notice on a passing verification: the exit stays success, and the reply
/// names the notice kind, its reason and the waived anchor.
[<Tests>]
let notices =
    testCase
        "an accepted history gap is reported on a passing verification without changing its exit"
        (fun () ->
            let gap =
                {
                    Activation = System.Guid.Parse "10000000-0000-7000-8000-000000000009"
                    ActivatedAt =
                        System.DateTimeOffset(2026, 12, 20, 9, 30, 0, System.TimeSpan.Zero)
                    Reason = RestoreGapReason.WalUnavailable
                    Waived = Some LedgerPosition.genesis
                    WaivedDisclosures = 4L
                }

            let result =
                VerificationResult.Verified(
                    LedgerPosition.genesis,
                    [ VerificationNotice.HistoryGapAccepted gap ]
                )

            let bytes, code = Replies.verification 23L (result, WitnessAgreement.Agrees)
            Expect.equal code 0 "A notice does not fail verification"

            let value =
                StrictJson.read Limits.MaximumResponseBytes bytes
                |> Result.defaultWith (fun _ -> failtest "Invalid database result JSON")

            match field "notices" value with
            | JsonValue.Array [ notice ] ->
                Expect.equal
                    (field "kind" notice)
                    (JsonValue.String "HISTORY_GAP_ACCEPTED")
                    "The notice kind"

                Expect.equal
                    (field "reason" notice)
                    (JsonValue.String "WAL_UNAVAILABLE")
                    "The gap reason"

                Expect.equal
                    (field "waivedDisclosures" notice)
                    (JsonValue.Integer 4L)
                    "The waived disclosure positions"
            | other -> failtestf "Expected one notice, got %A" other

            match Codec.decode Limits.MaximumResponseBytes Replies.codec bytes with
            | Ok(Reply.Succeeded(DatabaseSuccess.Verified(_,
                                                          [ VerificationNotice.HistoryGapAccepted decoded ],
                                                          23L))) ->
                Expect.equal decoded gap "The notice decodes to the same accepted gap"
            | other -> failtestf "The notice reply follows its codec: %A" other)
