module ClaimGrind.Tests.ProjectionIndexChecks

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport
open ClaimGrind.Tests.CaseBuilders

let checks _installation instant =
    let snapshot =
        ClaimGrind.Domain.Aggregates.CaseFamily.snapshot (decided ()) |> Option.get

    let index = CaseIndex.create instant snapshot None None None []

    let record =
        {
            StoredCase.CaseId = snapshot.CaseId
            Snapshot = snapshot
            SnapshotBytes = CaseRecord.encodeSnapshot snapshot
            Index = index
            ReportDates = CaseReportDates.record (CalendarDate.ofDate DateOnly.MinValue) None None
        }

    let check finding get mutate =
        finding,
        fun () ->
            Expect.isOk
                (ProjectionVerification.column finding get record record)
                "Positive column control"

            ProjectionVerification.column finding get record { record with Index = mutate index }

    [
        check VerificationFinding.CaseStatusProjection (fun row -> row.Index.Status) (fun index ->
            { index with
                Status = Some CaseStatus.Closed
            })
        check
            VerificationFinding.CaseProgressProjection
            (fun row -> row.Index.Progress)
            (fun index ->
                { index with
                    Progress = Some CaseProgress.Paid
                })
        check
            VerificationFinding.CaseChangedAtProjection
            (fun row -> row.Index.ChangedAt)
            (fun index ->
                { index with
                    ChangedAt = instant.AddSeconds 1.
                })
        check
            VerificationFinding.CaseSearchProjection
            (fun row -> row.Index.SearchText)
            (fun index ->
                { index with
                    SearchText = Some "tampered"
                })
        check
            VerificationFinding.CaseWorkProjection
            (fun row -> row.Index.Responsible, row.Index.FollowUp, row.Index.WorkSearchText)
            (fun index ->
                { index with
                    FollowUp = Some(DomainInputs.date "2027-12-31")
                })
        check
            VerificationFinding.CaseWorkProjection
            (fun row -> row.Index.WorkSearchText)
            (fun index ->
                { index with
                    WorkSearchText = Some "tampered"
                })
        check
            VerificationFinding.CaseReceivedOnProjection
            (fun row -> row.Index.ReceivedOn)
            (fun index ->
                { index with
                    ReceivedOn = Some(DomainInputs.date "2026-08-04")
                })
        check
            VerificationFinding.CaseClaimedAmountProjection
            (fun row -> row.Index.Claimed |> Option.map Money.value)
            (fun index ->
                { index with
                    Claimed = Some(DomainInputs.money "1" "EUR")
                })
        check
            VerificationFinding.CaseClaimedCurrencyProjection
            (fun row -> row.Index.Claimed |> Option.map Money.currency)
            (fun index ->
                { index with
                    Claimed = Some(DomainInputs.money "1000" "USD")
                })
        check
            VerificationFinding.CasePayableAmountProjection
            (fun row -> row.Index.Payable |> Option.map Money.value)
            (fun index ->
                { index with
                    Payable = Some(DomainInputs.money "1" "EUR")
                })
        check
            VerificationFinding.CasePayableCurrencyProjection
            (fun row -> row.Index.Payable |> Option.map Money.currency)
            (fun index ->
                { index with
                    Payable = Some(DomainInputs.money "750" "USD")
                })
    ]
