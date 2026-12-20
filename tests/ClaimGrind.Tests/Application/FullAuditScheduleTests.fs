/// The full verification is due one interval after the last trusted record of a completed run, and
/// at once without one; the record's signature binds what the run covered.
module ClaimGrind.Tests.Application.FullAuditScheduleTests

open System
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain

let private now = DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero)
let private interval = TimeSpan.FromHours 24.

let private audit observedAt =
    {
        ObservedAt = observedAt
        Head =
            LedgerPosition.create
                (Sequence.create 7L |> Option.get)
                (EntryHash.ofBytes (Array.create 32 7uy) |> Option.get)
        Diverged = None
    }

[<Tests>]
let tests =
    testList
        "full verification schedule"
        [
            test "a recent completed run schedules the next one an interval after it" {
                let observed = now - TimeSpan.FromHours 1.

                Expect.equal
                    (FullAuditRecord.due interval now (FullAuditRecord.Completed(audit observed)))
                    (observed + interval)
                    "Due one interval after the recorded observation, not after the restart"
            }

            test "an overdue run is due before now" {
                let observed = now - TimeSpan.FromHours 30.

                Expect.isLessThan
                    (FullAuditRecord.due interval now (FullAuditRecord.Completed(audit observed)))
                    now
                    "An overdue run is not postponed"
            }

            test "without a trusted record the run is due now" {
                for record in
                    [
                        FullAuditRecord.Missing
                        FullAuditRecord.Unverified
                        FullAuditRecord.BeyondLedger
                    ] do
                    Expect.equal
                        (FullAuditRecord.due interval now record)
                        now
                        $"{record} is due now"
            }

            test "a record from the future does not postpone the run" {
                let record = FullAuditRecord.Completed(audit (now + TimeSpan.FromHours 2.))
                Expect.equal (FullAuditRecord.due interval now record) now "Due now"
            }

            test "the attestation binds the key, installation, stored microsecond, head and outcome" {
                let installation = Guid.NewGuid()
                let key = Array.create 32 1uy
                let recorded = audit (now.AddTicks 7L)
                let digest = FullAuditAttestation.digest key installation recorded

                Expect.equal
                    digest
                    (FullAuditAttestation.digest
                        key
                        installation
                        { recorded with
                            ObservedAt = FullAuditAttestation.instant recorded.ObservedAt
                        })
                    "Sub-microsecond ticks are not part of what storage keeps"

                let variants =
                    [
                        "another microsecond",
                        FullAuditAttestation.digest
                            key
                            installation
                            { recorded with
                                ObservedAt = recorded.ObservedAt.AddTicks 10L
                            }
                        "another installation",
                        FullAuditAttestation.digest key (Guid.NewGuid()) recorded
                        "another key",
                        FullAuditAttestation.digest (Array.create 32 2uy) installation recorded
                        "another head",
                        FullAuditAttestation.digest
                            key
                            installation
                            { recorded with
                                Head = LedgerPosition.genesis
                            }
                        "another outcome",
                        FullAuditAttestation.digest
                            key
                            installation
                            { recorded with
                                Diverged = Some VerificationFinding.Head
                            }
                    ]

                for name, variant in variants do
                    Expect.notEqual variant digest $"{name} is another record"
            }
        ]
