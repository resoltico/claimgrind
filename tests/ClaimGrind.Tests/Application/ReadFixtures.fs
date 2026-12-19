module internal ClaimGrind.Tests.ReadFixtures

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport

let instant = DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero)
let id number = OperationIds.numberedAt instant number
let installation = id 500

let owner =
    PrincipalKey.human "https://issuer.example/" "owner"
    |> Result.defaultWith (string >> failtest)

let other =
    PrincipalKey.human "https://issuer.example/" "other"
    |> Result.defaultWith (string >> failtest)

let service =
    PrincipalKey.service "https://issuer.example/" "service"
    |> Result.defaultWith (string >> failtest)

let calendar = ClaimGrind.Application.Storage.BusinessCalendar.resolve "Etc/UTC"

let private decisionStore =
    { new IStore with
        member _.KeyAttachment _ =
            invalidOp "Attachment writes are outside this fixture."

        member _.Context _ =
            failtest "Pure decisions must not load requester context"

        member _.Read _ =
            failtest "Pure decisions must not read storage"

        member _.RecordDisclosure(_, _) =
            failtest "Pure decisions must not record disclosure"

        member _.Write _ =
            failtest "Pure decisions must not write storage"
    }

let services installation calendar principal =
    Service.create ignore "decision-tests" installation decisionStore calendar principal

let actor principal actorId roles cases : AccessView =
    {
        Actor =
            Some
                {
                    ActorId = actorId
                    Principal = principal
                    Enabled = true
                    Profile = None
                }
        Installation = roles
        Cases = Map.ofList cases
        HasAssignedRoles = not roles.IsEmpty || not cases.IsEmpty
        RequesterStatus = None
    }

/// An installation-wide view whose scoped cases are exactly the cases this fixture loaded.
let installationView (view: AccessView) =
    {
        View = view
        HasScopedCases = not view.Cases.IsEmpty
    }

let worker =
    actor
        owner
        ((CaseFixtures.actorId (id 1)))
        [ Role.Owner; Role.CaseHandler; Role.PaymentRecorder; Role.DataSteward ]
        []


let current () =
    let snapshot = ResponseExamples.snapshot

    {
        StoredCase.CaseId = snapshot.CaseId
        Snapshot = snapshot
        SnapshotBytes = CaseRecord.encodeSnapshot snapshot
        Index = CaseIndex.create instant snapshot None None None []
        ReportDates = CaseReportDates.record (CalendarDate.ofDate DateOnly.MinValue) None None
    }
